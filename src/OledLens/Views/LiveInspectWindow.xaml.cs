using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using OledLens.Services;

namespace OledLens.Views;

public partial class LiveInspectWindow : Window
{
    private readonly int? _parentPid;

    public LiveInspectWindow(int? parentPid = null)
    {
        _parentPid = parentPid;
        InitializeComponent();
        LoadLiveRegistrySummary();
        Loaded += LiveInspectWindow_Loaded;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int darkMode = 1;
                _ = NativeMethods.DwmSetWindowAttribute(
                    hwnd,
                    NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE,
                    ref darkMode,
                    Marshal.SizeOf<int>());
            }
        }
        catch
        {
            // Ignore on older Windows builds.
        }
    }

    private async void LiveInspectWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            string userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OledLens",
                "WebView2");
            Directory.CreateDirectory(userDataDir);

            CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
            await ChromiumWebView.EnsureCoreWebView2Async(env);
            ChromiumWebView.NavigateToString(BuildChromiumVerifyHtml());
        }
        catch (Exception ex)
        {
            ChromiumWebView.Visibility = Visibility.Collapsed;
            WebViewFallbackText.Visibility = Visibility.Visible;
            WebViewFallbackText.Text = $"WebView2 runtime unavailable ({ex.Message}). Open Chrome/Edge or restart VS Code to inspect Chromium.";
        }
    }

    private void LoadLiveRegistrySummary()
    {
        try
        {
            var registry = new FontRegistryService();
            var monitorService = new MonitorService(registry);
            var monitors = monitorService.GetMonitors();
            var global = registry.ReadGlobalSmoothingSettings();

            string displaysSummary = monitors.Count == 0
                ? "No active displays detected"
                : string.Join("  |  ", monitors.Select(m =>
                    $"{m.DisplayKey}: {m.AppliedSettings.EffectiveModeSummary}, Γ {m.AppliedSettings.GammaFormatted}, EC {m.AppliedSettings.EnhancedContrastFormatted}, GEC {m.AppliedSettings.GrayscaleEnhancedContrastFormatted}"));

            string gdiSummary = global.FontSmoothingEnabled
                ? $"GDI: {global.FontSmoothingTypeLabel}, {global.FontSmoothingOrientationLabel}"
                : "GDI: Disabled";

            ActiveSettingsBanner.Text = $"{displaysSummary}   ·   {gdiSummary}";

            SignalPathBanner.Text = string.Join("  |  ", monitors.Select(m =>
                $"{m.DisplayKey}: {m.SignalPathBadge}" + (m.HasHklmFallbackValues ? $" · HKLM: {m.HklmSummary}" : "")));
        }
        catch (Exception ex)
        {
            ActiveSettingsBanner.Text = $"Unable to read live OS settings: {ex.Message}";
        }
    }

    private static string BuildChromiumVerifyHtml() => """
<!doctype html>
<html>
<head>
<meta charset="utf-8" />
<style>
  body { margin:0; font-family:"Segoe UI",system-ui,sans-serif; background:#121418; color:#eaeef5; }
  .dark { background:#000000; padding:12px; border-bottom:1px solid #262a34; }
  .light { background:#ffffff; color:#141414; padding:12px; }
  .mono { font-family:Consolas,"Cascadia Mono",monospace; font-size:12.5px; margin-top:8px; color:#d4d4d4; background:#1e1e1e; padding:8px; border-radius:6px; }
  .small { font-size:11px; opacity:0.75; margin-bottom:6px; }
  p { margin:4px 0; font-size:14px; line-height:1.45; }
</style>
</head>
<body>
  <div class="dark">
    <div class="small">CHROMIUM SKIA · PURE BLACK (#000000) · Uses Primary Display's PixelStructure &amp; Gamma</div>
    <p>The quick brown fox jumps over the lazy dog. Il1| O0Q eacgmrw 0123456789</p>
    <div class="mono">if (primary.PixelStructure == 0) renderGrayscale(); // VS Code &amp; Chrome</div>
  </div>
  <div class="light">
    <div class="small">CHROMIUM SKIA · LIGHT (#FFFFFF) · Uses EnhancedContrastLevel (ignores ClearTypeLevel)</div>
    <p>Inspect vertical stems for green/magenta or cyan/red fringes: Il1| O0Q [{()}] => != ===</p>
    <p style="font-size:12px;">12px UI density: Settings · Extensions · Terminal · Output · Problems</p>
  </div>
</body>
</html>
""";

    private void ReturnToTuner_Click(object sender, RoutedEventArgs e)
    {
        if (_parentPid is int pid)
        {
            try
            {
                using Process parent = Process.GetProcessById(pid);
                IntPtr hwnd = parent.MainWindowHandle;
                if (hwnd != IntPtr.Zero)
                {
                    _ = NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
                    _ = NativeMethods.SetForegroundWindow(hwnd);
                }
            }
            catch
            {
                // Parent process may have exited.
            }
        }
    }
}
