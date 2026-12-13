using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using QRCoder;

namespace OledLens.Services;

public sealed record PhoneUploadFeedback(
    bool Accepted,
    string Message,
    double? OverallScore = null,
    double? FringingScore = null,
    double? AcutanceScore = null,
    bool FramedOk = false,
    bool FocusOk = false,
    bool ShutterOk = false,
    bool ExposureOk = false,
    bool AllGood = false,
    string ActiveLabel = "",
    int CapturedCount = 0,
    int TotalCandidates = 0);

/// <summary>
/// Embedded plain-HTTP companion server for iPhone Safari on local LAN / USB-tether networks.
/// Uses native &lt;input type="file" accept="image/*" capture="environment"&gt; so full-resolution
/// photos + EXIF telemetry work directly over plain HTTP with zero TLS/certificate prompts.
/// </summary>
public sealed class PhoneCameraServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private WebApplication? _app;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private Timer? _heartbeatWatchTimer;
    private DateTime _lastHeartbeatUtc = DateTime.MinValue;
    private bool _wasConnected;

    public int HttpPort { get; private set; }
    public bool IsRunning => _app is not null;
    public string HttpBaseUrl { get; private set; } = string.Empty;
    public string CaptureDirectory { get; }

    public string CurrentTargetLabel { get; set; } = "Ready — select Sweep Depth and start guided calibration";
    public string CurrentTargetSubtitle { get; set; } = "Point your iPhone at the framed OLED target box.";
    public int CurrentCandidateIndex { get; set; }
    public int TotalCandidates { get; set; }
    public int CapturedCount { get; set; }
    public string SessionPhase { get; set; } = "Setup";

    public string QualityStatusText { get; set; } = "Snap a target photo from your iPhone to inspect framing & focus";
    public bool QualityFramedOk { get; set; }
    public bool QualityFocusOk { get; set; }
    public bool QualityShutterOk { get; set; }
    public bool QualityExposureOk { get; set; }

    public bool IsPhoneConnected =>
        _lastHeartbeatUtc != DateTime.MinValue &&
        (DateTime.UtcNow - _lastHeartbeatUtc) < TimeSpan.FromSeconds(15);

    public string? LastUserAgent { get; private set; }

    public Func<string, string, string?, Task<PhoneUploadFeedback>>? OnPhotoCapturedAsync { get; set; }
    public event Action<string, string>? VideoCaptured;
    public event Action<string>? RemoteStepRequested;
    public event Action? RemoteFinishRequested;
    public event Action<bool>? PhoneConnectionChanged;

    public PhoneCameraServer(string? captureDirectory = null)
    {
        CaptureDirectory = captureDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OledLens",
            "captures");
        Directory.CreateDirectory(CaptureDirectory);
    }

    public async Task<string> StartAsync(int httpPort = 8088, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_app is not null)
                return HttpBaseUrl;

            Directory.CreateDirectory(CaptureDirectory);

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = Array.Empty<string>(),
                ContentRootPath = AppContext.BaseDirectory
            });
            builder.Logging.ClearProviders();

            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Limits.MaxRequestBodySize = 260L * 1024 * 1024;
                options.ListenAnyIP(httpPort);
            });

            var app = builder.Build();
            MapRoutes(app);

            await app.StartAsync(ct).ConfigureAwait(false);

            var boundUrl = app.Urls.FirstOrDefault() ?? $"http://0.0.0.0:{httpPort}";
            int resolvedPort = httpPort;
            if (Uri.TryCreate(boundUrl.Replace("0.0.0.0", "127.0.0.1").Replace("[::]", "127.0.0.1"), UriKind.Absolute, out var parsed)
                && parsed.Port > 0)
            {
                resolvedPort = parsed.Port;
            }

            HttpPort = resolvedPort;
            string hostIp = DetectBestLanIp();
            HttpBaseUrl = $"http://{hostIp}:{HttpPort}/";
            _app = app;

            _heartbeatWatchTimer = new Timer(_ =>
            {
                bool connectedNow = IsPhoneConnected;
                if (connectedNow != _wasConnected)
                {
                    _wasConnected = connectedNow;
                    PhoneConnectionChanged?.Invoke(connectedNow);
                }
            }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));

            return HttpBaseUrl;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _heartbeatWatchTimer?.Dispose();
            _heartbeatWatchTimer = null;
            _wasConnected = false;
            _lastHeartbeatUtc = DateTime.MinValue;

            if (_app is not null)
            {
                try
                {
                    await _app.StopAsync().ConfigureAwait(false);
                    await _app.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
                _app = null;
            }

            HttpBaseUrl = string.Empty;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }

    private void MapRoutes(WebApplication app)
    {
        app.MapGet("/", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            ctx.Response.Headers.Pragma = "no-cache";
            return Results.Content(BuildMobileHtml(), "text/html; charset=utf-8");
        });

        app.MapGet("/api/status", () =>
        {
            return Results.Json(BuildStatusPayload(), JsonOptions);
        });

        app.MapPost("/api/heartbeat", (HttpContext ctx) =>
        {
            MarkPhoneSeen(ctx);
            return Results.Json(new
            {
                ok = true,
                phoneConnected = true,
                targetLabel = CurrentTargetLabel,
                candidateIndex = CurrentCandidateIndex,
                totalCandidates = TotalCandidates,
                capturedCount = CapturedCount
            }, JsonOptions);
        });

        app.MapPost("/api/upload", async (HttpContext ctx, CancellationToken ct) =>
        {
            MarkPhoneSeen(ctx);

            var formFeature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (formFeature is { IsReadOnly: false })
                formFeature.MaxRequestBodySize = 100L * 1024 * 1024;

            string? savedPath = null;
            string lensHint = ctx.Request.Query["lens"].FirstOrDefault() ?? "iPhone Safari Camera";
            string sourceLabel = ctx.Request.Query["sourceLabel"].FirstOrDefault() ?? CurrentTargetLabel;

            if (ctx.Request.HasFormContentType)
            {
                var form = await ctx.Request.ReadFormAsync(ct).ConfigureAwait(false);
                if (form.TryGetValue("lens", out var lensVal) && !string.IsNullOrWhiteSpace(lensVal))
                    lensHint = lensVal.ToString();
                if (form.TryGetValue("sourceLabel", out var labelVal) && !string.IsNullOrWhiteSpace(labelVal))
                    sourceLabel = labelVal.ToString();

                var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                if (file is null || file.Length <= 0)
                    return Results.BadRequest(new { accepted = false, message = "No photo file received." });

                if (file.Length > 80L * 1024 * 1024)
                    return Results.BadRequest(new { accepted = false, message = "Photo exceeds 80 MB limit." });

                string ext = NormalizeImageExtension(file.FileName, file.ContentType);
                savedPath = CreateUniqueCapturePath("iphone", ext);
                await using var fs = new FileStream(savedPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await file.CopyToAsync(fs, ct).ConfigureAwait(false);
            }
            else
            {
                if (ctx.Request.ContentLength is > 80L * 1024 * 1024)
                    return Results.BadRequest(new { accepted = false, message = "Photo exceeds 80 MB limit." });

                string ext = NormalizeImageExtension(null, ctx.Request.ContentType);
                savedPath = CreateUniqueCapturePath("iphone", ext);
                await using var fs = new FileStream(savedPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await ctx.Request.Body.CopyToAsync(fs, ct).ConfigureAwait(false);
                if (fs.Length <= 0)
                {
                    fs.Close();
                    TryDelete(savedPath);
                    return Results.BadRequest(new { accepted = false, message = "Empty photo upload." });
                }
            }

            if (OnPhotoCapturedAsync is not null)
            {
                var feedback = await OnPhotoCapturedAsync(savedPath, sourceLabel, lensHint).ConfigureAwait(false);
                return Results.Json(feedback, JsonOptions);
            }

            return Results.Json(new PhoneUploadFeedback(
                Accepted: true,
                Message: $"Saved {Path.GetFileName(savedPath)}",
                FramedOk: true,
                FocusOk: true,
                ShutterOk: true,
                ExposureOk: true,
                AllGood: true,
                ActiveLabel: CurrentTargetLabel,
                CapturedCount: CapturedCount,
                TotalCandidates: TotalCandidates), JsonOptions);
        });

        app.MapPost("/api/upload-video", async (HttpContext ctx, CancellationToken ct) =>
        {
            MarkPhoneSeen(ctx);

            var formFeature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (formFeature is { IsReadOnly: false })
                formFeature.MaxRequestBodySize = 260L * 1024 * 1024;

            string lensHint = ctx.Request.Query["lens"].FirstOrDefault() ?? "iPhone Focus Sweep Video";
            string savedPath;

            if (ctx.Request.HasFormContentType)
            {
                var form = await ctx.Request.ReadFormAsync(ct).ConfigureAwait(false);
                if (form.TryGetValue("lens", out var lensVal) && !string.IsNullOrWhiteSpace(lensVal))
                    lensHint = lensVal.ToString();

                var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                if (file is null || file.Length <= 0)
                    return Results.BadRequest(new { accepted = false, message = "No video file received." });

                if (file.Length > 250L * 1024 * 1024)
                    return Results.BadRequest(new { accepted = false, message = "Video exceeds 250 MB limit." });

                string ext = Path.GetExtension(file.FileName);
                if (string.IsNullOrWhiteSpace(ext) || ext.Length > 8)
                    ext = ".mov";

                savedPath = CreateUniqueCapturePath("sweep", ext);
                await using var fs = new FileStream(savedPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await file.CopyToAsync(fs, ct).ConfigureAwait(false);
            }
            else
            {
                string ext = string.Equals(ctx.Request.ContentType, "video/mp4", StringComparison.OrdinalIgnoreCase)
                    ? ".mp4"
                    : ".mov";
                savedPath = CreateUniqueCapturePath("sweep", ext);
                await using var fs = new FileStream(savedPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await ctx.Request.Body.CopyToAsync(fs, ct).ConfigureAwait(false);
                if (fs.Length <= 0)
                {
                    fs.Close();
                    TryDelete(savedPath);
                    return Results.BadRequest(new { accepted = false, message = "Empty video upload." });
                }
            }

            VideoCaptured?.Invoke(savedPath, lensHint);
            return Results.Json(new
            {
                accepted = true,
                path = savedPath,
                message = $"Video saved: {Path.GetFileName(savedPath)}"
            }, JsonOptions);
        });

        app.MapPost("/api/step", async (HttpContext ctx) =>
        {
            MarkPhoneSeen(ctx);
            string? dir = ctx.Request.Query["direction"].FirstOrDefault();

            if (string.IsNullOrWhiteSpace(dir) && ctx.Request.ContentLength > 0)
            {
                try
                {
                    using var doc = await JsonDocument.ParseAsync(ctx.Request.Body).ConfigureAwait(false);
                    if (doc.RootElement.TryGetProperty("direction", out var prop))
                        dir = prop.GetString();
                }
                catch
                {
                }
            }

            dir = (dir ?? "next").Trim().ToLowerInvariant();
            RemoteStepRequested?.Invoke(dir);
            if (dir == "finish")
                RemoteFinishRequested?.Invoke();

            return Results.Json(new
            {
                ok = true,
                direction = dir,
                status = BuildStatusPayload()
            }, JsonOptions);
        });

        app.MapPost("/api/finish", () =>
        {
            RemoteFinishRequested?.Invoke();
            return Results.Json(new { ok = true, status = BuildStatusPayload() }, JsonOptions);
        });
    }

    private object BuildStatusPayload() => new
    {
        ok = true,
        httpPort = HttpPort,
        targetLabel = CurrentTargetLabel,
        targetSubtitle = CurrentTargetSubtitle,
        candidateIndex = CurrentCandidateIndex,
        totalCandidates = TotalCandidates,
        capturedCount = CapturedCount,
        sessionPhase = SessionPhase,
        qualityText = QualityStatusText,
        framedOk = QualityFramedOk,
        focusOk = QualityFocusOk,
        shutterOk = QualityShutterOk,
        exposureOk = QualityExposureOk,
        phoneConnected = IsPhoneConnected
    };

    private void MarkPhoneSeen(HttpContext ctx)
    {
        _lastHeartbeatUtc = DateTime.UtcNow;
        if (ctx.Request.Headers.TryGetValue("User-Agent", out var ua) && !string.IsNullOrWhiteSpace(ua))
            LastUserAgent = ua.ToString();

        if (!_wasConnected)
        {
            _wasConnected = true;
            PhoneConnectionChanged?.Invoke(true);
        }
    }

    private string CreateUniqueCapturePath(string prefix, string extension)
    {
        Directory.CreateDirectory(CaptureDirectory);
        string safeExt = extension.StartsWith('.') ? extension : "." + extension;
        string name = $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}"[..36] + safeExt;
        return Path.Combine(CaptureDirectory, name);
    }

    private static string NormalizeImageExtension(string? fileName, string? contentType)
    {
        string ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg" or ".png" or ".heic" or ".heif" or ".dng" or ".webp" or ".bmp" or ".tif" or ".tiff")
            return ext;

        return contentType?.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/heic" => ".heic",
            "image/heif" => ".heif",
            "image/webp" => ".webp",
            _ => ".jpg"
        };
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>
    /// Picks the best reachable LAN/USB-tether IPv4 address for the iPhone to open over HTTP.
    /// </summary>
    public static string DetectBestLanIp()
    {
        try
        {
            var candidates = new List<(int Priority, string Ip)>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                string desc = $"{ni.Name} {ni.Description}".ToLowerInvariant();
                if (desc.Contains("hyper-v") || desc.Contains("vethernet") || desc.Contains("vmware")
                    || desc.Contains("virtualbox") || desc.Contains("wsl") || desc.Contains("tailscale")
                    || desc.Contains("zerotier") || desc.Contains("wireguard"))
                {
                    continue;
                }

                bool hasGateway = ni.GetIPProperties().GatewayAddresses
                    .Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(g.Address));

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    if (IPAddress.IsLoopback(ua.Address))
                        continue;

                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal))
                        continue;

                    int priority = 50;
                    if (desc.Contains("apple") || ip.StartsWith("172.20.10.", StringComparison.Ordinal))
                        priority = 10; // Apple USB tethering / Personal Hotspot
                    else if (hasGateway && ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet)
                        priority = 20;
                    else if (hasGateway && ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                        priority = 25;
                    else if (hasGateway)
                        priority = 30;

                    candidates.Add((priority, ip));
                }
            }

            if (candidates.Count > 0)
                return candidates.OrderBy(c => c.Priority).First().Ip;
        }
        catch
        {
        }

        return "127.0.0.1";
    }

    public static BitmapSource GenerateQrCode(string url)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var pngQr = new PngByteQRCode(data);
        byte[] bytes = pngQr.GetGraphic(10);

        using var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static string BuildMobileHtml() => """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover" />
<title>OledLens iPhone Companion</title>
<style>
  :root {
    --bg: #080b11;
    --card: #121722;
    --border: #243044;
    --text: #f3f6fc;
    --muted: #93a3bc;
    --accent: #38bdf8;
    --good-bg: #0e3222;
    --good-bd: #22c55e;
    --bad-bg: #321319;
    --bad-bd: #ef4444;
  }
  * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
  body {
    margin: 0;
    padding: 16px 14px 36px;
    background: var(--bg);
    color: var(--text);
    font-family: -apple-system, BlinkMacSystemFont, "SF Pro Text", system-ui, sans-serif;
  }
  .wrap { max-width: 520px; margin: 0 auto; display: flex; flex-direction: column; gap: 12px; }
  .card {
    background: var(--card);
    border: 1px solid var(--border);
    border-radius: 16px;
    padding: 14px 16px;
  }
  .row { display: flex; align-items: center; justify-content: space-between; gap: 10px; }
  .title { font-size: 18px; font-weight: 700; letter-spacing: -0.01em; }
  .sub { font-size: 13px; color: var(--muted); line-height: 1.4; }
  .badge {
    font-size: 11px; font-weight: 700; padding: 4px 10px; border-radius: 999px;
    border: 1px solid var(--good-bd); background: var(--good-bg); color: #86efac;
    white-space: nowrap;
  }
  .target-name { font-size: 15px; font-weight: 600; color: var(--accent); margin-top: 6px; }
  .progress { font-size: 12px; color: var(--muted); margin-top: 4px; }
  .pills { display: grid; grid-template-columns: repeat(2, 1fr); gap: 8px; margin-top: 10px; }
  .pill {
    border-radius: 12px; padding: 9px 10px; font-size: 13px; font-weight: 600;
    border: 1px solid var(--bad-bd); background: var(--bad-bg); color: #fecaca;
    display: flex; align-items: center; justify-content: space-between;
  }
  .pill.ok {
    border-color: var(--good-bd); background: var(--good-bg); color: #bbf7d0;
  }
  .capture-btn {
    display: block; width: 100%; text-align: center; cursor: pointer;
    background: linear-gradient(135deg, #0284c7, #2563eb);
    color: #fff; font-weight: 700; font-size: 17px;
    padding: 16px 14px; border-radius: 14px; border: 0;
    box-shadow: 0 8px 24px rgba(37, 99, 235, 0.35);
  }
  .video-btn {
    display: block; width: 100%; text-align: center; cursor: pointer;
    background: #172030; color: var(--text); font-weight: 600; font-size: 14px;
    padding: 12px 14px; border-radius: 12px; border: 1px solid var(--border);
    margin-top: 8px;
  }
  input[type="file"] { display: none; }
  .controls { display: grid; grid-template-columns: repeat(2, 1fr); gap: 8px; }
  button.ctrl {
    background: #192233; color: var(--text); border: 1px solid var(--border);
    border-radius: 12px; padding: 12px 10px; font-size: 14px; font-weight: 600; cursor: pointer;
  }
  button.ctrl.primary { background: #143652; border-color: #38bdf8; color: #e0f2fe; }
  button.ctrl.done { background: #123828; border-color: #22c55e; color: #dcfce7; }
  .score-row { display: grid; grid-template-columns: repeat(3, 1fr); gap: 8px; margin-top: 10px; }
  .metric { background: #0d121c; border: 1px solid var(--border); border-radius: 10px; padding: 8px; text-align: center; }
  .metric .v { font-size: 18px; font-weight: 700; color: #fff; }
  .metric .k { font-size: 11px; color: var(--muted); margin-top: 2px; }
  .guidance { font-size: 13px; color: #e2e8f0; margin-top: 8px; line-height: 1.4; }
</style>
</head>
<body>
<div class="wrap">
  <div class="card">
    <div class="row">
      <div class="title">OledLens Companion</div>
      <div id="connBadge" class="badge">HTTP Direct · Zero TLS</div>
    </div>
    <div id="targetLabel" class="target-name">Connecting to PC...</div>
    <div id="progressText" class="progress">Waiting for status</div>
  </div>

  <div class="card">
    <label class="capture-btn" for="photoInput">
      📷 Take Photo of Target
    </label>
    <input id="photoInput" type="file" accept="image/*" capture="environment" />

    <label class="video-btn" for="videoInput">
      🎥 Record Short Focus Sweep Video (Optional)
    </label>
    <input id="videoInput" type="file" accept="video/*" capture="environment" />

    <div id="uploadMsg" class="guidance">
      Point your iPhone camera square at the 4 colored corner markers (0.5x Macro or 1x Main) and tap Take Photo.
    </div>
  </div>

  <div class="card">
    <div class="sub">Last Capture Quality Checks</div>
    <div class="pills">
      <div id="pillFramed" class="pill"><span>Framed</span><span>●</span></div>
      <div id="pillFocus" class="pill"><span>Focus</span><span>●</span></div>
      <div id="pillShutter" class="pill"><span>Shutter</span><span>●</span></div>
      <div id="pillExposure" class="pill"><span>Exposure</span><span>●</span></div>
    </div>
    <div id="scoreRow" class="score-row" style="display:none;">
      <div class="metric"><div id="mOverall" class="v">--</div><div class="k">Overall</div></div>
      <div class="metric"><div id="mFringing" class="v">--</div><div class="k">Clean Edge</div></div>
      <div class="metric"><div id="mAcutance" class="v">--</div><div class="k">Sharpness</div></div>
    </div>
  </div>

  <div class="card">
    <div class="sub" style="margin-bottom:8px;">PC Target Controls</div>
    <div class="controls">
      <button class="ctrl" onclick="stepTarget('prev')">◀ Prev Target</button>
      <button class="ctrl" onclick="stepTarget('next')">Next Target ▶</button>
      <button class="ctrl primary" onclick="stepTarget('start')">Start Guided Sweep</button>
      <button class="ctrl done" onclick="finishSweep()">View Results ✓</button>
    </div>
  </div>
</div>

<script>
const photoInput = document.getElementById('photoInput');
const videoInput = document.getElementById('videoInput');
const uploadMsg = document.getElementById('uploadMsg');

function setPill(id, ok) {
  const el = document.getElementById(id);
  if (!el) return;
  el.classList.toggle('ok', !!ok);
}

function applyStatus(s) {
  if (!s) return;
  document.getElementById('targetLabel').textContent = s.targetLabel || 'Ready';
  const idx = s.totalCandidates > 0 ? `Candidate ${s.candidateIndex} of ${s.totalCandidates}` : (s.sessionPhase || 'Setup');
  document.getElementById('progressText').textContent = `${idx} · Captured: ${s.capturedCount || 0} · ${s.targetSubtitle || ''}`;
  setPill('pillFramed', s.framedOk);
  setPill('pillFocus', s.focusOk);
  setPill('pillShutter', s.shutterOk);
  setPill('pillExposure', s.exposureOk);
  if (s.qualityText) uploadMsg.textContent = s.qualityText;
}

async function refreshStatus() {
  try {
    const r = await fetch('/api/status', { cache: 'no-store' });
    if (r.ok) applyStatus(await r.json());
  } catch {}
}

async function sendHeartbeat() {
  try {
    const r = await fetch('/api/heartbeat', { method: 'POST' });
    document.getElementById('connBadge').textContent = r.ok ? 'Connected · HTTP' : 'Reconnecting...';
  } catch {
    document.getElementById('connBadge').textContent = 'Offline — check Wi-Fi';
  }
}

async function stepTarget(dir) {
  try {
    const r = await fetch(`/api/step?direction=${encodeURIComponent(dir)}`, { method: 'POST' });
    if (r.ok) {
      const data = await r.json();
      applyStatus(data.status);
    }
  } catch {}
}

async function finishSweep() {
  try {
    const r = await fetch('/api/finish', { method: 'POST' });
    if (r.ok) {
      const data = await r.json();
      applyStatus(data.status);
    }
  } catch {}
}

photoInput.addEventListener('change', async () => {
  const file = photoInput.files && photoInput.files[0];
  if (!file) return;
  uploadMsg.textContent = `Uploading ${file.name} (${Math.round(file.size / 1024)} KB)...`;
  try {
    const fd = new FormData();
    fd.append('file', file, file.name || 'capture.jpg');
    fd.append('lens', 'iPhone Safari Camera');
    const r = await fetch('/api/upload', { method: 'POST', body: fd });
    const fb = await r.json();
    uploadMsg.textContent = fb.message || 'Uploaded.';
    setPill('pillFramed', fb.framedOk);
    setPill('pillFocus', fb.focusOk);
    setPill('pillShutter', fb.shutterOk);
    setPill('pillExposure', fb.exposureOk);
    if (fb.overallScore !== null && fb.overallScore !== undefined) {
      document.getElementById('scoreRow').style.display = 'grid';
      document.getElementById('mOverall').textContent = Number(fb.overallScore).toFixed(1);
      document.getElementById('mFringing').textContent = Number(fb.fringingScore || 0).toFixed(1);
      document.getElementById('mAcutance').textContent = Number(fb.acutanceScore || 0).toFixed(1);
    }
    refreshStatus();
  } catch (err) {
    uploadMsg.textContent = 'Upload failed — verify PC and iPhone are on the same network.';
  } finally {
    photoInput.value = '';
  }
});

videoInput.addEventListener('change', async () => {
  const file = videoInput.files && videoInput.files[0];
  if (!file) return;
  uploadMsg.textContent = `Uploading video (${(file.size / (1024 * 1024)).toFixed(1)} MB)...`;
  try {
    const fd = new FormData();
    fd.append('file', file, file.name || 'sweep.mov');
    const r = await fetch('/api/upload-video', { method: 'POST', body: fd });
    const res = await r.json();
    uploadMsg.textContent = res.message || 'Video uploaded.';
  } catch {
    uploadMsg.textContent = 'Video upload failed.';
  } finally {
    videoInput.value = '';
  }
});

sendHeartbeat();
refreshStatus();
setInterval(sendHeartbeat, 3500);
setInterval(refreshStatus, 2000);
</script>
</body>
</html>
""";
}
