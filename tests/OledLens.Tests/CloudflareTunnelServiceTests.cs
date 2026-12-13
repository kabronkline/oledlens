using System.IO;
using System.Text;
using OledLens.Services;
using Xunit;

namespace OledLens.Tests;

public class CloudflareTunnelServiceTests
{
    [Theory]
    [InlineData("2026-12-13T23:00:00Z INF +--------------------------------------------------------------------------------------------+")]
    [InlineData("   ")]
    [InlineData("https://example.com/not-a-tunnel")]
    public void TryParseTunnelUrl_ReturnsFalseForNonTunnelLines(string line)
    {
        bool ok = CloudflareTunnelService.TryParseTunnelUrl(line, out string url);
        Assert.False(ok);
        Assert.Equal(string.Empty, url);
    }

    [Fact]
    public void TryParseTunnelUrl_ExtractsTryCloudflareUrlFromStderrBanner()
    {
        const string line = "2026-12-13T23:00:01Z INF |  https://copper-amber-lantern-71.trycloudflare.com                                  |";
        bool ok = CloudflareTunnelService.TryParseTunnelUrl(line, out string url);
        Assert.True(ok);
        Assert.Equal("https://copper-amber-lantern-71.trycloudflare.com", url);
    }

    [Fact]
    public void ComputeFileSha256Hex_ComputesLowercaseHexDigest()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"oledlens-sha-{Guid.NewGuid():N}.bin");
        try
        {
            File.WriteAllBytes(tempFile, Encoding.ASCII.GetBytes("abc"));
            string hash = CloudflareTunnelService.ComputeFileSha256Hex(tempFile);
            Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", hash);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }
}
