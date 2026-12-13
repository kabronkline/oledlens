using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using OledLens.Models;
using D2DPixelFormat = Vortice.DCommon.PixelFormat;
using DCommonAlphaMode = Vortice.DCommon.AlphaMode;
using D2DFactoryType = Vortice.Direct2D1.FactoryType;
using DWriteFactoryType = Vortice.DirectWrite.FactoryType;
using D2DTextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode;
using VorticeRect = Vortice.Mathematics.Rect;
using WpfPixelFormats = System.Windows.Media.PixelFormats;

namespace OledLens.Services;

public enum PreviewThemeMode
{
    DarkCharcoal = 0,
    PureBlack = 1,
    VsCodeDark = 2,
    LightSoft = 3,
    PureWhite = 4,
    SplitDarkLight = 5
}

public enum PreviewRenderMode
{
    Paragraph = 0,
    Waterfall = 1,
    CodeSnippet = 2,
    FringingStress = 3,
    OpticalCalibrationTarget = 4
}

public enum PreviewTargetRenderer
{
    AutoPerApp = 0,
    Direct2DClearType = 1,
    Direct2DGrayscale = 2,
    ChromiumSkia = 3,
    WinUiXaml = 4
}

public enum PreviewDWriteMode
{
    NaturalSymmetric = 0,
    Natural = 1,
    GdiNatural = 2,
    GdiClassic = 3
}

public enum SubpixelLoupeMode
{
    FlatPixels = 0,
    RgbStripe = 1,
    BgrStripe = 2,
    WoledRwbg = 3,
    WoledRgwb = 4,
    QdOledTriangle = 5
}

public sealed record PreviewRenderRequest
{
    public required DisplayFontSettings Settings { get; init; }
    public double LogicalWidth { get; init; } = 520;
    public double LogicalHeight { get; init; } = 260;
    public double DpiScaleX { get; init; } = 1.0;
    public double DpiScaleY { get; init; } = 1.0;
    public string FontFamilyName { get; init; } = "Segoe UI";
    public float FontSizeDip { get; init; } = 14f;
    public string SampleText { get; init; } =
        "The quick brown fox jumps over the lazy dog. 0123456789\n" +
        "Subpixel fringing check: Il1| O0Q eacgmrw [{()}] => != ===\n" +
        "Small 11px UI labels, crisp stems, and clean dark-mode contrast.";
    public PreviewThemeMode ThemeMode { get; init; } = PreviewThemeMode.DarkCharcoal;
    public PreviewRenderMode RenderMode { get; init; } = PreviewRenderMode.Paragraph;
    public PreviewTargetRenderer TargetRenderer { get; init; } = PreviewTargetRenderer.AutoPerApp;
    public PreviewDWriteMode DWriteMode { get; init; } = PreviewDWriteMode.NaturalSymmetric;
}

/// <summary>
/// Renders pixel-accurate DirectWrite + Direct2D text previews using a GDI 32bpp DIB target
/// with AlphaMode.Ignore so ClearType RGB/BGR subpixel antialiasing renders authentically.
/// </summary>
public sealed class DirectWritePreviewRenderer : IDisposable
{
    private readonly object _renderLock = new();
    private readonly ID2D1Factory _d2dFactory;
    private readonly IDWriteFactory2 _dwriteFactory;
    private readonly ID2D1DCRenderTarget _dcRenderTarget;
    private bool _disposed;

    public DirectWritePreviewRenderer()
    {
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory>(D2DFactoryType.MultiThreaded);
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory2>(DWriteFactoryType.Shared);

        // AlphaMode.Ignore is required for Direct2D to emit genuine ClearType RGB/BGR subpixel antialiasing.
        var rtProps = new RenderTargetProperties(
            RenderTargetType.Default,
            new D2DPixelFormat(Format.B8G8R8A8_UNorm, DCommonAlphaMode.Ignore),
            96f,
            96f,
            RenderTargetUsage.None,
            FeatureLevel.Default);

        _dcRenderTarget = _d2dFactory.CreateDCRenderTarget(rtProps);
    }

    public WriteableBitmap RenderTextPreview(PreviewRenderRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        DisplayFontSettings settings = request.Settings.ValidateAndClamp();
        double dpiScaleX = Math.Clamp(request.DpiScaleX, 0.5, 4.0);
        double dpiScaleY = Math.Clamp(request.DpiScaleY, 0.5, 4.0);
        double logicalWidth = Math.Max(64, request.LogicalWidth);
        double logicalHeight = Math.Max(48, request.LogicalHeight);

        int pixelWidth = Math.Max(1, (int)Math.Round(logicalWidth * dpiScaleX));
        int pixelHeight = Math.Max(1, (int)Math.Round(logicalHeight * dpiScaleY));

        byte[] bgraBuffer = RenderToBgraBytes(request, settings, dpiScaleX, dpiScaleY, logicalWidth, logicalHeight, pixelWidth, pixelHeight);

        var bitmap = new WriteableBitmap(
            pixelWidth,
            pixelHeight,
            96.0 * dpiScaleX,
            96.0 * dpiScaleY,
            WpfPixelFormats.Bgr32,
            null);

        bitmap.WritePixels(
            new Int32Rect(0, 0, pixelWidth, pixelHeight),
            bgraBuffer,
            pixelWidth * 4,
            0);

        if (bitmap.CanFreeze)
        {
            bitmap.Freeze();
        }

        return bitmap;
    }

    private byte[] RenderToBgraBytes(
        PreviewRenderRequest request,
        DisplayFontSettings settings,
        double dpiScaleX,
        double dpiScaleY,
        double logicalWidth,
        double logicalHeight,
        int pixelWidth,
        int pixelHeight)
    {
        lock (_renderLock)
        {
            IntPtr memDc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
            if (memDc == IntPtr.Zero)
            {
                throw new InvalidOperationException("Failed to create compatible memory DC for DirectWrite preview.");
            }

            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldObj = IntPtr.Zero;

            try
            {
                var bmi = new NativeMethods.BITMAPINFO
                {
                    bmiHeader = new NativeMethods.BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                        biWidth = pixelWidth,
                        biHeight = -pixelHeight, // Negative height = top-down DIB
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = NativeMethods.BI_RGB
                    }
                };

                hBitmap = NativeMethods.CreateDIBSection(memDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out IntPtr pBits, IntPtr.Zero, 0);
                if (hBitmap == IntPtr.Zero || pBits == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Failed to create 32bpp DIB section for DirectWrite preview.");
                }

                oldObj = NativeMethods.SelectObject(memDc, hBitmap);

                _dcRenderTarget.BindDC(memDc, new RawRect(0, 0, pixelWidth, pixelHeight));
                _dcRenderTarget.SetDpi((float)(96.0 * dpiScaleX), (float)(96.0 * dpiScaleY));

                PixelGeometry pixelGeometry = settings.PixelStructure switch
                {
                    1 => PixelGeometry.Rgb,
                    2 => PixelGeometry.Bgr,
                    _ => PixelGeometry.Flat
                };

                float gamma = settings.GammaLevel / 1000f;
                float enhancedContrast = settings.EnhancedContrastLevel / 100f;
                float grayscaleContrast = settings.GrayscaleEnhancedContrastLevel / 100f;
                float clearTypeLevel = settings.ClearTypeLevel / 100f;
                D2DTextAntialiasMode aaMode;

                switch (request.TargetRenderer)
                {
                    case PreviewTargetRenderer.WinUiXaml:
                        aaMode = D2DTextAntialiasMode.Grayscale;
                        pixelGeometry = PixelGeometry.Flat;
                        clearTypeLevel = 0f;
                        break;

                    case PreviewTargetRenderer.Direct2DGrayscale:
                        aaMode = D2DTextAntialiasMode.Grayscale;
                        pixelGeometry = PixelGeometry.Flat;
                        clearTypeLevel = 0f;
                        break;

                    case PreviewTargetRenderer.Direct2DClearType:
                        // Direct2D ClearType mode ignores PixelGeometry.Flat (renders RGB); only ClearTypeLevel==0 removes colour.
                        aaMode = settings.ClearTypeLevel == 0 ? D2DTextAntialiasMode.Grayscale : D2DTextAntialiasMode.Cleartype;
                        break;

                    case PreviewTargetRenderer.ChromiumSkia:
                        // Chromium/Skia uses EnhancedContrastLevel (ignoring GEC) and ignores ClearTypeLevel.
                        grayscaleContrast = enhancedContrast;
                        if (settings.PixelStructure == 0)
                        {
                            aaMode = D2DTextAntialiasMode.Grayscale;
                            pixelGeometry = PixelGeometry.Flat;
                            clearTypeLevel = 0f;
                        }
                        else
                        {
                            aaMode = D2DTextAntialiasMode.Cleartype;
                            clearTypeLevel = 1.0f;
                        }
                        break;

                    default:
                        if (settings.PixelStructure == 0 || settings.ClearTypeLevel == 0)
                        {
                            aaMode = D2DTextAntialiasMode.Grayscale;
                            clearTypeLevel = 0f;
                        }
                        else
                        {
                            aaMode = D2DTextAntialiasMode.Cleartype;
                        }
                        break;
                }

                RenderingMode dwRenderingMode = request.DWriteMode switch
                {
                    PreviewDWriteMode.GdiClassic => RenderingMode.GdiClassic,
                    PreviewDWriteMode.GdiNatural => RenderingMode.GdiNatural,
                    PreviewDWriteMode.Natural => RenderingMode.Natural,
                    _ => RenderingMode.NaturalSymmetric
                };

                using IDWriteRenderingParams2 renderingParams = _dwriteFactory.CreateCustomRenderingParams(
                    gamma,
                    enhancedContrast,
                    grayscaleContrast,
                    clearTypeLevel,
                    pixelGeometry,
                    dwRenderingMode,
                    GridFitMode.Default);

                _dcRenderTarget.TextRenderingParams = renderingParams;
                _dcRenderTarget.TextAntialiasMode = aaMode;

                _dcRenderTarget.BeginDraw();
                try
                {
                    DrawScene(request, (float)logicalWidth, (float)logicalHeight);
                }
                finally
                {
                    _dcRenderTarget.EndDraw();
                }

                NativeMethods.GdiFlush();

                int byteCount = pixelWidth * pixelHeight * 4;
                byte[] buffer = new byte[byteCount];
                Marshal.Copy(pBits, buffer, 0, byteCount);
                return buffer;
            }
            finally
            {
                if (oldObj != IntPtr.Zero)
                {
                    NativeMethods.SelectObject(memDc, oldObj);
                }
                if (hBitmap != IntPtr.Zero)
                {
                    NativeMethods.DeleteObject(hBitmap);
                }
                NativeMethods.DeleteDC(memDc);
            }
        }
    }

    private void DrawScene(PreviewRenderRequest request, float width, float height)
    {
        if (request.ThemeMode == PreviewThemeMode.SplitDarkLight)
        {
            DrawSplitDarkLight(request, width, height);
            return;
        }

        var (bg, fg, muted, accent) = GetThemeColors(request.ThemeMode);
        _dcRenderTarget.Clear(bg);

        switch (request.RenderMode)
        {
            case PreviewRenderMode.Waterfall:
                DrawWaterfall(request, width, height, fg, muted, accent);
                break;
            case PreviewRenderMode.CodeSnippet:
                DrawCodeSnippet(request, width, height, fg, muted);
                break;
            case PreviewRenderMode.FringingStress:
                DrawFringingStress(request, width, height, bg, fg, muted);
                break;
            case PreviewRenderMode.OpticalCalibrationTarget:
                DrawOpticalCalibrationTarget(request, width, height);
                break;
            default:
                DrawParagraph(request, width, height, fg, muted);
                break;
        }
    }

    private void DrawParagraph(PreviewRenderRequest request, float width, float height, Color4 fg, Color4 muted)
    {
        float pad = 16f;
        float contentWidth = Math.Max(40f, width - pad * 2f);
        float baseSize = Math.Clamp(request.FontSizeDip, 9f, 32f);

        using ID2D1SolidColorBrush fgBrush = _dcRenderTarget.CreateSolidColorBrush(fg);
        using ID2D1SolidColorBrush mutedBrush = _dcRenderTarget.CreateSolidColorBrush(muted);

        string headerText = $"OLED Readability · {request.FontFamilyName} {baseSize:0} DIP";
        using IDWriteTextFormat headerFormat = _dwriteFactory.CreateTextFormat(
            request.FontFamilyName,
            null,
            Vortice.DirectWrite.FontWeight.SemiBold,
            Vortice.DirectWrite.FontStyle.Normal,
            Vortice.DirectWrite.FontStretch.Normal,
            Math.Max(11f, baseSize - 2f),
            "en-US");
        using IDWriteTextLayout headerLayout = _dwriteFactory.CreateTextLayout(headerText, headerFormat, contentWidth, 40f);
        _dcRenderTarget.DrawTextLayout(new Vector2(pad, pad), headerLayout, mutedBrush);

        float bodyTop = pad + Math.Max(18f, baseSize + 6f);
        using IDWriteTextFormat bodyFormat = _dwriteFactory.CreateTextFormat(
            request.FontFamilyName,
            null,
            Vortice.DirectWrite.FontWeight.Normal,
            Vortice.DirectWrite.FontStyle.Normal,
            Vortice.DirectWrite.FontStretch.Normal,
            baseSize,
            "en-US");
        using IDWriteTextLayout bodyLayout = _dwriteFactory.CreateTextLayout(
            request.SampleText,
            bodyFormat,
            contentWidth,
            Math.Max(20f, height - bodyTop - pad));
        _dcRenderTarget.DrawTextLayout(new Vector2(pad, bodyTop), bodyLayout, fgBrush);
    }

    private void DrawSplitDarkLight(PreviewRenderRequest request, float width, float height)
    {
        float halfH = MathF.Floor(height / 2f);
        var darkBg = FromRgb(0x12, 0x14, 0x18);
        var darkFg = FromRgb(0xEA, 0xEE, 0xF5);
        var lightBg = FromRgb(0xFF, 0xFF, 0xFF);
        var lightFg = FromRgb(0x14, 0x16, 0x1A);

        using ID2D1SolidColorBrush darkBgBrush = _dcRenderTarget.CreateSolidColorBrush(darkBg);
        using ID2D1SolidColorBrush darkFgBrush = _dcRenderTarget.CreateSolidColorBrush(darkFg);
        using ID2D1SolidColorBrush lightBgBrush = _dcRenderTarget.CreateSolidColorBrush(lightBg);
        using ID2D1SolidColorBrush lightFgBrush = _dcRenderTarget.CreateSolidColorBrush(lightFg);

        _dcRenderTarget.FillRectangle(new VorticeRect(0, 0, width, halfH), darkBgBrush);
        _dcRenderTarget.FillRectangle(new VorticeRect(0, halfH, width, height - halfH), lightBgBrush);

        float pad = 14f;
        float contentW = Math.Max(40f, width - pad * 2f);
        float size = Math.Clamp(request.FontSizeDip, 9f, 24f);
        string text = string.IsNullOrWhiteSpace(request.SampleText)
            ? "Sphinx of black quartz, judge my vow. 0123456789 Il1| O0"
            : request.SampleText;

        using IDWriteTextFormat format = _dwriteFactory.CreateTextFormat(
            request.FontFamilyName,
            null,
            Vortice.DirectWrite.FontWeight.Normal,
            Vortice.DirectWrite.FontStyle.Normal,
            Vortice.DirectWrite.FontStretch.Normal,
            size,
            "en-US");

        using IDWriteTextLayout topLayout = _dwriteFactory.CreateTextLayout(text, format, contentW, Math.Max(20f, halfH - pad * 2f));
        _dcRenderTarget.DrawTextLayout(new Vector2(pad, pad), topLayout, darkFgBrush);

        using IDWriteTextLayout bottomLayout = _dwriteFactory.CreateTextLayout(text, format, contentW, Math.Max(20f, height - halfH - pad * 2f));
        _dcRenderTarget.DrawTextLayout(new Vector2(pad, halfH + pad), bottomLayout, lightFgBrush);
    }

    private void DrawWaterfall(PreviewRenderRequest request, float width, float height, Color4 fg, Color4 muted, Color4 accent)
    {
        float pad = 16f;
        float y = pad;
        float contentW = Math.Max(40f, width - pad * 2f);
        using ID2D1SolidColorBrush fgBrush = _dcRenderTarget.CreateSolidColorBrush(fg);
        using ID2D1SolidColorBrush mutedBrush = _dcRenderTarget.CreateSolidColorBrush(muted);

        float[] sizes = [10f, 11f, 12f, 13f, 14f, 16f, 20f];
        foreach (float sz in sizes)
        {
            if (y + sz + 8f > height - 8f) break;

            string line = $"{sz:0}px  The quick brown fox jumps over 0123456789 — Il1| O0 => != {{}}";
            using IDWriteTextFormat format = _dwriteFactory.CreateTextFormat(
                request.FontFamilyName,
                null,
                Vortice.DirectWrite.FontWeight.Normal,
                Vortice.DirectWrite.FontStyle.Normal,
                Vortice.DirectWrite.FontStretch.Normal,
                sz,
                "en-US");
            using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(line, format, contentW, sz * 2f);
            _dcRenderTarget.DrawTextLayout(new Vector2(pad, y), layout, sz <= 11f ? mutedBrush : fgBrush);
            y += sz + 11f;
        }
    }

    private void DrawCodeSnippet(PreviewRenderRequest request, float width, float height, Color4 fg, Color4 muted)
    {
        float pad = 16f;
        float contentW = Math.Max(40f, width - pad * 2f);
        float size = Math.Clamp(request.FontSizeDip, 10f, 22f);
        string codeFont = request.FontFamilyName.Contains("Mono", StringComparison.OrdinalIgnoreCase)
            || request.FontFamilyName.Contains("Consolas", StringComparison.OrdinalIgnoreCase)
            || request.FontFamilyName.Contains("Courier", StringComparison.OrdinalIgnoreCase)
            ? request.FontFamilyName
            : "Consolas";

        bool isLight = request.ThemeMode is PreviewThemeMode.LightSoft or PreviewThemeMode.PureWhite;
        Color4 commentColor = isLight ? FromRgb(0x00, 0x7A, 0x33) : FromRgb(0x6A, 0x99, 0x55);
        Color4 keywordColor = isLight ? FromRgb(0x00, 0x5A, 0xB5) : FromRgb(0x56, 0x9C, 0xD6);
        Color4 stringColor = isLight ? FromRgb(0xA3, 0x15, 0x15) : FromRgb(0xCE, 0x91, 0x78);

        using ID2D1SolidColorBrush fgBrush = _dcRenderTarget.CreateSolidColorBrush(fg);
        using ID2D1SolidColorBrush commentBrush = _dcRenderTarget.CreateSolidColorBrush(commentColor);
        using ID2D1SolidColorBrush keywordBrush = _dcRenderTarget.CreateSolidColorBrush(keywordColor);
        using ID2D1SolidColorBrush stringBrush = _dcRenderTarget.CreateSolidColorBrush(stringColor);
        using ID2D1SolidColorBrush mutedBrush = _dcRenderTarget.CreateSolidColorBrush(muted);

        (string Text, ID2D1SolidColorBrush Brush)[] lines =
        [
            ("// DirectWrite subpixel check: thin stems, punctuation & 1px edges", commentBrush),
            ("public sealed record OledProfile(int Gamma, int PixelStructure);", keywordBrush),
            ("var text = \"Il1| O0Q => != === [{()}] #4CC2FF\";", stringBrush),
            ("if (panel == OledPanel.QdOled && clearType == 0) ApplyGrayscale();", fgBrush),
            ("// Notice green/magenta fringes on thin stems when RGB ClearType is active", mutedBrush)
        ];

        float y = pad;
        foreach (var (line, brush) in lines)
        {
            if (y + size + 6f > height - 6f) break;
            using IDWriteTextFormat fmt = _dwriteFactory.CreateTextFormat(
                codeFont,
                null,
                Vortice.DirectWrite.FontWeight.Normal,
                Vortice.DirectWrite.FontStyle.Normal,
                Vortice.DirectWrite.FontStretch.Normal,
                size,
                "en-US");
            using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(line, fmt, contentW, size * 2f);
            _dcRenderTarget.DrawTextLayout(new Vector2(pad, y), layout, brush);
            y += size + 8f;
        }
    }

    private void DrawFringingStress(PreviewRenderRequest request, float width, float height, Color4 bg, Color4 fg, Color4 muted)
    {
        float pad = 16f;
        float contentW = Math.Max(40f, width - pad * 2f);
        float size = Math.Clamp(request.FontSizeDip, 10f, 20f);

        using ID2D1SolidColorBrush fgBrush = _dcRenderTarget.CreateSolidColorBrush(fg);
        using ID2D1SolidColorBrush mutedBrush = _dcRenderTarget.CreateSolidColorBrush(muted);

        // Draw crisp 1px reference hairlines to compare against text stems
        for (int i = 0; i < 6; i++)
        {
            float x = pad + i * 18f;
            _dcRenderTarget.DrawLine(new Vector2(x, pad), new Vector2(x, pad + 18f), fgBrush, 1.0f);
        }

        string label = "1px stems   |   Il1|   O0Q   mmnn   wwvv   eeeaaasss   ===   !=   ->";
        using IDWriteTextFormat fmt = _dwriteFactory.CreateTextFormat(
            request.FontFamilyName,
            null,
            Vortice.DirectWrite.FontWeight.Normal,
            Vortice.DirectWrite.FontStyle.Normal,
            Vortice.DirectWrite.FontStretch.Normal,
            size,
            "en-US");
        using IDWriteTextLayout row1 = _dwriteFactory.CreateTextLayout(label, fmt, contentW, 48f);
        _dcRenderTarget.DrawTextLayout(new Vector2(pad + 120f, pad), row1, fgBrush);

        float halfY = MathF.Max(pad + 50f, height * 0.5f);
        bool isDarkBg = request.ThemeMode is PreviewThemeMode.DarkCharcoal or PreviewThemeMode.PureBlack or PreviewThemeMode.VsCodeDark;
        Color4 altBg = isDarkBg ? FromRgb(0xFF, 0xFF, 0xFF) : FromRgb(0x00, 0x00, 0x00);
        Color4 altFg = isDarkBg ? FromRgb(0x00, 0x00, 0x00) : FromRgb(0xFF, 0xFF, 0xFF);

        using ID2D1SolidColorBrush altBgBrush = _dcRenderTarget.CreateSolidColorBrush(altBg);
        using ID2D1SolidColorBrush altFgBrush = _dcRenderTarget.CreateSolidColorBrush(altFg);

        _dcRenderTarget.FillRectangle(new VorticeRect(0, halfY, width, height - halfY), altBgBrush);
        string bottomText = "High-contrast inversion strip: Hamburgefonstiv 0123456789 Il1| [{()}]";
        using IDWriteTextLayout row2 = _dwriteFactory.CreateTextLayout(bottomText, fmt, contentW, Math.Max(20f, height - halfY - pad));
        _dcRenderTarget.DrawTextLayout(new Vector2(pad, halfY + 14f), row2, altFgBrush);

        using IDWriteTextFormat smallFmt = _dwriteFactory.CreateTextFormat(
            request.FontFamilyName,
            null,
            Vortice.DirectWrite.FontWeight.Normal,
            Vortice.DirectWrite.FontStyle.Normal,
            Vortice.DirectWrite.FontStretch.Normal,
            11f,
            "en-US");
        using IDWriteTextLayout noteLayout = _dwriteFactory.CreateTextLayout(
            "Inspect the Pixel Loupe: RGB ClearType adds cyan/red/green/magenta edges; Flat Grayscale keeps R=G=B.",
            smallFmt,
            contentW,
            30f);
        _dcRenderTarget.DrawTextLayout(new Vector2(pad, halfY - 24f), noteLayout, mutedBrush);
    }

    private void DrawOpticalCalibrationTarget(PreviewRenderRequest request, float width, float height)
    {
        var pureBlack = FromRgb(0x00, 0x00, 0x00);
        var darkFg = FromRgb(0xF0, 0xF0, 0xF0);
        var lightBg = FromRgb(0xFF, 0xFF, 0xFF);
        var lightFg = FromRgb(0x12, 0x12, 0x12);

        using ID2D1SolidColorBrush pureBlackBrush = _dcRenderTarget.CreateSolidColorBrush(pureBlack);
        using ID2D1SolidColorBrush darkFgBrush = _dcRenderTarget.CreateSolidColorBrush(darkFg);
        using ID2D1SolidColorBrush lightBgBrush = _dcRenderTarget.CreateSolidColorBrush(lightBg);
        using ID2D1SolidColorBrush lightFgBrush = _dcRenderTarget.CreateSolidColorBrush(lightFg);

        // 4 Distinct High-Saturation Solid Corner Alignment Beacons (Green TL, Cyan TR, Magenta BL, Yellow BR)
        using ID2D1SolidColorBrush tlBrush = _dcRenderTarget.CreateSolidColorBrush(FromRgb(0x00, 0xFF, 0x3B));
        using ID2D1SolidColorBrush trBrush = _dcRenderTarget.CreateSolidColorBrush(FromRgb(0x00, 0xF0, 0xFF));
        using ID2D1SolidColorBrush blBrush = _dcRenderTarget.CreateSolidColorBrush(FromRgb(0xFF, 0x00, 0xCC));
        using ID2D1SolidColorBrush brBrush = _dcRenderTarget.CreateSolidColorBrush(FromRgb(0xFF, 0xE6, 0x00));

        _dcRenderTarget.Clear(pureBlack);

        float sq = Math.Clamp(MathF.Min(width, height) * 0.064f, 30f, 44f);
        float margin = 16f;

        // Top-Left (Green)
        _dcRenderTarget.FillRectangle(new VorticeRect(margin, margin, sq, sq), tlBrush);

        // Top-Right (Cyan)
        _dcRenderTarget.FillRectangle(new VorticeRect(width - margin - sq, margin, sq, sq), trBrush);

        // Bottom-Left (Magenta)
        _dcRenderTarget.FillRectangle(new VorticeRect(margin, height - margin - sq, sq, sq), blBrush);

        // Bottom-Right (Yellow)
        _dcRenderTarget.FillRectangle(new VorticeRect(width - margin - sq, height - margin - sq, sq, sq), brBrush);

        float pad = margin + sq + 18f;
        float contentW = Math.Max(140f, width - pad * 2f);

        // 5-Step Neutral Gray Ramp (0%, 25%, 50%, 75%, 100%) for WB & Gamma Reference
        float rampY = margin + 8f;
        float rampH = 18f;
        float stepW = contentW / 5f;
        byte[] rampLevels = [0, 64, 128, 192, 255];
        for (int i = 0; i < 5; i++)
        {
            byte v = rampLevels[i];
            using ID2D1SolidColorBrush stepBrush = _dcRenderTarget.CreateSolidColorBrush(FromRgb(v, v, v));
            _dcRenderTarget.FillRectangle(new VorticeRect(pad + i * stepW, rampY, stepW - 2f, rampH), stepBrush);
        }

        // Dark OLED Region (Pure Black #000000) cleanly below both the gray ramp and top beacons
        float darkBlockY = MathF.Max(rampY + rampH + 12f, margin + sq + 14f);
        float darkBlockH = MathF.Max(110f, (height - darkBlockY - pad) * 0.48f);
        _dcRenderTarget.FillRectangle(new VorticeRect(pad, darkBlockY, contentW, darkBlockH), pureBlackBrush);

        using IDWriteTextFormat fmt14 = _dwriteFactory.CreateTextFormat("Segoe UI", null, Vortice.DirectWrite.FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, Vortice.DirectWrite.FontStretch.Normal, 14f, "en-US");
        using IDWriteTextFormat fmt11 = _dwriteFactory.CreateTextFormat("Segoe UI", null, Vortice.DirectWrite.FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, Vortice.DirectWrite.FontStretch.Normal, 11f, "en-US");
        using IDWriteTextFormat fmtMono = _dwriteFactory.CreateTextFormat("Consolas", null, Vortice.DirectWrite.FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, Vortice.DirectWrite.FontStretch.Normal, 14f, "en-US");

        using IDWriteTextLayout darkL1 = _dwriteFactory.CreateTextLayout("DARK OLED (#000000) · Il1| O0Q Hamburgefonstiv eacgmrw 0123456789", fmt14, contentW - 24f, 40f);
        using IDWriteTextLayout darkL2 = _dwriteFactory.CreateTextLayout("11px UI: Settings · DisplayPort · DirectWrite · Subpixel Anti-Halation Check", fmt11, contentW - 24f, 30f);
        using IDWriteTextLayout darkL3 = _dwriteFactory.CreateTextLayout("var oled = Sharpness <= 50 ? \"Clean\" : \"Halos\"; [{()}] => != ===", fmtMono, contentW - 24f, 36f);

        _dcRenderTarget.DrawTextLayout(new Vector2(pad + 12f, darkBlockY + 10f), darkL1, darkFgBrush);
        _dcRenderTarget.DrawTextLayout(new Vector2(pad + 12f, darkBlockY + 42f), darkL2, darkFgBrush);
        _dcRenderTarget.DrawTextLayout(new Vector2(pad + 12f, darkBlockY + 68f), darkL3, darkFgBrush);

        // 1px/2px Edge Step Bars on Dark Side for Ringing Measurement
        for (int i = 0; i < 10; i++)
        {
            float bx = pad + 14f + i * 18f;
            _dcRenderTarget.DrawLine(new Vector2(bx, darkBlockY + darkBlockH - 24f), new Vector2(bx, darkBlockY + darkBlockH - 6f), darkFgBrush, (i % 2 == 0) ? 1f : 2f);
        }

        // Light Mode Region (#FFFFFF)
        float lightBlockY = darkBlockY + darkBlockH + 12f;
        float lightBlockH = MathF.Max(110f, height - lightBlockY - pad);
        _dcRenderTarget.FillRectangle(new VorticeRect(pad, lightBlockY, contentW, lightBlockH), lightBgBrush);

        using IDWriteTextLayout lightL1 = _dwriteFactory.CreateTextLayout("LIGHT PAPER (#FFFFFF) · Il1| O0Q Hamburgefonstiv eacgmrw 0123456789", fmt14, contentW - 24f, 40f);
        using IDWriteTextLayout lightL2 = _dwriteFactory.CreateTextLayout("11px UI: Fringing Check · Thin stems expose green/magenta & cyan/red halos", fmt11, contentW - 24f, 30f);
        using IDWriteTextLayout lightL3 = _dwriteFactory.CreateTextLayout("if (pixelGeometry == Flat && gamma == 1.80) ZeroColorFringe();", fmtMono, contentW - 24f, 36f);

        _dcRenderTarget.DrawTextLayout(new Vector2(pad + 12f, lightBlockY + 10f), lightL1, lightFgBrush);
        _dcRenderTarget.DrawTextLayout(new Vector2(pad + 12f, lightBlockY + 42f), lightL2, lightFgBrush);
        _dcRenderTarget.DrawTextLayout(new Vector2(pad + 12f, lightBlockY + 68f), lightL3, lightFgBrush);

        // 1px/2px Edge Step Bars on Light Side for Ringing & Subpixel Edge Measurement
        for (int i = 0; i < 10; i++)
        {
            float bx = pad + 14f + i * 18f;
            _dcRenderTarget.DrawLine(new Vector2(bx, lightBlockY + lightBlockH - 24f), new Vector2(bx, lightBlockY + lightBlockH - 6f), lightFgBrush, (i % 2 == 0) ? 1f : 2f);
        }
    }

    /// <summary>
    /// Creates an integer-zoomed nearest-neighbor crop around a pixel coordinate, optionally simulating
    /// physical OLED subpixel emitter layouts (RWBG, RGWB, QD-OLED Triangle, RGB/BGR Stripe).
    /// </summary>
    public static WriteableBitmap CreateLoupeBitmap(
        WriteableBitmap source,
        int centerPixelX,
        int centerPixelY,
        int sampleWidth = 42,
        int sampleHeight = 20,
        int zoomFactor = 6,
        SubpixelLoupeMode loupeMode = SubpixelLoupeMode.FlatPixels)
    {
        ArgumentNullException.ThrowIfNull(source);
        sampleWidth = Math.Clamp(sampleWidth, 8, 128);
        sampleHeight = Math.Clamp(sampleHeight, 8, 64);
        zoomFactor = Math.Clamp(zoomFactor, 2, 16);
        if (loupeMode != SubpixelLoupeMode.FlatPixels && zoomFactor < 6)
        {
            zoomFactor = 6;
        }

        int srcW = source.PixelWidth;
        int srcH = source.PixelHeight;
        int srcStride = srcW * 4;
        byte[] srcPixels = new byte[srcH * srcStride];
        source.CopyPixels(srcPixels, srcStride, 0);

        int startX = Math.Clamp(centerPixelX - sampleWidth / 2, 0, Math.Max(0, srcW - sampleWidth));
        int startY = Math.Clamp(centerPixelY - sampleHeight / 2, 0, Math.Max(0, srcH - sampleHeight));

        int outW = sampleWidth * zoomFactor;
        int outH = sampleHeight * zoomFactor;
        int outStride = outW * 4;
        byte[] outPixels = new byte[outH * outStride];

        for (int sy = 0; sy < sampleHeight; sy++)
        {
            int clampedSy = Math.Min(startY + sy, srcH - 1);
            for (int sx = 0; sx < sampleWidth; sx++)
            {
                int clampedSx = Math.Min(startX + sx, srcW - 1);
                int srcIdx = clampedSy * srcStride + clampedSx * 4;
                byte b = srcPixels[srcIdx];
                byte g = srcPixels[srcIdx + 1];
                byte r = srcPixels[srcIdx + 2];

                for (int zy = 0; zy < zoomFactor; zy++)
                {
                    int outY = sy * zoomFactor + zy;
                    int rowBase = outY * outStride;
                    bool isGridRow = zoomFactor >= 5 && zy == zoomFactor - 1;

                    for (int zx = 0; zx < zoomFactor; zx++)
                    {
                        int outX = sx * zoomFactor + zx;
                        int outIdx = rowBase + outX * 4;
                        bool isGridCol = zoomFactor >= 5 && zx == zoomFactor - 1;

                        if (loupeMode == SubpixelLoupeMode.FlatPixels)
                        {
                            if (isGridRow || isGridCol)
                            {
                                outPixels[outIdx] = (byte)(b * 0.85);
                                outPixels[outIdx + 1] = (byte)(g * 0.85);
                                outPixels[outIdx + 2] = (byte)(r * 0.85);
                                outPixels[outIdx + 3] = 255;
                            }
                            else
                            {
                                outPixels[outIdx] = b;
                                outPixels[outIdx + 1] = g;
                                outPixels[outIdx + 2] = r;
                                outPixels[outIdx + 3] = 255;
                            }
                        }
                        else
                        {
                            var (pr, pg, pb) = SamplePhysicalSubpixel(r, g, b, zx, zy, zoomFactor, loupeMode);
                            outPixels[outIdx] = pb;
                            outPixels[outIdx + 1] = pg;
                            outPixels[outIdx + 2] = pr;
                            outPixels[outIdx + 3] = 255;
                        }
                    }
                }
            }
        }

        var loupe = new WriteableBitmap(outW, outH, 96, 96, WpfPixelFormats.Bgr32, null);
        loupe.WritePixels(new Int32Rect(0, 0, outW, outH), outPixels, outStride, 0);
        if (loupe.CanFreeze)
        {
            loupe.Freeze();
        }
        return loupe;
    }

    private static (byte R, byte G, byte B) SamplePhysicalSubpixel(
        byte r, byte g, byte b,
        int zx, int zy, int zoom,
        SubpixelLoupeMode mode)
    {
        // Thin black matrix border around each pixel cell
        if (zy == zoom - 1 || zx == zoom - 1)
        {
            return (0, 0, 0);
        }

        int active = zoom - 1;
        switch (mode)
        {
            case SubpixelLoupeMode.RgbStripe:
            {
                int slot = (zx * 3) / active;
                return slot switch { 0 => (r, 0, 0), 1 => (0, g, 0), _ => (0, 0, b) };
            }
            case SubpixelLoupeMode.BgrStripe:
            {
                int slot = (zx * 3) / active;
                return slot switch { 0 => (0, 0, b), 1 => (0, g, 0), _ => (r, 0, 0) };
            }
            case SubpixelLoupeMode.WoledRwbg:
            {
                byte w = Math.Min(r, Math.Min(g, b));
                byte rr = (byte)Math.Clamp(r - w / 2, 0, 255);
                byte gg = (byte)Math.Clamp(g - w / 2, 0, 255);
                byte bb = (byte)Math.Clamp(b - w / 2, 0, 255);
                int slot = (zx * 4) / active;
                return slot switch { 0 => (rr, 0, 0), 1 => (w, w, w), 2 => (0, 0, bb), _ => (0, gg, 0) };
            }
            case SubpixelLoupeMode.WoledRgwb:
            {
                byte w = Math.Min(r, Math.Min(g, b));
                byte rr = (byte)Math.Clamp(r - w / 2, 0, 255);
                byte gg = (byte)Math.Clamp(g - w / 2, 0, 255);
                byte bb = (byte)Math.Clamp(b - w / 2, 0, 255);
                int slot = (zx * 4) / active;
                return slot switch { 0 => (rr, 0, 0), 1 => (0, gg, 0), 2 => (w, w, w), _ => (0, 0, bb) };
            }
            case SubpixelLoupeMode.QdOledTriangle:
            {
                // Top half: large Green subpixel centered; Bottom half: Red (left) & Blue (right)
                if (zy < active / 2)
                {
                    return (zx >= 1 && zx < active - 1) ? ((byte)0, g, (byte)0) : ((byte)0, (byte)(g / 3), (byte)0);
                }
                return zx < active / 2 ? (r, (byte)0, (byte)0) : ((byte)0, (byte)0, b);
            }
            default:
                return (r, g, b);
        }
    }

    private static (Color4 Bg, Color4 Fg, Color4 Muted, Color4 Accent) GetThemeColors(PreviewThemeMode mode) => mode switch
    {
        PreviewThemeMode.PureBlack => (FromRgb(0x00, 0x00, 0x00), FromRgb(0xF2, 0xF5, 0xFA), FromRgb(0x98, 0xA2, 0xB3), FromRgb(0x4C, 0xC2, 0xFF)),
        PreviewThemeMode.VsCodeDark => (FromRgb(0x1E, 0x1E, 0x1E), FromRgb(0xD4, 0xD4, 0xD4), FromRgb(0x85, 0x85, 0x85), FromRgb(0x56, 0x9C, 0xD6)),
        PreviewThemeMode.LightSoft => (FromRgb(0xF5, 0xF5, 0xF7), FromRgb(0x18, 0x1A, 0x1F), FromRgb(0x5C, 0x64, 0x73), FromRgb(0x00, 0x67, 0xC0)),
        PreviewThemeMode.PureWhite => (FromRgb(0xFF, 0xFF, 0xFF), FromRgb(0x14, 0x14, 0x14), FromRgb(0x5C, 0x5C, 0x5C), FromRgb(0x00, 0x67, 0xC0)),
        _ => (FromRgb(0x12, 0x14, 0x18), FromRgb(0xEA, 0xEE, 0xF5), FromRgb(0x94, 0xA0, 0xB4), FromRgb(0x4C, 0xC2, 0xFF))
    };

    private static Color4 FromRgb(byte r, byte g, byte b)
        => new(r / 255f, g / 255f, b / 255f, 1.0f);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _dcRenderTarget.Dispose();
        _dwriteFactory.Dispose();
        _d2dFactory.Dispose();
    }
}
