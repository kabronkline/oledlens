using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using OledLens.Models;
using OledLens.Services;

namespace OledLens.Views;

public partial class OpticalTargetWindow : Window
{
    private bool _isFullscreenBlackout;
    private WindowStyle _savedStyle;
    private WindowState _savedState;
    private ResizeMode _savedResizeMode;

    public OpticalTargetWindow(DirectWritePreviewRenderer renderer)
    {
        InitializeComponent();
        TargetCanvas.Renderer = renderer;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            SetFullscreenBlackout(!_isFullscreenBlackout);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _isFullscreenBlackout)
        {
            SetFullscreenBlackout(false);
            e.Handled = true;
        }
    }

    private void FullscreenBlackout_Click(object sender, RoutedEventArgs e)
    {
        SetFullscreenBlackout(!_isFullscreenBlackout);
    }

    private void SetFullscreenBlackout(bool enabled)
    {
        if (enabled == _isFullscreenBlackout) return;

        if (enabled)
        {
            _savedStyle = WindowStyle;
            _savedState = WindowState;
            _savedResizeMode = ResizeMode;

            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            WindowState = WindowState.Maximized;

            HeaderBar.Visibility = Visibility.Collapsed;
            RootGrid.Margin = new Thickness(0);
            CanvasFrame.BorderThickness = new Thickness(0);
            CanvasFrame.CornerRadius = new CornerRadius(0);
            FullscreenBtn.Content = "Exit Blackout (Esc)";
            _isFullscreenBlackout = true;
        }
        else
        {
            Topmost = false;
            WindowStyle = _savedStyle;
            ResizeMode = _savedResizeMode;
            WindowState = _savedState;

            HeaderBar.Visibility = Visibility.Visible;
            RootGrid.Margin = new Thickness(14);
            CanvasFrame.BorderThickness = new Thickness(1);
            CanvasFrame.CornerRadius = new CornerRadius(8);
            FullscreenBtn.Content = "Fullscreen Blackout (F11)";
            _isFullscreenBlackout = false;
        }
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

    public void UpdateTargetConfig(CalibrationCandidateConfig config, MonitorInfoModel? monitor = null)
    {
        if (monitor is not null)
        {
            // Place target on the selected monitor if not already positioned
            var bounds = monitor.Bounds;
            if (bounds.Right > bounds.Left && bounds.Bottom > bounds.Top)
            {
                // Keep within monitor work area cleanly on first show
                if (Left < bounds.Left || Left >= bounds.Right)
                {
                    Left = bounds.Left + Math.Max(20, (bounds.Right - bounds.Left - Width) / 2.0);
                    Top = bounds.Top + Math.Max(20, (bounds.Bottom - bounds.Top - Height) / 2.0);
                }
            }
        }

        ConfigTitleText.Text = config.Name;
        ConfigParamsText.Text = config.ParameterSummary;
        TargetCanvas.FontSettings = config.DisplaySettings;
        TargetCanvas.RenderPreview();
    }
}
