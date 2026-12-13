using System.Diagnostics;

namespace OledLens.Services;

/// <summary>
/// Spawns and refreshes a separate child process (--inspect) so Windows initializes fresh
/// DirectWrite and GDI rendering state from the updated Registry settings for real OS inspection.
/// </summary>
public sealed class InspectWindowLauncher : IDisposable
{
    private Process? _inspectProcess;

    public bool IsOpen
    {
        get
        {
            try
            {
                return _inspectProcess is not null && !_inspectProcess.HasExited;
            }
            catch
            {
                return false;
            }
        }
    }

    public void LaunchOrRefresh()
    {
        CloseExisting();

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return;
        }

        int parentPid = Environment.ProcessId;
        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"--inspect --parent-pid={parentPid}",
            UseShellExecute = false
        };

        _inspectProcess = Process.Start(startInfo);
    }

    public void CloseExisting()
    {
        if (_inspectProcess is null) return;

        try
        {
            if (!_inspectProcess.HasExited)
            {
                if (_inspectProcess.CloseMainWindow())
                {
                    if (!_inspectProcess.WaitForExit(450))
                    {
                        _inspectProcess.Kill();
                    }
                }
                else
                {
                    _inspectProcess.Kill();
                }
            }
        }
        catch
        {
            // Ignore race if user already closed the inspection window manually.
        }
        finally
        {
            _inspectProcess.Dispose();
            _inspectProcess = null;
        }
    }

    public void Dispose() => CloseExisting();
}
