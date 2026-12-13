using System.Windows;
using OledLens.Services;
using OledLens.Views;

namespace OledLens;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--install-ca", StringComparison.OrdinalIgnoreCase)))
        {
            var ca = new LocalCertificateAuthorityService();
            bool ok = ca.InstallCaIntoWindowsStore(out _);
            Shutdown(ok ? 0 : 1);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--uninstall-ca", StringComparison.OrdinalIgnoreCase)))
        {
            var ca = new LocalCertificateAuthorityService();
            bool ok = ca.UninstallCaAndDestroyKeys(out _);
            Shutdown(ok ? 0 : 1);
            return;
        }

        bool isInspect = e.Args.Any(a => string.Equals(a, "--inspect", StringComparison.OrdinalIgnoreCase));
        if (isInspect)
        {
            int? parentPid = null;
            string? pidArg = e.Args.FirstOrDefault(a => a.StartsWith("--parent-pid=", StringComparison.OrdinalIgnoreCase));
            if (pidArg is not null && int.TryParse(pidArg["--parent-pid=".Length..], out int parsed))
            {
                parentPid = parsed;
            }

            var inspectWindow = new LiveInspectWindow(parentPid);
            MainWindow = inspectWindow;
            inspectWindow.Show();
            return;
        }

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }
}
