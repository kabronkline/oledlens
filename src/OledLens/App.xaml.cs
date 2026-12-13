using System.Windows;
using OledLens.Views;

namespace OledLens;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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
