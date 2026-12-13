using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OledLens.Models;

namespace OledLens.Services;

/// <summary>
/// Analyzes camera captures (iPhone JPEG/HEIC/PNG or live frames) for chromatic subpixel fringing,
/// edge acutance, OSD sharpness ringing/halation, contrast balance, and focus quality.
/// </summary>
public sealed class OpticalReadabilityAnalyzer
{
    public (OpticalMetrics Metrics, CaptureMetadata Metadata, BitmapSource Thumbnail) AnalyzeFile(
        string imagePath,
        string sourceLabel,
        string? liveLensHint = null)
    {
        if (!File.Exists(imagePath))
        {
            throw new FileNotFoundException("Capture image file not found.", imagePath);
        }

        using FileStream fs = new(imagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        BitmapDecoder decoder;
        try
        {
            decoder = BitmapDecoder.Create(
                fs,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
        }
        catch (Exception ex) when (Path.GetExtension(imagePath).Equals(".heic", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Could not decode HEIC image. Ensure Windows HEIF Image Extensions from Microsoft Store is installed, or set iPhone Camera > Formats to Most Compatible (JPEG).",
                ex);
        }

        BitmapFrame frame = decoder.Frames[0];
        CaptureMetadata metadata = ExtractMetadata(frame, sourceLabel, liveLensHint);

        FormatConvertedBitmap bgr32 = new();
        bgr32.BeginInit();
        bgr32.Source = frame;
        bgr32.DestinationFormat = PixelFormats.Bgr32;
        bgr32.EndInit();
        if (bgr32.CanFreeze) bgr32.Freeze();

        int width = bgr32.PixelWidth;
        int height = bgr32.PixelHeight;
        int stride = width * 4;
        byte[] bgra = new byte[height * stride];
        bgr32.CopyPixels(bgra, stride, 0);

        OpticalMetrics metrics = AnalyzeBgraPixels(bgra, width, height, metadata);
        BitmapSource thumbnail = CreateThumbnail(bgr32, 320);

        return (metrics, metadata, thumbnail);
    }

    public OpticalMetrics AnalyzeBgraPixels(byte[] bgra, int width, int height, CaptureMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(bgra);
        if (width < 16 || height < 16 || bgra.Length < width * height * 4)
        {
            return new OpticalMetrics
            {
                OverallScore = 0,
                DiagnosticNotes = ["Image too small to analyze."]
            };
        }

        var detectedRoi = TryDetectCornerBeaconsRoi(bgra, width, height);
        var (cropX, cropY, cropW, cropH) = detectedRoi
            ?? SelectHighDetailRoi(bgra, width, height, maxW: 1200, maxH: 900);
        int n = cropW * cropH;

        double[] rawR = new double[n];
        double[] rawG = new double[n];
        double[] rawB = new double[n];
        double[] rawLum = new double[n];
        int clippedCount = 0;

        for (int y = 0; y < cropH; y++)
        {
            int srcRow = (cropY + y) * width * 4;
            int dstRow = y * cropW;
            for (int x = 0; x < cropW; x++)
            {
                int si = srcRow + (cropX + x) * 4;
                byte b = bgra[si];
                byte g = bgra[si + 1];
                byte r = bgra[si + 2];

                if (r >= 253 && g >= 253 && b >= 253)
                {
                    clippedCount++;
                }

                int di = dstRow + x;
                rawB[di] = b;
                rawG[di] = g;
                rawR[di] = r;
                rawLum[di] = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            }
        }

        // Estimate neutral white-balance gains from bright, flat, non-clipped background patches
        var (gainR, gainG, gainB) = EstimateWhiteBalanceGains(rawR, rawG, rawB, rawLum, cropW, cropH);

        double[] nr = new double[n];
        double[] ng = new double[n];
        double[] nb = new double[n];
        double[] lum = new double[n];
        var lumSampleList = new List<double>(Math.Min(n, 40000));
        int lumStep = Math.Max(1, n / 40000);

        for (int i = 0; i < n; i++)
        {
            double r = Math.Clamp(rawR[i] * gainR, 0, 255);
            double g = Math.Clamp(rawG[i] * gainG, 0, 255);
            double b = Math.Clamp(rawB[i] * gainB, 0, 255);
            nr[i] = r;
            ng[i] = g;
            nb[i] = b;
            double l = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            lum[i] = l;
            if (i % lumStep == 0)
            {
                lumSampleList.Add(l);
            }
        }

        lumSampleList.Sort();
        double p2 = Percentile(lumSampleList, 0.02);
        double p98 = Percentile(lumSampleList, 0.98);
        double dynamicRange = Math.Max(20.0, p98 - p2);

        double[] gx = new double[n];
        double[] gy = new double[n];
        double[] grad = new double[n];
        var edgeGrads = new List<double>(n / 8);

        for (int y = 1; y < cropH - 1; y++)
        {
            int row = y * cropW;
            int up = (y - 1) * cropW;
            int dn = (y + 1) * cropW;
            for (int x = 1; x < cropW - 1; x++)
            {
                int idx = row + x;
                double sx =
                    -lum[up + x - 1] + lum[up + x + 1]
                    - 2.0 * lum[row + x - 1] + 2.0 * lum[row + x + 1]
                    - lum[dn + x - 1] + lum[dn + x + 1];
                double sy =
                    -lum[up + x - 1] - 2.0 * lum[up + x] - lum[up + x + 1]
                    + lum[dn + x - 1] + 2.0 * lum[dn + x] + lum[dn + x + 1];

                double mag = Math.Sqrt(sx * sx + sy * sy);
                gx[idx] = sx;
                gy[idx] = sy;
                grad[idx] = mag;
                if (mag > 20.0)
                {
                    edgeGrads.Add(mag);
                }
            }
        }

        double edgeThreshold = Math.Max(32.0, 0.55 * dynamicRange);
        double acutanceScore = 0.0;
        if (edgeGrads.Count > 16)
        {
            edgeGrads.Sort();
            double p92 = Percentile(edgeGrads, 0.92);
            double normAcutance = p92 / (3.35 * dynamicRange);
            acutanceScore = Math.Clamp(normAcutance * 100.0, 0.0, 100.0);
        }

        double focusConfidence = Math.Clamp(0.15 + 0.85 * (acutanceScore / 70.0), 0.1, 1.0);

        // Measure chromatic subpixel fringing on strong edges + ringing/halation along edge normals
        double chromaSum = 0.0;
        int strongEdgeCount = 0;
        double horizChromaSum = 0.0;
        int horizCount = 0;
        double vertChromaSum = 0.0;
        int vertCount = 0;

        double ringingSum = 0.0;
        int ringingSamples = 0;

        double flatNoiseAccum = 0.0;
        int flatCount = 0;

        for (int y = 7; y < cropH - 7; y++)
        {
            int row = y * cropW;
            for (int x = 7; x < cropW - 7; x++)
            {
                int idx = row + x;
                double gMag = grad[idx];

                if (gMag < 12.0)
                {
                    double meanNb = 0.25 * (lum[idx - 1] + lum[idx + 1] + lum[idx - cropW] + lum[idx + cropW]);
                    flatNoiseAccum += Math.Abs(lum[idx] - meanNb);
                    flatCount++;
                    continue;
                }

                if (gMag < edgeThreshold)
                {
                    continue;
                }

                // Ignore saturated solid-color UI graphics/markers so only neutral text/edge fringing is scored
                double maxC = Math.Max(nr[idx], Math.Max(ng[idx], nb[idx]));
                double minC = Math.Min(nr[idx], Math.Min(ng[idx], nb[idx]));
                if (maxC - minC > 140.0)
                {
                    continue;
                }

                double rg = (nr[idx] - ng[idx]) / 255.0;
                double yb = (0.5 * (nr[idx] + ng[idx]) - nb[idx]) / 255.0;
                double chroma = Math.Sqrt(rg * rg + yb * yb);

                chromaSum += chroma;
                strongEdgeCount++;

                double absX = Math.Abs(gx[idx]);
                double absY = Math.Abs(gy[idx]);
                if (absY > absX * 1.15)
                {
                    horizChromaSum += chroma;
                    horizCount++;
                }
                else if (absX >= absY * 1.15)
                {
                    vertChromaSum += chroma;
                    vertCount++;
                }

                // Ringing / Halation overshoot check along edge normal (works even on thin 1-4px glyph stems)
                double nx = gx[idx] / gMag;
                double ny = gy[idx] / gMag;
                int fxPos = Math.Clamp((int)Math.Round(x + nx * 6.0), 1, cropW - 2);
                int fyPos = Math.Clamp((int)Math.Round(y + ny * 6.0), 1, cropH - 2);
                int fxNeg1 = Math.Clamp((int)Math.Round(x - nx * 1.0), 1, cropW - 2);
                int fyNeg1 = Math.Clamp((int)Math.Round(y - ny * 1.0), 1, cropH - 2);

                int fPosIdx = fyPos * cropW + fxPos;
                int fNeg1Idx = fyNeg1 * cropW + fxNeg1;

                // Evaluate bright-side overshoot when d=+6 sits in settled flat background
                if (grad[fPosIdx] < edgeThreshold * 0.4)
                {
                    double posBase = lum[fPosIdx];
                    double darkLocal = Math.Min(lum[idx], lum[fNeg1Idx]);
                    if (posBase - darkLocal > 25.0)
                    {
                        double maxOvershoot = 0.0;
                        for (int d = 1; d <= 4; d++)
                        {
                            int sxP = Math.Clamp((int)Math.Round(x + nx * d), 1, cropW - 2);
                            int syP = Math.Clamp((int)Math.Round(y + ny * d), 1, cropH - 2);
                            double overPos = lum[syP * cropW + sxP] - posBase;
                            maxOvershoot = Math.Max(maxOvershoot, overPos);
                        }
                        ringingSum += Math.Max(0.0, maxOvershoot) / dynamicRange;
                        ringingSamples++;
                    }
                }
            }
        }

        double meanChroma = strongEdgeCount > 0 ? chromaSum / strongEdgeCount : 0.0;
        double horizIndex = horizCount > 0 ? horizChromaSum / horizCount : meanChroma;
        double vertIndex = vertCount > 0 ? vertChromaSum / vertCount : meanChroma;

        double fringingScore = strongEdgeCount > 0
            ? Math.Clamp(100.0 * Math.Exp(-meanChroma * 4.5), 0.0, 100.0)
            : 50.0;

        double meanRingingRatio = ringingSamples > 0 ? ringingSum / ringingSamples : 0.0;
        double ringingFreedomScore = Math.Clamp(100.0 - meanRingingRatio * 420.0, 0.0, 100.0);

        double clippedFraction = (double)clippedCount / n;
        double contrastRaw = dynamicRange >= 150.0
            ? 100.0 - Math.Max(0.0, clippedFraction - 0.12) * 180.0
            : (dynamicRange / 150.0) * 100.0;
        double contrastBalanceScore = Math.Clamp(contrastRaw, 0.0, 100.0);

        double flatNoise = flatCount > 0 ? flatNoiseAccum / flatCount : 0.0;
        double uniformityScore = Math.Clamp(100.0 - flatNoise * 8.5, 0.0, 100.0);

        double rawComposite =
            0.34 * fringingScore +
            0.24 * ringingFreedomScore +
            0.22 * acutanceScore +
            0.14 * contrastBalanceScore +
            0.06 * uniformityScore;

        // Penalize heavily out-of-focus captures so blurry shots don't falsely beat sharp ones
        double focusPenalty = focusConfidence < 0.45 ? 0.65 + 0.35 * (focusConfidence / 0.45) : 1.0;
        double overallScore = Math.Clamp(rawComposite * focusPenalty, 0.0, 100.0);

        double captureConfidence = focusConfidence;
        if (metadata?.BandingRiskWarning == true) captureConfidence *= 0.85;
        if (clippedFraction > 0.25) captureConfidence *= 0.85;
        if (strongEdgeCount < 120) captureConfidence *= 0.7;
        captureConfidence = Math.Clamp(captureConfidence, 0.1, 1.0);

        var notes = BuildDiagnosticNotes(
            fringingScore,
            horizIndex,
            vertIndex,
            acutanceScore,
            ringingFreedomScore,
            contrastBalanceScore,
            focusConfidence,
            clippedFraction,
            metadata);

        return new OpticalMetrics
        {
            OverallScore = Math.Round(overallScore, 1),
            ChromaticFringingScore = Math.Round(fringingScore, 1),
            HorizontalFringingIndex = Math.Round(horizIndex, 4),
            VerticalFringingIndex = Math.Round(vertIndex, 4),
            AcutanceScore = Math.Round(acutanceScore, 1),
            RingingFreedomScore = Math.Round(ringingFreedomScore, 1),
            ContrastBalanceScore = Math.Round(contrastBalanceScore, 1),
            UniformityScore = Math.Round(uniformityScore, 1),
            FocusConfidence = Math.Round(focusConfidence, 2),
            CaptureConfidence = Math.Round(captureConfidence, 2),
            ClippedPixelFraction = Math.Round(clippedFraction, 3),
            TargetBeaconsLocked = detectedRoi.HasValue,
            DiagnosticNotes = notes
        };
    }

    private readonly record struct BeaconBlob(double Cx, double Cy, int Area, double Quality);

    private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

    internal static (int X, int Y, int W, int H)? TryDetectCornerBeaconsRoi(byte[] bgra, int width, int height)
    {
        if (width < 80 || height < 80) return null;

        int step = Math.Max(1, Math.Min(width, height) / 220);
        int gw = (width + step - 1) / step;
        int gh = (height + step - 1) / step;
        int pix = gw * gh;
        if (gw < 16 || gh < 16) return null;

        byte[] clsBuf = new byte[pix];
        byte[] lumBuf = new byte[pix];
        byte[] satBuf = new byte[pix];
        bool[] visBuf = new bool[pix];
        int[] bfsQueue = new int[pix];

        // Pass 1: Classify sampled grid pixels into TL Green (1), TR Cyan (2), BL Magenta (3), BR Yellow (4)
        for (int gy = 0; gy < gh; gy++)
        {
            int sy = Math.Min(gy * step, height - 1);
            int srcRow = sy * width * 4;
            int dstRow = gy * gw;
            for (int gx = 0; gx < gw; gx++)
            {
                int sx = Math.Min(gx * step, width - 1);
                int si = srcRow + sx * 4;
                byte b = bgra[si];
                byte g = bgra[si + 1];
                byte r = bgra[si + 2];

                int di = dstRow + gx;
                lumBuf[di] = (byte)((r * 77 + g * 150 + b * 29) >> 8);

                byte max = Math.Max(r, Math.Max(g, b));
                byte min = Math.Min(r, Math.Min(g, b));
                int delta = max - min;
                if (max < 89 || delta < 64 || (delta * 100) < (max * 45))
                {
                    continue;
                }

                satBuf[di] = (byte)Math.Clamp((int)Math.Round((delta / (double)max) * 255.0), 0, 255);
                double hue;
                if (max == r) hue = 60.0 * (((g - b) / (double)delta) % 6.0);
                else if (max == g) hue = 60.0 * ((b - r) / (double)delta + 2.0);
                else hue = 60.0 * ((r - g) / (double)delta + 4.0);
                if (hue < 0) hue += 360.0;

                if (hue is >= 90 and <= 155) clsBuf[di] = 1;
                else if (hue is >= 165 and <= 220) clsBuf[di] = 2;
                else if (hue is >= 275 and <= 340) clsBuf[di] = 3;
                else if (hue is >= 35 and <= 75) clsBuf[di] = 4;
            }
        }

        // Pass 2: 4-connected BFS Blob Extraction
        var cands = new List<BeaconBlob>[4] { [], [], [], [] };
        double maxBlobArea = pix * 0.08;
        (double Dx, double Dy)[] ringDirs =
        [
            (-1, -1), (0, -1), (1, -1),
            (1, -0.35), (1, 0.35), (1, 1),
            (0, 1), (-1, 1), (-1, 0.35),
            (-1, -0.35), (-0.45, -1), (0.45, 1)
        ];

        for (int start = 0; start < pix; start++)
        {
            byte c = clsBuf[start];
            if (c == 0 || visBuf[start]) continue;

            int head = 0, tail = 0;
            bfsQueue[tail++] = start;
            visBuf[start] = true;

            int area = 0;
            double sxSum = 0, sySum = 0, satSum = 0;
            int minX = gw, maxX = -1, minY = gh, maxY = -1;

            while (head < tail)
            {
                int p = bfsQueue[head++];
                int py = p / gw;
                int px = p - py * gw;

                area++;
                sxSum += px;
                sySum += py;
                satSum += satBuf[p];
                if (px < minX) minX = px;
                if (px > maxX) maxX = px;
                if (py < minY) minY = py;
                if (py > maxY) maxY = py;

                if (px > 0) { int np = p - 1; if (!visBuf[np] && clsBuf[np] == c) { visBuf[np] = true; bfsQueue[tail++] = np; } }
                if (px + 1 < gw) { int np = p + 1; if (!visBuf[np] && clsBuf[np] == c) { visBuf[np] = true; bfsQueue[tail++] = np; } }
                if (py > 0) { int np = p - gw; if (!visBuf[np] && clsBuf[np] == c) { visBuf[np] = true; bfsQueue[tail++] = np; } }
                if (py + 1 < gh) { int np = p + gw; if (!visBuf[np] && clsBuf[np] == c) { visBuf[np] = true; bfsQueue[tail++] = np; } }
            }

            if (area < 3 || area > maxBlobArea) continue;

            int bw = maxX - minX + 1;
            int bh = maxY - minY + 1;
            double aspect = bw >= bh ? (double)bw / bh : (double)bh / bw;
            double fill = (double)area / (bw * bh);
            if (aspect > 2.8 || fill < 0.35) continue;

            int pad = Math.Max(2, (int)Math.Round(Math.Max(bw, bh) * 0.45));
            double rcx = 0.5 * (minX + maxX);
            double rcy = 0.5 * (minY + maxY);
            double rrx = 0.5 * ((maxX + pad) - (minX - pad));
            double rry = 0.5 * ((maxY + pad) - (minY - pad));
            int ringIn = 0, ringDark = 0;

            for (int k = 0; k < ringDirs.Length; k++)
            {
                int spx = (int)Math.Round(rcx + ringDirs[k].Dx * rrx);
                int spy = (int)Math.Round(rcy + ringDirs[k].Dy * rry);
                if (spx >= 0 && spx < gw && spy >= 0 && spy < gh)
                {
                    int idx = spy * gw + spx;
                    ringIn++;
                    if (lumBuf[idx] < 95 && clsBuf[idx] != c) ringDark++;
                }
            }

            double darkRing = ringIn > 0 ? (double)ringDark / ringIn : 0.4;
            double meanSat = satSum / (area * 255.0);
            double q = (1.0 / aspect) * fill * (0.35 + 0.65 * darkRing) * (0.45 + 0.55 * meanSat) * Math.Min(1.6, Math.Sqrt(area) / 3.5);

            cands[c - 1].Add(new BeaconBlob(sxSum / area, sySum / area, area, q));
        }

        for (int c = 0; c < 4; c++)
        {
            if (cands[c].Count == 0) return null;
            cands[c].Sort((a, b) => b.Quality.CompareTo(a.Quality));
            if (cands[c].Count > 8) cands[c].RemoveRange(8, cands[c].Count - 8);
        }

        // Pass 3: Parallelogram / Rectangle Quad Solver
        double minSpanGrid = 40.0 / step;
        double minVertGrid = 14.0;
        double minHorizGrid = 20.0;
        double bestScore = -1.0;
        (BeaconBlob Tl, BeaconBlob Tr, BeaconBlob Bl, BeaconBlob Br)? bestQuad = null;

        foreach (BeaconBlob tl in cands[0])
        {
            foreach (BeaconBlob bl in cands[2])
            {
                if (bl.Cy <= tl.Cy + Math.Min(minVertGrid, minSpanGrid)) continue;
                if (Math.Abs(bl.Cx - tl.Cx) >= (bl.Cy - tl.Cy) * 0.78) continue;

                foreach (BeaconBlob br in cands[3])
                {
                    if (br.Cx <= bl.Cx + Math.Min(minHorizGrid, minSpanGrid) || br.Cy <= tl.Cy + minVertGrid) continue;

                    double predTrX = tl.Cx + (br.Cx - bl.Cx);
                    double predTrY = tl.Cy + (br.Cy - bl.Cy);

                    foreach (BeaconBlob tr in cands[1])
                    {
                        if (tr.Cx <= tl.Cx + Math.Min(minHorizGrid, minSpanGrid) || br.Cy <= tr.Cy + Math.Min(minVertGrid, minSpanGrid)) continue;

                        double topW = Hypot(tr.Cx - tl.Cx, tr.Cy - tl.Cy);
                        double botW = Hypot(br.Cx - bl.Cx, br.Cy - bl.Cy);
                        double leftH = Hypot(bl.Cx - tl.Cx, bl.Cy - tl.Cy);
                        double rightH = Hypot(br.Cx - tr.Cx, br.Cy - tr.Cy);
                        double avgW = 0.5 * (topW + botW);
                        double avgH = 0.5 * (leftH + rightH);
                        double diag = Hypot(avgW, avgH);
                        if (diag < 30.0) continue;

                        double paraErr = Hypot(tr.Cx - predTrX, tr.Cy - predTrY) / diag;
                        if (paraErr > 0.28) continue;

                        double skewW = Math.Abs(topW - botW) / Math.Max(1.0, avgW);
                        double skewH = Math.Abs(leftH - rightH) / Math.Max(1.0, avgH);
                        if (skewW > 0.42 || skewH > 0.42) continue;

                        double cosTL = Math.Abs(((tr.Cx - tl.Cx) * (bl.Cx - tl.Cx) + (tr.Cy - tl.Cy) * (bl.Cy - tl.Cy)) / Math.Max(1.0, topW * leftH));
                        double cosTR = Math.Abs(((tl.Cx - tr.Cx) * (br.Cx - tr.Cx) + (tl.Cy - tr.Cy) * (br.Cy - tr.Cy)) / Math.Max(1.0, topW * rightH));
                        double cosBL = Math.Abs(((tl.Cx - bl.Cx) * (br.Cx - bl.Cx) + (tl.Cy - bl.Cy) * (br.Cy - bl.Cy)) / Math.Max(1.0, leftH * botW));
                        double cosBR = Math.Abs(((bl.Cx - br.Cx) * (tr.Cx - br.Cx) + (bl.Cy - br.Cy) * (tr.Cy - br.Cy)) / Math.Max(1.0, botW * rightH));
                        double maxCos = Math.Max(Math.Max(cosTL, cosTR), Math.Max(cosBL, cosBR));
                        if (maxCos > 0.53) continue;

                        double quadAspect = avgW / Math.Max(1.0, avgH);
                        if (quadAspect < 0.55 || quadAspect > 3.2) continue;

                        int minArea = Math.Min(Math.Min(tl.Area, tr.Area), Math.Min(bl.Area, br.Area));
                        int maxArea = Math.Max(Math.Max(tl.Area, tr.Area), Math.Max(bl.Area, br.Area));
                        double areaRatio = (double)maxArea / Math.Max(1, minArea);
                        if (areaRatio > 9.0) continue;

                        double geoScore =
                            Math.Max(0.05, 1.0 - paraErr * 2.5) *
                            Math.Max(0.1, 1.0 - maxCos * 0.9) *
                            Math.Max(0.1, 1.0 - 0.5 * (skewW + skewH));
                        double sizeScore = 1.0 / (1.0 + 0.25 * (areaRatio - 1.0));
                        double blobScore = 0.25 * (tl.Quality + tr.Quality + bl.Quality + br.Quality);
                        double totalScore = geoScore * sizeScore * (0.25 + blobScore);

                        if (totalScore > bestScore)
                        {
                            bestScore = totalScore;
                            bestQuad = (tl, tr, bl, br);
                        }
                    }
                }
            }
        }

        if (bestQuad is null) return null;

        var qWin = bestQuad.Value;
        double tlX = qWin.Tl.Cx * step, tlY = qWin.Tl.Cy * step;
        double trX = qWin.Tr.Cx * step, trY = qWin.Tr.Cy * step;
        double blX = qWin.Bl.Cx * step, blY = qWin.Bl.Cy * step;
        double brX = qWin.Br.Cx * step, brY = qWin.Br.Cy * step;

        if (trX <= tlX + 40 || brX <= blX + 40 || blY <= tlY + 40 || brY <= trY + 40)
        {
            return null;
        }

        double leftEdge = Math.Max(tlX, blX);
        double rightEdge = Math.Min(trX, brX);
        double topEdge = Math.Max(tlY, trY);
        double bottomEdge = Math.Min(blY, brY);

        double spanW = rightEdge - leftEdge;
        double spanH = bottomEdge - topEdge;
        if (spanW < 60 || spanH < 60) return null;

        int insetX = (int)Math.Ceiling(spanW * 0.08);
        int insetY = (int)Math.Ceiling(spanH * 0.08);

        int rx = Math.Clamp((int)Math.Round(leftEdge) + insetX, 0, width - 32);
        int ry = Math.Clamp((int)Math.Round(topEdge) + insetY, 0, height - 32);
        int rw = Math.Clamp((int)Math.Round(rightEdge) - insetX - rx, 32, Math.Min(1200, width - rx));
        int rh = Math.Clamp((int)Math.Round(bottomEdge) - insetY - ry, 32, Math.Min(900, height - ry));

        return (rx, ry, rw, rh);
    }

    private static (int X, int Y, int W, int H) SelectHighDetailRoi(byte[] bgra, int width, int height, int maxW, int maxH)
    {
        if (width <= maxW && height <= maxH)
        {
            return (0, 0, width, height);
        }

        int cropW = Math.Min(width, maxW);
        int cropH = Math.Min(height, maxH);

        // Evaluate 3x3 candidate windows and pick the one with highest edge energy (i.e. where the monitor text is framed)
        int bestX = (width - cropW) / 2;
        int bestY = (height - cropH) / 2;
        double bestEnergy = -1.0;

        int stepX = Math.Max(1, (width - cropW) / 2);
        int stepY = Math.Max(1, (height - cropH) / 2);

        for (int cy = 0; cy <= height - cropH; cy += Math.Max(1, stepY))
        {
            for (int cx = 0; cx <= width - cropW; cx += Math.Max(1, stepX))
            {
                double energy = 0.0;
                for (int y = cy + 8; y < cy + cropH - 8; y += 8)
                {
                    int row = y * width * 4;
                    for (int x = cx + 8; x < cx + cropW - 8; x += 8)
                    {
                        int i = row + x * 4;
                        int iR = row + (x + 2) * 4;
                        int iD = (y + 2) * width * 4 + x * 4;
                        double l0 = bgra[i] + bgra[i + 1] + bgra[i + 2];
                        double l1 = bgra[iR] + bgra[iR + 1] + bgra[iR + 2];
                        double l2 = bgra[iD] + bgra[iD + 1] + bgra[iD + 2];
                        energy += Math.Abs(l0 - l1) + Math.Abs(l0 - l2);
                    }
                }

                if (energy > bestEnergy)
                {
                    bestEnergy = energy;
                    bestX = cx;
                    bestY = cy;
                }
            }
        }

        return (bestX, bestY, cropW, cropH);
    }

    private static (double GainR, double GainG, double GainB) EstimateWhiteBalanceGains(
        double[] rawR,
        double[] rawG,
        double[] rawB,
        double[] rawLum,
        int width,
        int height)
    {
        double sumR = 0, sumG = 0, sumB = 0;
        int count = 0;

        for (int y = 2; y < height - 2; y += 2)
        {
            int row = y * width;
            for (int x = 2; x < width - 2; x += 2)
            {
                int i = row + x;
                double l = rawLum[i];
                if (l is < 130 or > 246) continue;

                double maxDiff = Math.Max(
                    Math.Abs(l - rawLum[i + 1]),
                    Math.Abs(l - rawLum[i + width]));
                if (maxDiff > 8.0) continue;

                sumR += rawR[i];
                sumG += rawG[i];
                sumB += rawB[i];
                count++;
            }
        }

        if (count < 40)
        {
            return (1.0, 1.0, 1.0);
        }

        double avgR = sumR / count;
        double avgG = sumG / count;
        double avgB = sumB / count;
        double avgGray = (avgR + avgG + avgB) / 3.0;
        if (avgR < 20 || avgG < 20 || avgB < 20)
        {
            return (1.0, 1.0, 1.0);
        }

        return (
            Math.Clamp(avgGray / avgR, 0.72, 1.38),
            Math.Clamp(avgGray / avgG, 0.72, 1.38),
            Math.Clamp(avgGray / avgB, 0.72, 1.38));
    }

    private static CaptureMetadata ExtractMetadata(BitmapFrame frame, string sourceLabel, string? liveLensHint)
    {
        string cameraModel = string.Empty;
        string lensModel = liveLensHint ?? string.Empty;
        double focalMm = 0;
        int focal35Mm = 0;
        double fNumber = 0;
        int iso = 0;
        double exposureSec = 0;
        var warnings = new List<string>();

        try
        {
            if (frame.Metadata is BitmapMetadata meta)
            {
                cameraModel = ReadMetaString(meta, "/app1/ifd/{ushort=272}");
                string exifLens = ReadMetaString(meta, "/app1/ifd/exif/{ushort=42036}");
                if (!string.IsNullOrWhiteSpace(exifLens))
                {
                    lensModel = exifLens;
                }

                focalMm = ReadExifRational(meta, "/app1/ifd/exif/{ushort=37386}");
                focal35Mm = (int)Math.Round(ReadExifNumber(meta, "/app1/ifd/exif/{ushort=41989}"));
                fNumber = ReadExifRational(meta, "/app1/ifd/exif/{ushort=33437}");
                iso = (int)Math.Round(ReadExifNumber(meta, "/app1/ifd/exif/{ushort=34855}"));
                exposureSec = ReadExifRational(meta, "/app1/ifd/exif/{ushort=33434}");
            }
        }
        catch
        {
            // Ignore partial or unsupported container metadata (e.g. PNG).
        }

        string lensCategory = ClassifyLens(lensModel, focal35Mm, focalMm, sourceLabel);
        bool bandingRisk = exposureSec > 0 && exposureSec < (1.0 / 125.0);
        if (bandingRisk)
        {
            warnings.Add($"Fast shutter ({1.0 / exposureSec:0}Hz⁻¹) may capture OLED PWM/refresh banding.");
        }
        if (exposureSec > (1.0 / 15.0))
        {
            warnings.Add("Slow shutter (>1/15s) risks handheld motion blur.");
        }
        if (iso > 800)
        {
            warnings.Add($"High ISO ({iso}) introduces sensor noise.");
        }

        return new CaptureMetadata
        {
            Source = sourceLabel,
            CameraModel = cameraModel,
            LensModel = lensModel,
            LensCategory = lensCategory,
            FocalLengthMm = focalMm,
            FocalLength35Mm = focal35Mm,
            FNumber = fNumber,
            IsoSpeed = iso,
            ExposureTimeSec = exposureSec,
            ImageWidth = frame.PixelWidth,
            ImageHeight = frame.PixelHeight,
            CapturedUtc = DateTime.UtcNow,
            BandingRiskWarning = bandingRisk,
            CaptureWarnings = warnings
        };
    }

    private static string ClassifyLens(string lensModel, int focal35Mm, double focalMm, string sourceLabel)
    {
        string lower = (lensModel ?? string.Empty).ToLowerInvariant();
        if (lower.Contains("ultra") || lower.Contains("macro") || lower.Contains("0.5") || (focal35Mm is > 0 and <= 18))
        {
            return "Macro / Ultra-Wide";
        }
        if (lower.Contains("tele") || lower.Contains("3x") || lower.Contains("5x") || focal35Mm >= 48)
        {
            return "Telephoto";
        }
        if (focal35Mm is >= 19 and < 48 || lower.Contains("wide") || lower.Contains("main") || lower.Contains("1x") || focalMm > 0)
        {
            return "Main 1× Wide";
        }
        return sourceLabel.Contains("Live", StringComparison.OrdinalIgnoreCase) ? "Live Stream" : "Unknown";
    }

    private static List<string> BuildDiagnosticNotes(
        double fringingScore,
        double horizIndex,
        double vertIndex,
        double acutanceScore,
        double ringingFreedomScore,
        double contrastScore,
        double focusConfidence,
        double clippedFraction,
        CaptureMetadata? metadata)
    {
        var notes = new List<string>();
        if (fringingScore >= 85)
        {
            notes.Add("Clean subpixel edges (minimal chromatic fringing).");
        }
        else if (horizIndex > vertIndex * 1.2)
        {
            notes.Add("Horizontal top/bottom color fringing detected (typical of QD-OLED + ClearType).");
        }
        else if (vertIndex > horizIndex * 1.2)
        {
            notes.Add("Vertical left/right subpixel fringing detected (ClearType RGB/BGR mismatch).");
        }
        else
        {
            notes.Add("Noticeable RGB/BGR chromatic fringing around glyph stems.");
        }

        if (ringingFreedomScore < 75)
        {
            notes.Add("Edge overshoot/halos detected — try lowering monitor OSD Sharpness or Gamma.");
        }
        if (acutanceScore < 45 || focusConfidence < 0.45)
        {
            notes.Add("Low edge acutance (soft glyphs or camera slightly out of focus).");
        }
        if (contrastScore < 75 || clippedFraction > 0.25)
        {
            notes.Add("Suboptimal contrast or highlight clipping — adjust OLED Brightness/Contrast.");
        }

        if (metadata is not null)
        {
            notes.AddRange(metadata.CaptureWarnings);
        }

        return notes;
    }

    private static string ReadMetaString(BitmapMetadata meta, string query)
    {
        object? val = meta.GetQuery(query);
        return val?.ToString()?.Trim() ?? string.Empty;
    }

    private static double ReadExifNumber(BitmapMetadata meta, string query)
    {
        object? val = meta.GetQuery(query);
        return val switch
        {
            ushort u16 => u16,
            short i16 => i16,
            uint u32 => u32,
            int i32 => i32,
            double d => d,
            _ => 0
        };
    }

    private static double ReadExifRational(BitmapMetadata meta, string query)
    {
        object? val = meta.GetQuery(query);
        if (val is ulong u64)
        {
            uint num = (uint)(u64 & 0xFFFFFFFF);
            uint den = (uint)(u64 >> 32);
            return den > 0 ? (double)num / den : 0;
        }
        if (val is long i64)
        {
            int num = (int)(i64 & 0xFFFFFFFF);
            int den = (int)(i64 >> 32);
            return den != 0 ? (double)num / den : 0;
        }
        return ReadExifNumber(meta, query);
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        int idx = Math.Clamp((int)Math.Floor(p * (sorted.Count - 1)), 0, sorted.Count - 1);
        return sorted[idx];
    }

    private static BitmapSource CreateThumbnail(BitmapSource source, int maxWidth)
    {
        double scale = source.PixelWidth > maxWidth ? (double)maxWidth / source.PixelWidth : 1.0;
        var tb = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        if (tb.CanFreeze) tb.Freeze();
        return tb;
    }
}
