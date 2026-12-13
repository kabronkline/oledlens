using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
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
    public async Task StartAsync_ServesPlainHttpCompanionAndNativeCameraInput()
    {
        string url = await _server.StartAsync(0);
        Assert.StartsWith("http://", url);
        Assert.True(_server.IsRunning);
        Assert.True(_server.HttpPort > 0);

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_server.HttpPort}/") };
        string html = await client.GetStringAsync("/");

        Assert.Contains("capture=\"environment\"", html);
        Assert.Contains("/api/upload", html);
        Assert.Contains("Zero TLS", html);
    }

    [Fact]
    public async Task StatusAndHeartbeatEndpoints_ReflectTargetStateAndConnection()
    {
        await _server.StartAsync(0);
        _server.CurrentTargetLabel = "ClearType RGB · Gamma 1.4";
        _server.CurrentCandidateIndex = 2;
        _server.TotalCandidates = 6;

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_server.HttpPort}/") };

        using var hbResp = await client.PostAsync("/api/heartbeat", content: null);
        Assert.Equal(HttpStatusCode.OK, hbResp.StatusCode);
        Assert.True(_server.IsPhoneConnected);

        string statusJson = await client.GetStringAsync("/api/status");
        using var doc = JsonDocument.Parse(statusJson);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("ClearType RGB · Gamma 1.4", doc.RootElement.GetProperty("targetLabel").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("candidateIndex").GetInt32());
        Assert.Equal(6, doc.RootElement.GetProperty("totalCandidates").GetInt32());
        Assert.True(doc.RootElement.GetProperty("phoneConnected").GetBoolean());
    }

    [Fact]
    public async Task UploadPhotoEndpoint_SavesFileAndReturnsFeedbackJson()
    {
        await _server.StartAsync(0);
        string? capturedPath = null;
        string? capturedLens = null;

        _server.OnPhotoCapturedAsync = (path, label, lens) =>
        {
            capturedPath = path;
            capturedLens = lens;
            return Task.FromResult(new PhoneUploadFeedback(
                Accepted: true,
                Message: "Scored 91.5/100 — Locked!",
                OverallScore: 91.5,
                FringingScore: 94.0,
                AcutanceScore: 89.0,
                FramedOk: true,
                FocusOk: true,
                ShutterOk: true,
                ExposureOk: true,
                AllGood: true,
                ActiveLabel: "Next Config",
                CapturedCount: 1,
                TotalCandidates: 4));
        };

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_server.HttpPort}/") };
        using var form = new MultipartFormDataContent();
        byte[] fakeJpg = [0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02, 0x03, 0xFF, 0xD9];
        var fileContent = new ByteArrayContent(fakeJpg);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("image/jpeg");
        form.Add(fileContent, "file", "IMG_1001.jpg");
        form.Add(new StringContent("0.5x Macro"), "lens");

        using var resp = await client.PostAsync("/api/upload", form);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        string body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.GetProperty("accepted").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("allGood").GetBoolean());
        Assert.Equal(91.5, doc.RootElement.GetProperty("overallScore").GetDouble());

        Assert.NotNull(capturedPath);
        Assert.True(File.Exists(capturedPath));
        Assert.Equal("0.5x Macro", capturedLens);
    }

    [Fact]
    public async Task RemoteStepFinishAndVideoEndpoints_TriggerCallbacksAndSaveVideo()
    {
        await _server.StartAsync(0);
        string? lastDirection = null;
        bool finishCalled = false;
        string? videoPath = null;

        _server.RemoteStepRequested += d => lastDirection = d;
        _server.RemoteFinishRequested += () => finishCalled = true;
        _server.VideoCaptured += (p, _) => videoPath = p;

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_server.HttpPort}/") };

        using var stepResp = await client.PostAsync("/api/step?direction=next", content: null);
        Assert.Equal(HttpStatusCode.OK, stepResp.StatusCode);
        Assert.Equal("next", lastDirection);

        using var finishResp = await client.PostAsync("/api/finish", content: null);
        Assert.Equal(HttpStatusCode.OK, finishResp.StatusCode);
        Assert.True(finishCalled);

        using var videoForm = new MultipartFormDataContent();
        var vidContent = new ByteArrayContent([0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70]);
        vidContent.Headers.ContentType = MediaTypeHeaderValue.Parse("video/quicktime");
        videoForm.Add(vidContent, "file", "sweep.mov");

        using var vidResp = await client.PostAsync("/api/upload-video", videoForm);
        Assert.Equal(HttpStatusCode.OK, vidResp.StatusCode);
        Assert.NotNull(videoPath);
        Assert.True(File.Exists(videoPath));
    }
}
