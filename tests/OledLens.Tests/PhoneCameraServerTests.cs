using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using OledLens.Models;
using OledLens.Services;
using Xunit;

namespace OledLens.Tests;

public class PhoneCameraServerTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly LocalCertificateAuthorityService _caService;
    private readonly PhoneCameraServer _server;

    public PhoneCameraServerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OledLensServerTests", Guid.NewGuid().ToString("N"));
        string prefix = $"OledLens-Srv-{Guid.NewGuid().ToString("N")[..10]}";
        _caService = new LocalCertificateAuthorityService(prefix, _tempDir);
        _server = new PhoneCameraServer(_tempDir, _caService);
    }

    public async Task InitializeAsync()
    {
        await _server.StartAsync(preferredHttpPort: 18088, preferredHttpsPort: 18443);
    }

    [Fact]
    public async Task Server_CompletesCngTrustedHttpsHandshakeServesHudAndEndpoints()
    {
        PhoneCaptureReceivedEventArgs? received = null;
        _server.PhotoCaptured += (_, args) => received = args;
        _server.UpdateActiveTarget("cfg-test", "Test Config", "Step 1/2");

        using var httpClient = new HttpClient();
        string statusJson = await httpClient.GetStringAsync($"http://127.0.0.1:{_server.HttpPort}/api/status");
        Assert.Contains("cfg-test", statusJson);
        Assert.Contains("Step 1/2", statusJson);

        // Verify public CA cert & Apple .mobileconfig endpoints
        using X509Certificate2 expectedCa = _caService.EnsureCaExists();
        byte[] cerBytes = await httpClient.GetByteArrayAsync($"http://127.0.0.1:{_server.HttpPort}/ca.cer");
        Assert.Equal(expectedCa.RawData, cerBytes);

        HttpResponseMessage profileResp = await httpClient.GetAsync($"http://127.0.0.1:{_server.HttpPort}/ca.mobileconfig");
        Assert.Equal(HttpStatusCode.OK, profileResp.StatusCode);
        Assert.Equal("application/x-apple-aspen-config", profileResp.Content.Headers.ContentType?.MediaType);
        string profileXml = await profileResp.Content.ReadAsStringAsync();
        Assert.Contains("OledLens Local Calibration CA", profileXml);

        // Verify upload, telemetry, sweep trigger, and video endpoints
        using var form = new MultipartFormDataContent();
        byte[] dummyImage = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01, 0x02];
        var fileContent = new ByteArrayContent(dummyImage);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("image/png");
        form.Add(fileContent, "file", "test.png");
        form.Add(new StringContent("cfg-test"), "configId");
        form.Add(new StringContent("Macro"), "lensLabel");

        HttpResponseMessage resp = await httpClient.PostAsync($"http://127.0.0.1:{_server.HttpPort}/api/upload", form);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.NotNull(received);
        Assert.Equal("cfg-test", received!.ConfigId);
        Assert.Equal("Macro", received.LensLabel);
        Assert.True(File.Exists(received.FilePath));

        PhoneAlignmentTelemetry? lastTelemetry = null;
        string? sweepLens = null;
        PhoneVideoRecordedEventArgs? videoArgs = null;
        _server.TelemetryReceived += (_, t) => lastTelemetry = t;
        _server.RemoteSweepRequested += (_, l) => sweepLens = l;
        _server.VideoRecorded += (_, v) => videoArgs = v;

        HttpResponseMessage telResp = await httpClient.PostAsJsonAsync(
            $"http://127.0.0.1:{_server.HttpPort}/api/telemetry",
            new PhoneAlignmentTelemetry
            {
                IsAligned = true,
                FrameOk = true,
                DistanceOk = true,
                LevelOk = true,
                FocusOk = true,
                SteadyOk = true,
                ActiveLens = "1× Wide",
                GuidanceText = "LINED UP"
            });
        Assert.Equal(HttpStatusCode.OK, telResp.StatusCode);
        Assert.NotNull(lastTelemetry);
        Assert.True(lastTelemetry!.IsAligned);

        HttpResponseMessage sweepResp = await httpClient.PostAsJsonAsync(
            $"http://127.0.0.1:{_server.HttpPort}/api/request-sweep",
            new { activeLens = "0.5× Macro" });
        Assert.Equal(HttpStatusCode.OK, sweepResp.StatusCode);
        Assert.Equal("0.5× Macro", sweepLens);

        using var vidForm = new MultipartFormDataContent();
        var vidContent = new ByteArrayContent([0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70]);
        vidContent.Headers.ContentType = MediaTypeHeaderValue.Parse("video/mp4");
        vidForm.Add(vidContent, "file", "clip.mp4");
        HttpResponseMessage vidResp = await httpClient.PostAsync($"http://127.0.0.1:{_server.HttpPort}/api/upload-video", vidForm);
        Assert.Equal(HttpStatusCode.OK, vidResp.StatusCode);
        Assert.NotNull(videoArgs);
        Assert.True(File.Exists(videoArgs!.FilePath));

        // Verify live Kestrel HTTPS handshake using the non-exportable CNG leaf cert validated against the test CA
        using var tlsHandler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
            {
                if (cert is null) return false;
                using var leafCopy = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(expectedCa);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return chain.Build(leafCopy);
            }
        };
        using var tlsClient = new HttpClient(tlsHandler);
        string hudHtml = await tlsClient.GetStringAsync($"https://127.0.0.1:{_server.HttpsPort}/");
        Assert.Contains("bfsQueue", hudHtml);
        Assert.Contains("paraErr", hudHtml);
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _caService.DeleteKeysOnly();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
