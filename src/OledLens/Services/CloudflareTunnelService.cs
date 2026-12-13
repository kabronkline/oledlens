using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace OledLens.Services;

public interface ICloudflareTunnelService : IAsyncDisposable
{
    bool IsRunning { get; }
    string? PublicHttpsUrl { get; }
    string StatusMessage { get; }
    event EventHandler<string>? StatusChanged;

    Task<string> StartTunnelAsync(
        int localHttpPort,
        Func<string, CancellationToken, Task<bool>>? readinessCheck = null,
        CancellationToken ct = default);

    Task StopAsync();
}

/// <summary>
/// Manages an ephemeral Cloudflare Quick Tunnel pointing to OledLens's local loopback server.
/// Automatically downloads and SHA-256 verifies a pinned official cloudflared binary and ties
/// child process lifetime to OledLens via a Windows Job Object.
/// </summary>
public sealed partial class CloudflareTunnelService : ICloudflareTunnelService
{
    public const string PinnedVersion = "2026.12.0";
    public const string DownloadUrl =
        "https://github.com/cloudflare/cloudflared/releases/download/2026.12.0/cloudflared-windows-amd64.exe";
    public const string PinnedSha256 =
        "d0e5ea55d46d0d28e5b55029f5a960b08751594634eb75e43652aeeb0082bcba";

    private const uint JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    private readonly string _toolsDirectory;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private Process? _process;
    private IntPtr _jobHandle;
    private string _statusMessage = "HTTPS tunnel not started.";

    public bool IsRunning => _process is { HasExited: false } && !string.IsNullOrEmpty(PublicHttpsUrl);
    public string? PublicHttpsUrl { get; private set; }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (!string.Equals(_statusMessage, value, StringComparison.Ordinal))
            {
                _statusMessage = value;
                StatusChanged?.Invoke(this, value);
            }
        }
    }

    public event EventHandler<string>? StatusChanged;

    public CloudflareTunnelService(string? toolsDirectory = null)
    {
        _toolsDirectory = toolsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OledLens",
            "tools");
    }

    public string CachedBinaryPath => Path.Combine(_toolsDirectory, $"cloudflared-{PinnedVersion}.exe");

    public async Task<string> StartTunnelAsync(
        int localHttpPort,
        Func<string, CancellationToken, Task<bool>>? readinessCheck = null,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);

            string binaryPath = await EnsureBinaryAsync(ct).ConfigureAwait(false);

            StatusMessage = "Opening ephemeral Cloudflare HTTPS tunnel...";

            var urlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stderrTail = new Queue<string>(12);

            var psi = new ProcessStartInfo
            {
                FileName = binaryPath,
                Arguments = $"tunnel --no-autoupdate --url http://127.0.0.1:{localHttpPort} --protocol http2",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

            void HandleLine(string? line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    return;

                lock (stderrTail)
                {
                    if (stderrTail.Count >= 12)
                        stderrTail.Dequeue();
                    stderrTail.Enqueue(line.Trim());
                }

                if (TryParseTunnelUrl(line, out string parsedUrl))
                    urlTcs.TrySetResult(parsedUrl);
            }

            proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
            proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);
            proc.Exited += (_, _) =>
            {
                if (!urlTcs.Task.IsCompleted)
                {
                    string tail;
                    lock (stderrTail)
                    {
                        tail = string.Join(" | ", stderrTail);
                    }
                    urlTcs.TrySetException(new InvalidOperationException(
                        string.IsNullOrWhiteSpace(tail)
                            ? $"cloudflared exited with code {proc.ExitCode}."
                            : $"cloudflared exited ({proc.ExitCode}): {tail}"));
                }
            };

            if (!proc.Start())
                throw new InvalidOperationException("Failed to launch cloudflared process.");

            _process = proc;
            AttachKillOnCloseJob(proc);

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var startupTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startupTimeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            string publicUrl;
            try
            {
                publicUrl = await urlTcs.Task.WaitAsync(startupTimeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                await StopInternalAsync().ConfigureAwait(false);
                throw;
            }

            PublicHttpsUrl = publicUrl;

            Func<string, CancellationToken, Task<bool>> probe = readinessCheck ?? ProbeTunnelHealthAsync;
            StatusMessage = "Tunnel URL assigned — waiting for Cloudflare DNS propagation...";

            bool ready = false;
            var waitDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < waitDeadline && !ct.IsCancellationRequested && !proc.HasExited)
            {
                try
                {
                    if (await probe(publicUrl, ct).ConfigureAwait(false))
                    {
                        ready = true;
                        break;
                    }
                }
                catch
                {
                }

                await Task.Delay(600, ct).ConfigureAwait(false);
            }

            if (proc.HasExited)
            {
                await StopInternalAsync().ConfigureAwait(false);
                throw new InvalidOperationException("cloudflared stopped before the HTTPS tunnel became ready.");
            }

            StatusMessage = ready
                ? "Secure Cloudflare HTTPS Tunnel Live · Zero Cert Warnings"
                : "HTTPS Tunnel live (DNS propagation still finishing — retry QR if Safari can't resolve yet)";

            return publicUrl;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
            StatusMessage = "HTTPS tunnel stopped.";
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lock.Dispose();
    }

    public async Task<string> EnsureBinaryAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(_toolsDirectory);
        string targetPath = CachedBinaryPath;

        if (File.Exists(targetPath))
        {
            string existingHash = ComputeFileSha256Hex(targetPath);
            if (string.Equals(existingHash, PinnedSha256, StringComparison.OrdinalIgnoreCase))
                return targetPath;

            TryDelete(targetPath);
        }

        string tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            StatusMessage = $"Downloading cloudflared {PinnedVersion} for HTTPS tunnel...";

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("OledLens/1.0");

            using HttpResponseMessage resp = await http
                .GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long? totalBytes = resp.Content.Headers.ContentLength;
            await using (Stream netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                long downloaded = 0;
                int lastPercent = -1;

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0)
                        break;

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;

                    if (totalBytes is > 0)
                    {
                        int pct = (int)Math.Clamp((downloaded * 100L) / totalBytes.Value, 0, 100);
                        if (pct >= lastPercent + 10 || pct == 100)
                        {
                            lastPercent = pct;
                            StatusMessage = $"Downloading cloudflared {PinnedVersion}... {pct}%";
                        }
                    }
                }
            }

            StatusMessage = "Verifying cloudflared SHA-256 checksum...";
            string actualHash = ComputeFileSha256Hex(tempPath);
            if (!string.Equals(actualHash, PinnedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(tempPath);
                throw new InvalidOperationException(
                    $"cloudflared SHA-256 verification failed. Expected {PinnedSha256}, got {actualHash}.");
            }

            File.Move(tempPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private async Task StopInternalAsync()
    {
        PublicHttpsUrl = null;

        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }

        if (_jobHandle != IntPtr.Zero)
        {
            try { CloseHandle(_jobHandle); } catch { }
            _jobHandle = IntPtr.Zero;
        }
    }

    private static async Task<bool> ProbeTunnelHealthAsync(string publicUrl, CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = TimeSpan.FromSeconds(4)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using HttpResponseMessage resp = await client
            .GetAsync($"{publicUrl.TrimEnd('/')}/api/health", ct)
            .ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    public static bool TryParseTunnelUrl(string? line, out string url)
    {
        url = string.Empty;
        if (string.IsNullOrWhiteSpace(line))
            return false;

        Match match = TryCloudflareRegex().Match(line);
        if (!match.Success)
            return false;

        url = match.Value;
        return true;
    }

    public static string ComputeFileSha256Hex(string path)
    {
        using FileStream fs = File.OpenRead(path);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private void AttachKillOnCloseJob(Process process)
    {
        try
        {
            IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                return;

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JobObjectLimitKillOnJobClose
                }
            };

            int length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, ptr, fDeleteOld: false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ptr, (uint)length)
                    || !AssignProcessToJobObject(job, process.Handle))
                {
                    CloseHandle(job);
                    return;
                }

                _jobHandle = job;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch
        {
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    [GeneratedRegex(@"https://[a-z0-9-]+\.trycloudflare\.com", RegexOptions.IgnoreCase)]
    private static partial Regex TryCloudflareRegex();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        uint jobObjectInfoClass,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
