using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OledLens.Models;
using OledLens.Services;
using Xunit;

namespace OledLens.Tests;

public class PhoneCameraServerTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly PhoneCameraServer _server;

    public PhoneCameraServerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"oledlens-server-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _server = new PhoneCameraServer(_tempDir);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task HealthEndpoint_AllowsProbeAndUnauthenticatedRoutesReturnForbidden()
    {
        await _server.StartAsync(0);
        Assert.True(_server.IsRunning);
        Assert.Equal(64, _server.SessionToken.Length);

        using var client = new HttpClient { BaseAddress = new Uri(_server.LocalLoopbackUrl) };

        using var health = await client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        using var unauthRoot = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Forbidden, unauthRoot.StatusCode);

        using var unauthPending = await client.GetAsync("/api/pending-command");
        Assert.Equal(HttpStatusCode.Forbidden, unauthPending.StatusCode);

        using var wrongToken = await client.GetAsync("/?t=deadbeef");
        Assert.Equal(HttpStatusCode.Forbidden, wrongToken.StatusCode);
    }

    [Fact]
    public async Task PairedRootUrl_ServesLiveAlignmentGridHudAndSetsCookie()
    {
        await _server.StartAsync(0);

        using var handler = new HttpClientHandler { UseCookies = true };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(_server.LocalLoopbackUrl) };

        using var resp = await client.GetAsync($"/?t={_server.SessionToken}");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        string html = await resp.Content.ReadAsStringAsync();
        Assert.Contains("hudCanvas", html);
        Assert.Contains("pFrame", html);
        Assert.Contains("pDist", html);
        Assert.Contains("pLevel", html);
        Assert.Contains("pFocus", html);
        Assert.Contains("pSteady", html);
        Assert.Contains("navigator.mediaDevices.getUserMedia", html);
        Assert.Contains(_server.SessionToken, html);

        // Session cookie automatically authorizes subsequent API call
        using var statusResp = await client.GetAsync("/api/status");
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
    }

    [Fact]
    public async Task TelemetryCommandUploadAndSweepEndpoints_WorkWithSessionTokenHeader()
    {
        await _server.StartAsync(0);

        PhoneAlignmentTelemetry? lastTelemetry = null;
        PhoneCaptureReceivedEventArgs? lastCapture = null;
        PhoneVideoRecordedEventArgs? lastVideo = null;
        string? sweepLens = null;

        _server.TelemetryReceived += (_, t) => lastTelemetry = t;
        _server.PhotoCaptured += (_, c) => lastCapture = c;
        _server.VideoRecorded += (_, v) => lastVideo = v;
        _server.RemoteSweepRequested += (_, lens) => sweepLens = lens;

        _server.UpdateActiveTarget("cand-1", "ClearType RGB", "Running", activeStep: 3, progressText: "1 of 6");
        long trig = _server.QueueRemoteCaptureTrigger("cand-1", "ClearType RGB");

        using var client = new HttpClient { BaseAddress = new Uri(_server.LocalLoopbackUrl) };
        client.DefaultRequestHeaders.Add("X-OledLens-Token", _server.SessionToken);

        // 1. Pending command
        string cmdJson = await client.GetStringAsync("/api/pending-command");
        using var cmdDoc = JsonDocument.Parse(cmdJson);
        Assert.True(cmdDoc.RootElement.GetProperty("hasCommand").GetBoolean());
        Assert.Equal(trig, cmdDoc.RootElement.GetProperty("triggerId").GetInt64());
        Assert.Equal("ClearType RGB", cmdDoc.RootElement.GetProperty("configLabel").GetString());

        // 2. Telemetry
        string telBody = JsonSerializer.Serialize(new PhoneAlignmentTelemetry
        {
            IsConnected = true,
            IsAligned = true,
            FrameOk = true,
            DistanceOk = true,
            LevelOk = true,
            FocusOk = true,
            SteadyOk = true,
            CornersFound = 4,
            FillPercent = 65.0,
            ActiveLens = "0.5x Macro",
            GuidanceText = "Aligned!"
        });
        using var telResp = await client.PostAsync("/api/telemetry", new StringContent(telBody, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, telResp.StatusCode);
        Assert.NotNull(lastTelemetry);
        Assert.True(lastTelemetry!.IsAligned);
        Assert.Equal("0.5x Macro", lastTelemetry.ActiveLens);

        // 3. Photo upload
        using var photoForm = new MultipartFormDataContent();
        var jpgContent = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02, 0xFF, 0xD9]);
        jpgContent.Headers.ContentType = MediaTypeHeaderValue.Parse("image/jpeg");
        photoForm.Add(jpgContent, "file", "hud-capture.jpg");
        photoForm.Add(new StringContent("cand-1"), "configId");
        photoForm.Add(new StringContent("0.5x Macro"), "lensLabel");

        using var upResp = await client.PostAsync("/api/upload", photoForm);
        Assert.Equal(HttpStatusCode.OK, upResp.StatusCode);
        Assert.NotNull(lastCapture);
        Assert.True(File.Exists(lastCapture!.FilePath));
        Assert.Equal("0.5x Macro", lastCapture.LensLabel);

        // 4. Video upload
        using var vidForm = new MultipartFormDataContent();
        var vidContent = new ByteArrayContent([0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70]);
        vidContent.Headers.ContentType = MediaTypeHeaderValue.Parse("video/mp4");
        vidForm.Add(vidContent, "file", "oled-scan.mp4");
        vidForm.Add(new StringContent("0.5x Macro"), "lensLabel");

        using var vidResp = await client.PostAsync("/api/upload-video", vidForm);
        Assert.Equal(HttpStatusCode.OK, vidResp.StatusCode);
        Assert.NotNull(lastVideo);
        Assert.True(File.Exists(lastVideo!.FilePath));

        // 5. Remote sweep request
        using var sweepResp = await client.PostAsync(
            "/api/request-sweep",
            new StringContent("""{"activeLens":"Telephoto 3x"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, sweepResp.StatusCode);
        Assert.Equal("Telephoto 3x", sweepLens);
    }
}
