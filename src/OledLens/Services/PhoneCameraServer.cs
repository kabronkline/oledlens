using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using OledLens.Models;
using QRCoder;

namespace OledLens.Services;

public sealed record PhoneCaptureReceivedEventArgs(
    string FilePath,
    string? ConfigId,
    string? LensLabel,
    string CaptureMode,
    long? TriggerId);

public sealed record PhoneHeartbeatEventArgs(
    string DeviceName,
    string ActiveLens,
    string Mode,
    DateTime TimestampUtc);

public sealed record PhoneVideoRecordedEventArgs(
    string FilePath,
    string? ConfigId,
    string? LensLabel);

/// <summary>
/// Embedded loopback-only HTTP origin for the In-App Guided iPhone Camera HUD.
/// Exposed externally only via an ephemeral Cloudflare Quick Tunnel (trusted HTTPS) and
/// protected by a 256-bit per-session random pairing token + HttpOnly SameSite=Strict cookie.
/// </summary>
public sealed class PhoneCameraServer : IAsyncDisposable
{
    private const string TokenHeaderName = "X-OledLens-Token";
    private const string SessionCookieName = "oledlens_sid";

    private static readonly JsonSerializerOptions JsonReadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _captureDirectory;
    private readonly string _recordingDirectory;
    private readonly ConcurrentQueue<(long TriggerId, string ConfigId, string ConfigLabel)> _pendingTriggers = new();
    private WebApplication? _app;
    private long _triggerCounter;

    private volatile string _activeConfigId = "current";
    private volatile string _activeConfigLabel = "Current Windows Config";
    private volatile string _sweepState = "Idle";
    private volatile string _progressText = string.Empty;
    private volatile string _latestScoreText = string.Empty;
    private volatile int _activeStep = 1;

    public bool IsRunning { get; private set; }
    public int HttpPort { get; private set; }
    public string SessionToken { get; private set; } = string.Empty;

    public string LocalLoopbackUrl => IsRunning ? $"http://127.0.0.1:{HttpPort}" : string.Empty;

    public string BuildPairedUrl(string publicBaseUrl) =>
        $"{publicBaseUrl.TrimEnd('/')}/?t={Uri.EscapeDataString(SessionToken)}";

    public event EventHandler<PhoneCaptureReceivedEventArgs>? PhotoCaptured;
    public event EventHandler<PhoneHeartbeatEventArgs>? HeartbeatReceived;
    public event EventHandler<PhoneAlignmentTelemetry>? TelemetryReceived;
    public event EventHandler<string>? RemoteSweepRequested;
    public event EventHandler<PhoneVideoRecordedEventArgs>? VideoRecorded;

    public PhoneCameraServer(string? captureDirectory = null)
    {
        _captureDirectory = captureDirectory
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OledLens",
                "captures");
        _recordingDirectory = Path.Combine(_captureDirectory, "recordings");
    }

    public async Task StartAsync(int preferredHttpPort = 8088, CancellationToken cancellationToken = default)
    {
        if (IsRunning) return;

        Directory.CreateDirectory(_captureDirectory);
        Directory.CreateDirectory(_recordingDirectory);

        SessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        HttpPort = FindAvailablePort(preferredHttpPort);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = 120 * 1024 * 1024; // Up to 120MB for recordings/photos
            options.Listen(IPAddress.Loopback, HttpPort, listen => listen.Protocols = HttpProtocols.Http1AndHttp2);
        });

        WebApplication app = builder.Build();
        ConfigureEndpoints(app);

        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        _app = app;
        IsRunning = true;
    }

    public void UpdateActiveTarget(
        string configId,
        string configLabel,
        string sweepState,
        int activeStep = 2,
        string? progressText = null,
        string? latestScoreText = null)
    {
        _activeConfigId = configId;
        _activeConfigLabel = configLabel;
        _sweepState = sweepState;
        _activeStep = activeStep;
        if (progressText is not null) _progressText = progressText;
        if (latestScoreText is not null) _latestScoreText = latestScoreText;
    }

    public long QueueRemoteCaptureTrigger(string configId, string configLabel)
    {
        long id = Interlocked.Increment(ref _triggerCounter);
        _pendingTriggers.Enqueue((id, configId, configLabel));
        return id;
    }

    public void ClearPendingTriggers()
    {
        while (_pendingTriggers.TryDequeue(out _)) { }
    }

    public static BitmapImage GenerateQrCode(string url)
    {
        using var generator = new QRCodeGenerator();
        using QRCodeData data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var qrCode = new PngByteQRCode(data);
        byte[] pngBytes = qrCode.GetGraphic(10);

        using var ms = new MemoryStream(pngBytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private bool IsAuthorized(HttpContext ctx)
    {
        string expected = SessionToken;
        if (string.IsNullOrEmpty(expected))
            return false;

        string? provided = null;
        if (ctx.Request.Headers.TryGetValue(TokenHeaderName, out var hdr) && !string.IsNullOrWhiteSpace(hdr))
            provided = hdr.FirstOrDefault();
        else if (ctx.Request.Cookies.TryGetValue(SessionCookieName, out var cookie) && !string.IsNullOrWhiteSpace(cookie))
            provided = cookie;
        else if (ctx.Request.Query.TryGetValue("t", out var queryToken) && !string.IsNullOrWhiteSpace(queryToken))
            provided = queryToken.FirstOrDefault();

        if (string.IsNullOrWhiteSpace(provided))
            return false;

        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        byte[] providedBytes = Encoding.UTF8.GetBytes(provided.Trim());
        return expectedBytes.Length == providedBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    private void ConfigureEndpoints(WebApplication app)
    {
        app.MapGet("/api/health", () => Results.Json(new { ok = true, httpPort = HttpPort }));

        app.MapGet("/", (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx))
            {
                return Results.Content(
                    "Access denied — scan the active OledLens QR code from the desktop app.",
                    "text/plain",
                    statusCode: StatusCodes.Status403Forbidden);
            }

            bool isHttpsProxy = ctx.Request.IsHttps ||
                string.Equals(ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault(), "https", StringComparison.OrdinalIgnoreCase);

            ctx.Response.Cookies.Append(SessionCookieName, SessionToken, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Path = "/",
                Secure = isHttpsProxy,
                IsEssential = true
            });
            ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            ctx.Response.Headers.Pragma = "no-cache";

            return Results.Content(BuildCameraHudHtml(SessionToken), "text/html; charset=utf-8");
        });

        app.MapGet("/api/status", (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            return Results.Json(new
            {
                status = "ready",
                activeConfigId = _activeConfigId,
                activeConfigLabel = _activeConfigLabel,
                sweepState = _sweepState,
                activeStep = _activeStep,
                progressText = _progressText,
                latestScoreText = _latestScoreText,
                httpPort = HttpPort
            });
        });

        app.MapGet("/api/pending-command", (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            if (_pendingTriggers.TryDequeue(out var cmd))
            {
                return Results.Json(new
                {
                    hasCommand = true,
                    triggerId = cmd.TriggerId,
                    configId = cmd.ConfigId,
                    configLabel = cmd.ConfigLabel,
                    activeStep = _activeStep,
                    progressText = _progressText,
                    latestScoreText = _latestScoreText,
                    sweepState = _sweepState
                });
            }
            return Results.Json(new
            {
                hasCommand = false,
                activeConfigId = _activeConfigId,
                activeConfigLabel = _activeConfigLabel,
                sweepState = _sweepState,
                activeStep = _activeStep,
                progressText = _progressText,
                latestScoreText = _latestScoreText
            });
        });

        app.MapPost("/api/heartbeat", async (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body).ConfigureAwait(false);
                JsonElement root = doc.RootElement;
                string device = root.TryGetProperty("deviceName", out var d) ? d.GetString() ?? "iPhone" : "iPhone";
                string lens = root.TryGetProperty("activeLens", out var l) ? l.GetString() ?? "Wide 1x" : "Wide 1x";
                string mode = root.TryGetProperty("mode", out var m) ? m.GetString() ?? "HUD" : "HUD";
                HeartbeatReceived?.Invoke(this, new PhoneHeartbeatEventArgs(device, lens, mode, DateTime.UtcNow));
            }
            catch
            {
                HeartbeatReceived?.Invoke(this, new PhoneHeartbeatEventArgs("iPhone", "Rear Camera", "HUD", DateTime.UtcNow));
            }
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/telemetry", async (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            try
            {
                PhoneAlignmentTelemetry? telemetry = await JsonSerializer.DeserializeAsync<PhoneAlignmentTelemetry>(
                    ctx.Request.Body, JsonReadOptions).ConfigureAwait(false);

                if (telemetry is not null)
                {
                    TelemetryReceived?.Invoke(this, telemetry);
                    HeartbeatReceived?.Invoke(this, new PhoneHeartbeatEventArgs(
                        "iPhone",
                        telemetry.ActiveLens,
                        telemetry.IsRecording ? "Recording" : (telemetry.IsAligned ? "Aligned" : "Aiming"),
                        DateTime.UtcNow));
                }
                return Results.Ok(new { ok = true });
            }
            catch
            {
                return Results.BadRequest(new { error = "Invalid telemetry payload." });
            }
        });

        app.MapPost("/api/request-sweep", async (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            string lens = "Rear Camera";
            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("activeLens", out var l))
                {
                    lens = l.GetString() ?? lens;
                }
            }
            catch
            {
                // Optional body.
            }

            RemoteSweepRequested?.Invoke(this, lens);
            return Results.Ok(new { started = true });
        });

        app.MapPost("/api/upload", async (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            HttpRequest req = ctx.Request;
            Directory.CreateDirectory(_captureDirectory);
            string? configId = req.Headers["X-Config-Id"].FirstOrDefault();
            string? lensLabel = req.Headers["X-Lens-Label"].FirstOrDefault();
            string captureMode = req.Headers["X-Capture-Mode"].FirstOrDefault() ?? "iPhone Photo";
            string? triggerStr = req.Headers["X-Trigger-Id"].FirstOrDefault();
            long? triggerId = long.TryParse(triggerStr, out long tid) ? tid : null;

            var savedPaths = new List<string>();

            if (req.HasFormContentType)
            {
                IFormCollection form = await req.ReadFormAsync().ConfigureAwait(false);
                configId ??= form["configId"].FirstOrDefault();
                lensLabel ??= form["lensLabel"].FirstOrDefault();
                if (form["captureMode"].FirstOrDefault() is { Length: > 0 } fmMode)
                {
                    captureMode = fmMode;
                }
                if (!triggerId.HasValue && long.TryParse(form["triggerId"].FirstOrDefault(), out long ftid))
                {
                    triggerId = ftid;
                }

                foreach (IFormFile file in form.Files)
                {
                    if (file.Length <= 0) continue;
                    string ext = Path.GetExtension(file.FileName);
                    if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
                    string fileName = $"cap-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..5]}{ext}";
                    string destPath = Path.Combine(_captureDirectory, fileName);

                    await using (FileStream fs = File.Create(destPath))
                    {
                        await file.CopyToAsync(fs).ConfigureAwait(false);
                    }
                    savedPaths.Add(destPath);
                }
            }
            else
            {
                string ext = req.ContentType?.Contains("png", StringComparison.OrdinalIgnoreCase) == true ? ".png" : ".jpg";
                string fileName = $"cap-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..5]}{ext}";
                string destPath = Path.Combine(_captureDirectory, fileName);

                await using (FileStream fs = File.Create(destPath))
                {
                    await req.Body.CopyToAsync(fs).ConfigureAwait(false);
                }
                if (new FileInfo(destPath).Length > 0)
                {
                    savedPaths.Add(destPath);
                }
            }

            if (savedPaths.Count == 0)
            {
                return Results.BadRequest(new { error = "No image payload received." });
            }

            foreach (string path in savedPaths)
            {
                PhotoCaptured?.Invoke(this, new PhoneCaptureReceivedEventArgs(
                    path,
                    string.IsNullOrWhiteSpace(configId) ? _activeConfigId : configId,
                    lensLabel,
                    captureMode,
                    triggerId));
            }

            return Results.Ok(new { saved = savedPaths.Count, configId = configId ?? _activeConfigId });
        });

        app.MapPost("/api/upload-video", async (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            HttpRequest req = ctx.Request;
            Directory.CreateDirectory(_recordingDirectory);
            string? configId = req.Headers["X-Config-Id"].FirstOrDefault();
            string? lensLabel = req.Headers["X-Lens-Label"].FirstOrDefault();
            string savedPath = string.Empty;

            if (req.HasFormContentType)
            {
                IFormCollection form = await req.ReadFormAsync().ConfigureAwait(false);
                configId ??= form["configId"].FirstOrDefault();
                lensLabel ??= form["lensLabel"].FirstOrDefault();

                IFormFile? file = form.Files.FirstOrDefault();
                if (file is not null && file.Length > 0)
                {
                    string ext = Path.GetExtension(file.FileName);
                    if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";
                    string fileName = $"rec-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}{ext}";
                    savedPath = Path.Combine(_recordingDirectory, fileName);
                    await using FileStream fs = File.Create(savedPath);
                    await file.CopyToAsync(fs).ConfigureAwait(false);
                }
            }
            else
            {
                string ext = req.ContentType?.Contains("webm", StringComparison.OrdinalIgnoreCase) == true ? ".webm" : ".mp4";
                string fileName = $"rec-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}{ext}";
                savedPath = Path.Combine(_recordingDirectory, fileName);
                await using FileStream fs = File.Create(savedPath);
                await req.Body.CopyToAsync(fs).ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(savedPath) || !File.Exists(savedPath) || new FileInfo(savedPath).Length == 0)
            {
                return Results.BadRequest(new { error = "No video payload received." });
            }

            VideoRecorded?.Invoke(this, new PhoneVideoRecordedEventArgs(
                savedPath,
                string.IsNullOrWhiteSpace(configId) ? _activeConfigId : configId,
                lensLabel));

            return Results.Ok(new { saved = true, file = Path.GetFileName(savedPath) });
        });
    }

    private static int FindAvailablePort(int startPort)
    {
        if (startPort <= 0)
        {
            using var ephemeral = new TcpListener(IPAddress.Loopback, 0);
            ephemeral.Start();
            int assigned = ((IPEndPoint)ephemeral.LocalEndpoint).Port;
            ephemeral.Stop();
            return assigned;
        }

        for (int port = startPort; port < startPort + 40; port++)
        {
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return port;
            }
            catch
            {
                // Port in use, try next.
            }
        }
        return startPort;
    }

    private static string BuildCameraHudHtml(string sessionToken) => CameraHudHtmlTemplate.Replace("__OLEDLENS_TOKEN__", sessionToken, StringComparison.Ordinal);

    private const string CameraHudHtmlTemplate = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover" />
<title>OledLens Camera HUD</title>
<style>
  :root { --bg:#05070b; --panel:rgba(15,18,26,0.84); --bd:rgba(255,255,255,0.14); --green:#22c55e; --amber:#f59e0b; --red:#ef4444; --accent:#4cc2ff; }
  * { box-sizing:border-box; -webkit-tap-highlight-color:transparent; }
  html, body { margin:0; padding:0; width:100%; height:100dvh; overflow:hidden; background:var(--bg); color:#f1f5f9;
               font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif; user-select:none; }
  #stage { position:relative; width:100%; height:100dvh; background:#000; }
  #preview { position:absolute; inset:0; width:100%; height:100%; object-fit:cover; }
  #hudCanvas { position:absolute; inset:0; width:100%; height:100%; pointer-events:none; }
  #flash { position:absolute; inset:0; background:#fff; opacity:0; pointer-events:none; transition:opacity 140ms ease-out; }

  .top-hud { position:absolute; top:max(10px, env(safe-area-inset-top)); left:10px; right:10px; z-index:10;
             display:flex; flex-direction:column; gap:8px; pointer-events:none; }
  .pills { display:flex; gap:5px; justify-content:center; flex-wrap:wrap; }
  .pill { padding:4px 9px; border-radius:999px; font-size:11px; font-weight:700; backdrop-filter:blur(10px);
          background:var(--panel); border:1.5px solid var(--red); color:#fecaca; display:flex; align-items:center; gap:5px; }
  .pill.ok { border-color:var(--green); color:#bbf7d0; }
  .dot { width:7px; height:7px; border-radius:50%; background:var(--red); }
  .pill.ok .dot { background:var(--green); box-shadow:0 0 8px var(--green); }

  .guidance { align-self:center; padding:8px 14px; border-radius:12px; font-size:14px; font-weight:800; text-align:center;
              backdrop-filter:blur(12px); background:rgba(127,29,29,0.82); border:1.5px solid var(--red); color:#fff; max-width:92%; }
  .guidance.amber { background:rgba(120,53,15,0.85); border-color:var(--amber); }
  .guidance.green { background:rgba(20,83,45,0.88); border-color:var(--green); }

  .target-chip { align-self:center; padding:4px 10px; border-radius:8px; font-size:11.5px; font-weight:600;
                 background:var(--panel); border:1px solid var(--bd); color:#cbd5e1; max-width:92%; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }

  .bottom-dock { position:absolute; bottom:max(12px, env(safe-area-inset-bottom)); left:10px; right:10px; z-index:10;
                 background:var(--panel); border:1px solid var(--bd); border-radius:18px; padding:10px 12px; backdrop-filter:blur(14px); }
  .lens-row { display:flex; gap:6px; overflow-x:auto; padding-bottom:8px; justify-content:center; }
  .lens-btn { border:1px solid var(--bd); background:rgba(255,255,255,0.06); color:#cbd5e1; border-radius:999px;
              padding:5px 11px; font-size:12px; font-weight:700; white-space:nowrap; cursor:pointer; }
  .lens-btn.active { background:#173245; border-color:var(--accent); color:var(--accent); }

  .action-row { display:grid; grid-template-columns:1fr auto 1fr; align-items:center; gap:10px; }
  .btn-hud { border:1px solid var(--bd); background:rgba(255,255,255,0.09); color:#fff; border-radius:12px;
             padding:11px 10px; font-size:13px; font-weight:700; cursor:pointer; text-align:center; }
  .btn-hud.rec { border-color:var(--red); background:rgba(239,68,68,0.24); color:#fecaca; }
  .btn-hud.sweep-ready { border-color:var(--green); background:rgba(34,197,94,0.28); color:#dcfce7; }

  .shutter { width:64px; height:64px; border-radius:50%; border:4px solid #fff; background:rgba(255,255,255,0.22);
             display:flex; align-items:center; justify-content:center; cursor:pointer; }
  .shutter-inner { width:48px; height:48px; border-radius:50%; background:#fff; transition:transform 90ms; }
  .shutter.aligned { border-color:var(--green); }
  .shutter.aligned .shutter-inner { background:var(--green); }
  .shutter:active .shutter-inner { transform:scale(0.88); }

  #startOverlay { position:absolute; inset:0; z-index:30; background:rgba(8,10,16,0.94); display:flex; flex-direction:column;
                  align-items:center; justify-content:center; padding:26px; text-align:center; }
  .start-btn { margin-top:16px; background:var(--accent); color:#06131d; border:0; border-radius:14px; padding:15px 28px;
               font-size:17px; font-weight:800; cursor:pointer; }
</style>
</head>
<body>
<div id="stage">
  <video id="preview" autoplay playsinline muted></video>
  <canvas id="hudCanvas"></canvas>
  <div id="flash"></div>

  <div class="top-hud">
    <div class="pills">
      <div id="pFrame" class="pill"><span class="dot"></span>Frame</div>
      <div id="pDist" class="pill"><span class="dot"></span>Distance</div>
      <div id="pLevel" class="pill"><span class="dot"></span>Level</div>
      <div id="pFocus" class="pill"><span class="dot"></span>Focus</div>
      <div id="pSteady" class="pill"><span class="dot"></span>Steady</div>
    </div>
    <div id="guidance" class="guidance">Point at the 4 colored corner markers on your monitor</div>
    <div id="targetChip" class="target-chip">Target: Connecting to OledLens...</div>
  </div>

  <div class="bottom-dock">
    <div id="lensRow" class="lens-row"></div>
    <div class="action-row">
      <button id="recBtn" class="btn-hud" onclick="toggleRecording()">● Record</button>
      <button id="shutterBtn" class="shutter" onclick="snapPhoto(null)" aria-label="Capture Photo"><div class="shutter-inner"></div></button>
      <button id="sweepBtn" class="btn-hud" onclick="requestAutoSweep()">⚡ Auto-Sweep</button>
    </div>
  </div>

  <div id="startOverlay">
    <h1 style="margin:0 0 8px;font-size:22px;">OledLens Guided Camera</h1>
    <p style="margin:0;color:#9da8be;font-size:14px;max-width:340px;line-height:1.45;">
      Stay right inside this app—point your rear camera at the 4 colored corner markers on your monitor for live green/red alignment feedback.
    </p>
    <button class="start-btn" onclick="initCamera()">Start Camera HUD</button>
    <div id="startErr" style="color:#f87171;font-size:13px;margin-top:12px;"></div>
  </div>
</div>

<script>
const video = document.getElementById('preview');
const hud = document.getElementById('hudCanvas');
const hudCtx = hud.getContext('2d');
const off = document.createElement('canvas');
off.width = 240; off.height = 180;
const offCtx = off.getContext('2d', { willReadFrequently: true });
const PIX = off.width * off.height;
const clsBuf = new Uint8Array(PIX);
const lumBuf = new Uint8Array(PIX);
const satBuf = new Uint8Array(PIX);
const visBuf = new Uint8Array(PIX);
const bfsQueue = new Int32Array(PIX);

const OLEDLENS_TOKEN = "__OLEDLENS_TOKEN__";
let stream = null;
let activeDeviceId = null;
let activeLensLabel = 'Rear Camera';
let currentConfigId = 'current';
let prevCorners = null;
let lastTelemetry = { isAligned:false, frameOk:false, distanceOk:false, levelOk:false, focusOk:false, steadyOk:false, cornersFound:0, fillPercent:0, tiltDegrees:0, sharpness:0, guidanceText:'Initializing camera...' };
let mediaRecorder = null;
let recordedChunks = [];
let isRecording = false;
let recStartMs = 0;
let recKeyframeTimer = null;

async function initCamera(deviceId) {
  const errEl = document.getElementById('startErr');
  try {
    if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
      errEl.textContent = 'Camera requires HTTPS. Open the HTTPS QR code from OledLens.';
      return;
    }
    if (stream) stream.getTracks().forEach(t => t.stop());

    const constraints = deviceId
      ? { video: { deviceId: { exact: deviceId }, width: { ideal: 3840 }, height: { ideal: 2160 } }, audio: false }
      : { video: { facingMode: { ideal: 'environment' }, width: { ideal: 3840 }, height: { ideal: 2160 } }, audio: false };

    stream = await navigator.mediaDevices.getUserMedia(constraints);
    video.srcObject = stream;
    await video.play();
    document.getElementById('startOverlay').style.display = 'none';

    const devices = await navigator.mediaDevices.enumerateDevices();
    const rearCams = devices.filter(d => d.kind === 'videoinput' && !/front|true.?depth/i.test(d.label || ''));
    const cams = rearCams.length ? rearCams : devices.filter(d => d.kind === 'videoinput');

    const track = stream.getVideoTracks()[0];
    activeDeviceId = track?.getSettings()?.deviceId || deviceId;
    activeLensLabel = formatLensName(track?.label || 'Rear Camera', 0);

    const lensRow = document.getElementById('lensRow');
    lensRow.innerHTML = '';
    cams.forEach((c, idx) => {
      const b = document.createElement('button');
      const label = formatLensName(c.label, idx);
      b.className = 'lens-btn' + (c.deviceId === activeDeviceId ? ' active' : '');
      b.textContent = label;
      b.onclick = () => initCamera(c.deviceId);
      lensRow.appendChild(b);
      if (c.deviceId === activeDeviceId) activeLensLabel = label;
    });
  } catch (e) {
    errEl.textContent = 'Camera error: ' + e.message;
  }
}

function formatLensName(raw, idx) {
  const s = (raw || '').toLowerCase();
  if (s.includes('ultra')) return '0.5× Macro / Ultra';
  if (s.includes('tele')) return 'Telephoto';
  if (s.includes('back') || s.includes('wide') || s.includes('main')) return '1× Wide';
  return raw ? raw.slice(0, 18) : ('Lens ' + (idx + 1));
}

function setPill(id, ok) {
  document.getElementById(id).classList.toggle('ok', !!ok);
}

function analyzeFrame() {
  if (!video.videoWidth || !video.videoHeight) return;

  if (hud.width !== hud.clientWidth || hud.height !== hud.clientHeight) {
    hud.width = hud.clientWidth;
    hud.height = hud.clientHeight;
  }

  const w = off.width, h = off.height;
  offCtx.drawImage(video, 0, 0, w, h);
  const img = offCtx.getImageData(0, 0, w, h).data;

  // Pass 1: HSV pixel classification (1=Green TL, 2=Cyan TR, 3=Magenta BL, 4=Yellow BR) + luminance
  for (let idx = 0; idx < PIX; idx++) {
    const i = idx * 4;
    const r = img[i], g = img[i + 1], b = img[i + 2];
    lumBuf[idx] = (r * 77 + g * 150 + b * 29) >> 8;

    const max = r > g ? (r > b ? r : b) : (g > b ? g : b);
    const min = r < g ? (r < b ? r : b) : (g < b ? g : b);
    const d = max - min;
    if (max < 89 || d < 64 || (d * 100) < (max * 45)) {
      clsBuf[idx] = 0;
      satBuf[idx] = 0;
      continue;
    }

    satBuf[idx] = Math.round((d / max) * 255);
    let hue = max === r ? 60 * (((g - b) / d) % 6) : max === g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
    if (hue < 0) hue += 360;

    if (hue >= 90 && hue <= 155) clsBuf[idx] = 1;
    else if (hue >= 165 && hue <= 220) clsBuf[idx] = 2;
    else if (hue >= 275 && hue <= 340) clsBuf[idx] = 3;
    else if (hue >= 35 && hue <= 75) clsBuf[idx] = 4;
    else clsBuf[idx] = 0;
  }

  // Pass 2: 4-connected BFS Blob Extraction to isolate compact corner markers from screen/desktop clutter
  visBuf.fill(0);
  const cands = [[], [], [], []];
  const maxBlobArea = PIX * 0.08;
  const ringDirs = [
    [-1, -1], [0, -1], [1, -1],
    [1, -0.35], [1, 0.35], [1, 1],
    [0, 1], [-1, 1], [-1, 0.35],
    [-1, -0.35], [-0.45, -1], [0.45, 1]
  ];

  for (let start = 0; start < PIX; start++) {
    const c = clsBuf[start];
    if (c === 0 || visBuf[start]) continue;

    let head = 0, tail = 0;
    bfsQueue[tail++] = start;
    visBuf[start] = 1;

    let area = 0, sx = 0, sy = 0, satSum = 0;
    let minX = w, maxX = -1, minY = h, maxY = -1;

    while (head < tail) {
      const p = bfsQueue[head++];
      const py = (p / w) | 0;
      const px = p - py * w;
      area++;
      sx += px;
      sy += py;
      satSum += satBuf[p];
      if (px < minX) minX = px;
      if (px > maxX) maxX = px;
      if (py < minY) minY = py;
      if (py > maxY) maxY = py;

      if (px > 0) { const np = p - 1; if (!visBuf[np] && clsBuf[np] === c) { visBuf[np] = 1; bfsQueue[tail++] = np; } }
      if (px + 1 < w) { const np = p + 1; if (!visBuf[np] && clsBuf[np] === c) { visBuf[np] = 1; bfsQueue[tail++] = np; } }
      if (py > 0) { const np = p - w; if (!visBuf[np] && clsBuf[np] === c) { visBuf[np] = 1; bfsQueue[tail++] = np; } }
      if (py + 1 < h) { const np = p + w; if (!visBuf[np] && clsBuf[np] === c) { visBuf[np] = 1; bfsQueue[tail++] = np; } }
    }

    if (area < 3 || area > maxBlobArea) continue;

    const bw = maxX - minX + 1;
    const bh = maxY - minY + 1;
    const aspect = bw >= bh ? bw / bh : bh / bw;
    const fill = area / (bw * bh);
    if (aspect > 2.8 || fill < 0.35) continue;

    const pad = Math.max(2, Math.round(Math.max(bw, bh) * 0.45));
    const rx0 = minX - pad, rx1 = maxX + pad;
    const ry0 = minY - pad, ry1 = maxY + pad;
    const rcx = 0.5 * (minX + maxX), rcy = 0.5 * (minY + maxY);
    const rrx = 0.5 * (rx1 - rx0), rry = 0.5 * (ry1 - ry0);
    let ringIn = 0, ringDark = 0;
    for (let k = 0; k < ringDirs.length; k++) {
      const spx = Math.round(rcx + ringDirs[k][0] * rrx);
      const spy = Math.round(rcy + ringDirs[k][1] * rry);
      if (spx >= 0 && spx < w && spy >= 0 && spy < h) {
        const idx = spy * w + spx;
        ringIn++;
        if (lumBuf[idx] < 95 && clsBuf[idx] !== c) ringDark++;
      }
    }
    const darkRing = ringIn > 0 ? ringDark / ringIn : 0.4;
    const meanSat = satSum / (area * 255);
    const q = (1 / aspect) * fill * (0.35 + 0.65 * darkRing) * (0.45 + 0.55 * meanSat) * Math.min(1.6, Math.sqrt(area) / 3.5);

    cands[c - 1].push({ cx: sx / area, cy: sy / area, area, bw, bh, q });
  }

  for (let c = 0; c < 4; c++) {
    cands[c].sort((a, b) => b.q - a.q);
    if (cands[c].length > 8) cands[c].length = 8;
  }

  const found = cands.filter(arr => arr.length > 0).length;
  let frameOk = false, distOk = false, levelOk = false, focusOk = false, steadyOk = false;
  let fillPct = 0, tiltDeg = 0, sharp = 0;
  let guidance = 'Point at the 4 colored corner markers on your monitor';
  let pts = null;
  let bestQuad = null;

  // Pass 3: Parallelogram / Rectangle Quad Solver
  if (found === 4) {
    let bestScore = -1;
    const tls = cands[0], trs = cands[1], bls = cands[2], brs = cands[3];

    for (let i0 = 0; i0 < tls.length; i0++) {
      const tl = tls[i0];
      for (let i2 = 0; i2 < bls.length; i2++) {
        const bl = bls[i2];
        if (bl.cy <= tl.cy + 14) continue;
        if (Math.abs(bl.cx - tl.cx) >= (bl.cy - tl.cy) * 0.78) continue;

        for (let i3 = 0; i3 < brs.length; i3++) {
          const br = brs[i3];
          if (br.cx <= bl.cx + 20 || br.cy <= tl.cy + 14) continue;

          const predTrX = tl.cx + (br.cx - bl.cx);
          const predTrY = tl.cy + (br.cy - bl.cy);

          for (let i1 = 0; i1 < trs.length; i1++) {
            const tr = trs[i1];
            if (tr.cx <= tl.cx + 20 || br.cy <= tr.cy + 14) continue;

            const topW = Math.hypot(tr.cx - tl.cx, tr.cy - tl.cy);
            const botW = Math.hypot(br.cx - bl.cx, br.cy - bl.cy);
            const leftH = Math.hypot(bl.cx - tl.cx, bl.cy - tl.cy);
            const rightH = Math.hypot(br.cx - tr.cx, br.cy - tr.cy);
            const avgW = 0.5 * (topW + botW);
            const avgH = 0.5 * (leftH + rightH);
            const diag = Math.hypot(avgW, avgH);
            if (diag < 30) continue;

            const paraErr = Math.hypot(tr.cx - predTrX, tr.cy - predTrY) / diag;
            if (paraErr > 0.28) continue;

            const skewW = Math.abs(topW - botW) / Math.max(1, avgW);
            const skewH = Math.abs(leftH - rightH) / Math.max(1, avgH);
            if (skewW > 0.42 || skewH > 0.42) continue;

            const cosTL = Math.abs(((tr.cx - tl.cx) * (bl.cx - tl.cx) + (tr.cy - tl.cy) * (bl.cy - tl.cy)) / Math.max(1, topW * leftH));
            const cosTR = Math.abs(((tl.cx - tr.cx) * (br.cx - tr.cx) + (tl.cy - tr.cy) * (br.cy - tr.cy)) / Math.max(1, topW * rightH));
            const cosBL = Math.abs(((tl.cx - bl.cx) * (br.cx - bl.cx) + (tl.cy - bl.cy) * (br.cy - bl.cy)) / Math.max(1, leftH * botW));
            const cosBR = Math.abs(((bl.cx - br.cx) * (tr.cx - br.cx) + (bl.cy - br.cy) * (tr.cy - br.cy)) / Math.max(1, botW * rightH));
            const maxCos = Math.max(cosTL, cosTR, cosBL, cosBR);
            if (maxCos > 0.53) continue;

            const quadAspect = avgW / Math.max(1, avgH);
            if (quadAspect < 0.55 || quadAspect > 3.2) continue;

            const minArea = Math.min(tl.area, tr.area, bl.area, br.area);
            const maxArea = Math.max(tl.area, tr.area, bl.area, br.area);
            const areaRatio = maxArea / Math.max(1, minArea);
            if (areaRatio > 9.0) continue;

            const geoScore = Math.max(0.05, 1 - paraErr * 2.5) * Math.max(0.1, 1 - maxCos * 0.9) * Math.max(0.1, 1 - 0.5 * (skewW + skewH));
            const sizeScore = 1 / (1 + 0.25 * (areaRatio - 1));
            const blobScore = 0.25 * (tl.q + tr.q + bl.q + br.q);

            let topSum = 0, botSum = 0, sc = 0;
            const us = [0.28, 0.42, 0.58, 0.72];
            for (let ui = 0; ui < 4; ui++) {
              const u = us[ui];
              for (let vi = 0; vi < 2; vi++) {
                const vTop = vi === 0 ? 0.30 : 0.42;
                const txTop = Math.round((1 - u) * (1 - vTop) * tl.cx + u * (1 - vTop) * tr.cx + (1 - u) * vTop * bl.cx + u * vTop * br.cx);
                const tyTop = Math.round((1 - u) * (1 - vTop) * tl.cy + u * (1 - vTop) * tr.cy + (1 - u) * vTop * bl.cy + u * vTop * br.cy);
                if (txTop >= 0 && txTop < w && tyTop >= 0 && tyTop < h) topSum += lumBuf[tyTop * w + txTop];

                const vBot = vi === 0 ? 0.65 : 0.78;
                const txBot = Math.round((1 - u) * (1 - vBot) * tl.cx + u * (1 - vBot) * tr.cx + (1 - u) * vBot * bl.cx + u * vBot * br.cx);
                const tyBot = Math.round((1 - u) * (1 - vBot) * tl.cy + u * (1 - vBot) * tr.cy + (1 - u) * vBot * bl.cy + u * vBot * br.cy);
                if (txBot >= 0 && txBot < w && tyBot >= 0 && tyBot < h) botSum += lumBuf[tyBot * w + txBot];
                sc++;
              }
            }
            const interiorBonus = (sc > 0 && (botSum / sc) > (topSum / sc) + 35) ? 1.45 : 1.0;

            let temporalBonus = 1.0;
            if (prevCorners) {
              const m = (Math.hypot(tl.cx - prevCorners[0].x, tl.cy - prevCorners[0].y) +
                         Math.hypot(tr.cx - prevCorners[1].x, tr.cy - prevCorners[1].y) +
                         Math.hypot(br.cx - prevCorners[2].x, br.cy - prevCorners[2].y) +
                         Math.hypot(bl.cx - prevCorners[3].x, bl.cy - prevCorners[3].y)) * 0.25;
              if ((m / diag) < 0.14) temporalBonus = 1.25;
            }

            const totalScore = geoScore * sizeScore * (0.25 + blobScore) * interiorBonus * temporalBonus;
            if (totalScore > bestScore) {
              bestScore = totalScore;
              bestQuad = { tl, tr, br, bl };
            }
          }
        }
      }
    }
  }

  if (bestQuad) {
    const tl = { x: bestQuad.tl.cx, y: bestQuad.tl.cy };
    const tr = { x: bestQuad.tr.cx, y: bestQuad.tr.cy };
    const br = { x: bestQuad.br.cx, y: bestQuad.br.cy };
    const bl = { x: bestQuad.bl.cx, y: bestQuad.bl.cy };

    frameOk = true;
    pts = [tl, tr, br, bl];

    const topW = tr.x - tl.x, botW = br.x - bl.x;
    const leftH = bl.y - tl.y, rightH = br.y - tr.y;
    const avgW = 0.5 * (topW + botW), avgH = 0.5 * (leftH + rightH);
    fillPct = Math.round(((avgW * avgH) / (w * h)) * 100);
    distOk = fillPct >= 26 && fillPct <= 92;

    tiltDeg = Math.round(Math.abs(Math.atan2(tr.y - tl.y, tr.x - tl.x) * 180 / Math.PI) * 10) / 10;
    const skewW = Math.abs(topW - botW) / Math.max(1, avgW);
    const skewH = Math.abs(leftH - rightH) / Math.max(1, avgH);
    levelOk = tiltDeg <= 9.0 && skewW <= 0.25 && skewH <= 0.25;

    const x0 = Math.max(2, Math.round(Math.max(tl.x, bl.x) + avgW * 0.12));
    const x1 = Math.min(w - 3, Math.round(Math.min(tr.x, br.x) - avgW * 0.12));
    const y0 = Math.max(2, Math.round(Math.max(tl.y, tr.y) + avgH * 0.12));
    const y1 = Math.min(h - 3, Math.round(Math.min(bl.y, br.y) - avgH * 0.12));
    let gradSum = 0, gCnt = 0;
    for (let yy = y0; yy < y1; yy++) {
      const row = yy * w;
      for (let xx = x0; xx < x1; xx++) {
        const p = row + xx;
        const l0 = lumBuf[p];
        gradSum += Math.abs(l0 - lumBuf[p + 1]) + Math.abs(l0 - lumBuf[p + w]);
        gCnt++;
      }
    }
    sharp = gCnt > 0 ? Math.round((gradSum / gCnt) * 10) / 10 : 0;
    focusOk = sharp >= 5.5;

    if (prevCorners) {
      let motion = 0;
      for (let k = 0; k < 4; k++) {
        motion += Math.hypot(pts[k].x - prevCorners[k].x, pts[k].y - prevCorners[k].y);
      }
      steadyOk = (motion / 4) <= 4.0;
    } else {
      steadyOk = true;
    }
    prevCorners = pts;

    if (!distOk) guidance = fillPct < 26 ? 'Move Closer to the Target' : 'Move Slightly Back';
    else if (!levelOk) guidance = 'Hold Phone Straight & Level (' + tiltDeg + '°)';
    else if (!focusOk) guidance = 'Tap Screen / Wait for Autofocus';
    else if (!steadyOk) guidance = 'Hold Steady...';
    else guidance = '✓ LINED UP — READY TO CAPTURE';
  } else {
    prevCorners = null;
    if (found === 4) {
      guidance = 'Frame Green TL, Cyan TR, Magenta BL, Yellow BR in a rectangle';
    } else if (found === 3) {
      const names = ['Green (top-left)', 'Cyan (top-right)', 'Magenta (bottom-left)', 'Yellow (bottom-right)'];
      const missIdx = cands.findIndex(arr => arr.length === 0);
      guidance = 'Cannot see ' + names[missIdx] + ' corner — adjust framing';
    } else if (found === 0) {
      guidance = 'Point camera at the 4 colored corner markers';
    } else {
      guidance = 'Found ' + found + '/4 corners — step back slightly to frame all 4';
    }
  }

  const allAligned = frameOk && distOk && levelOk && focusOk && steadyOk;
  lastTelemetry = {
    isConnected: true,
    isAligned: allAligned,
    frameOk, distanceOk: distOk, levelOk, focusOk, steadyOk,
    cornersFound: found, fillPercent: fillPct, tiltDegrees: tiltDeg, sharpness: sharp,
    guidanceText: guidance, activeLens: activeLensLabel, isRecording
  };

  setPill('pFrame', frameOk);
  setPill('pDist', distOk);
  setPill('pLevel', levelOk);
  setPill('pFocus', focusOk);
  setPill('pSteady', steadyOk);

  const gEl = document.getElementById('guidance');
  gEl.textContent = guidance;
  gEl.className = 'guidance ' + (allAligned ? 'green' : (frameOk ? 'amber' : ''));

  document.getElementById('shutterBtn').classList.toggle('aligned', allAligned);
  document.getElementById('sweepBtn').classList.toggle('sweep-ready', allAligned);

  const detectedHints = cands.map((arr, idx) => arr.length > 0 ? { x: arr[0].cx, y: arr[0].cy, colorIdx: idx } : null);
  drawHudOverlay(pts, detectedHints, allAligned, frameOk);
}

function drawHudOverlay(pts, detectedHints, allAligned, frameOk) {
  const cw = hud.width, ch = hud.height;
  hudCtx.clearRect(0, 0, cw, ch);

  const strokeColor = allAligned ? '#22c55e' : (frameOk ? '#f59e0b' : '#ef4444');
  hudCtx.lineWidth = allAligned ? 4 : 3;
  hudCtx.strokeStyle = strokeColor;

  const vw = video.videoWidth || 1, vh = video.videoHeight || 1;
  const scale = Math.max(cw / vw, ch / vh);
  const dispW = vw * scale, dispH = vh * scale;
  const ox = (cw - dispW) / 2, oy = (ch - dispH) / 2;
  const mapPt = (p) => ({ x: ox + (p.x / off.width) * dispW, y: oy + (p.y / off.height) * dispH });

  if (pts) {
    const mapped = pts.map(mapPt);

    hudCtx.beginPath();
    hudCtx.moveTo(mapped[0].x, mapped[0].y);
    hudCtx.lineTo(mapped[1].x, mapped[1].y);
    hudCtx.lineTo(mapped[2].x, mapped[2].y);
    hudCtx.lineTo(mapped[3].x, mapped[3].y);
    hudCtx.closePath();
    hudCtx.stroke();

    hudCtx.fillStyle = allAligned ? 'rgba(34,197,94,0.12)' : 'rgba(245,158,11,0.08)';
    hudCtx.fill();

    const lockColors = ['#22c55e', '#06b6d4', '#eab308', '#ec4899'];
    for (let k = 0; k < 4; k++) {
      hudCtx.beginPath();
      hudCtx.arc(mapped[k].x, mapped[k].y, 7, 0, Math.PI * 2);
      hudCtx.fillStyle = lockColors[k];
      hudCtx.fill();
      hudCtx.beginPath();
      hudCtx.arc(mapped[k].x, mapped[k].y, 2.5, 0, Math.PI * 2);
      hudCtx.fillStyle = '#ffffff';
      hudCtx.fill();
    }
  } else {
    const gw = cw * 0.78, gh = ch * 0.44;
    const gx = (cw - gw) / 2, gy = (ch - gh) / 2;
    hudCtx.setLineDash([10, 8]);
    hudCtx.strokeRect(gx, gy, gw, gh);
    hudCtx.setLineDash([]);

    if (detectedHints) {
      const hintColors = ['rgba(34,197,94,0.65)', 'rgba(6,182,212,0.65)', 'rgba(236,72,153,0.65)', 'rgba(234,179,8,0.65)'];
      hudCtx.lineWidth = 2;
      for (let k = 0; k < 4; k++) {
        const h = detectedHints[k];
        if (!h) continue;
        const mp = mapPt(h);
        hudCtx.beginPath();
        hudCtx.arc(mp.x, mp.y, 10, 0, Math.PI * 2);
        hudCtx.strokeStyle = hintColors[k];
        hudCtx.stroke();
      }
    }
  }
}

async function sendTelemetry() {
  if (!stream) return;
  try {
    const previewB64 = off.toDataURL('image/jpeg', 0.55).split(',')[1];
    await fetch('/api/telemetry', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-OledLens-Token': OLEDLENS_TOKEN },
      body: JSON.stringify({ ...lastTelemetry, previewJpegBase64: previewB64 })
    });
  } catch {}
}

async function pollCommands() {
  try {
    const r = await fetch('/api/pending-command', {
      headers: { 'X-OledLens-Token': OLEDLENS_TOKEN }
    });
    const data = await r.json();
    if (data.activeConfigId) currentConfigId = data.activeConfigId;
    const prog = data.progressText ? (' (' + data.progressText + ')') : '';
    if (data.activeConfigLabel) {
      document.getElementById('targetChip').textContent = 'Target' + prog + ': ' + data.activeConfigLabel;
    }
    if (data.hasCommand && stream) {
      await snapPhoto(data.triggerId);
    }
  } catch {}
}

async function snapPhoto(triggerId, modeOverride) {
  if (!video.videoWidth) return;
  const flash = document.getElementById('flash');
  flash.style.opacity = '0.65';
  setTimeout(() => flash.style.opacity = '0', 110);

  const c = document.createElement('canvas');
  c.width = video.videoWidth; c.height = video.videoHeight;
  c.getContext('2d').drawImage(video, 0, 0);
  const blob = await new Promise(res => c.toBlob(res, 'image/jpeg', 0.96));
  const fd = new FormData();
  fd.append('file', blob, 'hud-capture.jpg');
  fd.append('configId', currentConfigId);
  fd.append('lensLabel', activeLensLabel);
  fd.append('captureMode', modeOverride || 'iPhone HUD');
  if (triggerId != null) fd.append('triggerId', String(triggerId));

  await fetch('/api/upload', {
    method: 'POST',
    headers: { 'X-OledLens-Token': OLEDLENS_TOKEN },
    body: fd
  });
}

function toggleRecording() {
  if (!stream) return;
  const btn = document.getElementById('recBtn');
  if (!isRecording) {
    recordedChunks = [];
    const mime = MediaRecorder.isTypeSupported('video/mp4') ? 'video/mp4'
               : (MediaRecorder.isTypeSupported('video/webm') ? 'video/webm' : '');
    mediaRecorder = mime ? new MediaRecorder(stream, { mimeType: mime }) : new MediaRecorder(stream);
    mediaRecorder.ondataavailable = e => { if (e.data && e.data.size > 0) recordedChunks.push(e.data); };
    mediaRecorder.onstop = async () => {
      const type = mediaRecorder.mimeType || 'video/mp4';
      const ext = type.includes('webm') ? '.webm' : '.mp4';
      const blob = new Blob(recordedChunks, { type });
      const fd = new FormData();
      fd.append('file', blob, 'oled-scan' + ext);
      fd.append('configId', currentConfigId);
      fd.append('lensLabel', activeLensLabel);
      await fetch('/api/upload-video', {
        method: 'POST',
        headers: { 'X-OledLens-Token': OLEDLENS_TOKEN },
        body: fd
      });
    };
    mediaRecorder.start(500);
    isRecording = true;
    recStartMs = Date.now();
    btn.classList.add('rec');
    recKeyframeTimer = setInterval(() => {
      const sec = Math.floor((Date.now() - recStartMs) / 1000);
      btn.textContent = '■ Stop ' + String(Math.floor(sec/60)).padStart(2,'0') + ':' + String(sec%60).padStart(2,'0');
      snapPhoto(null, 'iPhone Video Keyframe');
    }, 850);
  } else {
    isRecording = false;
    clearInterval(recKeyframeTimer);
    btn.classList.remove('rec');
    btn.textContent = '● Record';
    if (mediaRecorder && mediaRecorder.state !== 'inactive') mediaRecorder.stop();
  }
}

async function requestAutoSweep() {
  await fetch('/api/request-sweep', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-OledLens-Token': OLEDLENS_TOKEN },
    body: JSON.stringify({ activeLens: activeLensLabel })
  });
}

setInterval(analyzeFrame, 130);
setInterval(sendTelemetry, 420);
setInterval(pollCommands, 350);
pollCommands();
</script>
</body>
</html>
""";

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            try
            {
                await _app.StopAsync().ConfigureAwait(false);
                await _app.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown errors.
            }
            _app = null;
        }
        IsRunning = false;
    }
}
