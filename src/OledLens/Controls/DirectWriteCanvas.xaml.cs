using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OledLens.Models;
using OledLens.Services;

namespace OledLens.Controls;

/// <summary>
/// Renders text at exact 1:1 physical pixels using DirectWritePreviewRenderer and exposes a zoomed Pixel Loupe.
/// </summary>
public partial class DirectWriteCanvas : UserControl
{
    public static readonly DependencyProperty RendererProperty = DependencyProperty.Register(
        nameof(Renderer), typeof(DirectWritePreviewRenderer), typeof(DirectWriteCanvas),
        new PropertyMetadata(null, OnRenderInputChanged));

    public static readonly DependencyProperty FontSettingsProperty = DependencyProperty.Register(
        nameof(FontSettings), typeof(DisplayFontSettings), typeof(DirectWriteCanvas),
        new PropertyMetadata(null, OnFontSettingsChanged));

    public static readonly DependencyProperty SampleTextProperty = DependencyProperty.Register(
        nameof(SampleText), typeof(string), typeof(DirectWriteCanvas),
        new PropertyMetadata(
            "The quick brown fox jumps over the lazy dog. 0123456789\n" +
            "Subpixel fringing check: Il1| O0Q eacgmrw [{()}] => != ===\n" +
            "Small 11px UI labels, crisp stems, and clean dark-mode contrast.",
            OnRenderInputChanged));

    public static readonly DependencyProperty FontFamilyNameProperty = DependencyProperty.Register(
        nameof(FontFamilyName), typeof(string), typeof(DirectWriteCanvas),
        new PropertyMetadata("Segoe UI", OnRenderInputChanged));

    public static readonly DependencyProperty FontSizeDipProperty = DependencyProperty.Register(
        nameof(FontSizeDip), typeof(double), typeof(DirectWriteCanvas),
        new PropertyMetadata(14.0, OnRenderInputChanged));

    public static readonly DependencyProperty ThemeModeProperty = DependencyProperty.Register(
        nameof(ThemeMode), typeof(PreviewThemeMode), typeof(DirectWriteCanvas),
        new PropertyMetadata(PreviewThemeMode.DarkCharcoal, OnRenderInputChanged));

    public static readonly DependencyProperty RenderModeProperty = DependencyProperty.Register(
        nameof(RenderMode), typeof(PreviewRenderMode), typeof(DirectWriteCanvas),
        new PropertyMetadata(PreviewRenderMode.Paragraph, OnRenderInputChanged));

    public static readonly DependencyProperty TargetRendererProperty = DependencyProperty.Register(
        nameof(TargetRenderer), typeof(PreviewTargetRenderer), typeof(DirectWriteCanvas),
        new PropertyMetadata(PreviewTargetRenderer.AutoPerApp, OnRenderInputChanged));

    public static readonly DependencyProperty DWriteRenderingModeProperty = DependencyProperty.Register(
        nameof(DWriteRenderingMode), typeof(PreviewDWriteMode), typeof(DirectWriteCanvas),
        new PropertyMetadata(PreviewDWriteMode.NaturalSymmetric, OnRenderInputChanged));

    public static readonly DependencyProperty LoupeModeProperty = DependencyProperty.Register(
        nameof(LoupeMode), typeof(SubpixelLoupeMode), typeof(DirectWriteCanvas),
        new PropertyMetadata(SubpixelLoupeMode.FlatPixels, OnLoupeInputChanged));

    public static readonly DependencyProperty LoupeZoomProperty = DependencyProperty.Register(
        nameof(LoupeZoom), typeof(int), typeof(DirectWriteCanvas),
        new PropertyMetadata(6, OnLoupeInputChanged));

    public static readonly DependencyProperty LoupeBitmapProperty = DependencyProperty.Register(
        nameof(LoupeBitmap), typeof(WriteableBitmap), typeof(DirectWriteCanvas),
        new PropertyMetadata(null));

    public static readonly DependencyProperty EnableInteractiveLoupeProperty = DependencyProperty.Register(
        nameof(EnableInteractiveLoupe), typeof(bool), typeof(DirectWriteCanvas),
        new PropertyMetadata(true));

    private WriteableBitmap? _lastBitmap;
    private Point? _inspectDipPoint;
    private bool _loupeLocked;

    public DirectWritePreviewRenderer? Renderer
    {
        get => (DirectWritePreviewRenderer?)GetValue(RendererProperty);
        set => SetValue(RendererProperty, value);
    }

    public DisplayFontSettings? FontSettings
    {
        get => (DisplayFontSettings?)GetValue(FontSettingsProperty);
        set => SetValue(FontSettingsProperty, value);
    }

    public string SampleText
    {
        get => (string)GetValue(SampleTextProperty);
        set => SetValue(SampleTextProperty, value);
    }

    public string FontFamilyName
    {
        get => (string)GetValue(FontFamilyNameProperty);
        set => SetValue(FontFamilyNameProperty, value);
    }

    public double FontSizeDip
    {
        get => (double)GetValue(FontSizeDipProperty);
        set => SetValue(FontSizeDipProperty, value);
    }

    public PreviewThemeMode ThemeMode
    {
        get => (PreviewThemeMode)GetValue(ThemeModeProperty);
        set => SetValue(ThemeModeProperty, value);
    }

    public PreviewRenderMode RenderMode
    {
        get => (PreviewRenderMode)GetValue(RenderModeProperty);
        set => SetValue(RenderModeProperty, value);
    }

    public PreviewTargetRenderer TargetRenderer
    {
        get => (PreviewTargetRenderer)GetValue(TargetRendererProperty);
        set => SetValue(TargetRendererProperty, value);
    }

    public PreviewDWriteMode DWriteRenderingMode
    {
        get => (PreviewDWriteMode)GetValue(DWriteRenderingModeProperty);
        set => SetValue(DWriteRenderingModeProperty, value);
    }

    public SubpixelLoupeMode LoupeMode
    {
        get => (SubpixelLoupeMode)GetValue(LoupeModeProperty);
        set => SetValue(LoupeModeProperty, value);
    }

    public int LoupeZoom
    {
        get => (int)GetValue(LoupeZoomProperty);
        set => SetValue(LoupeZoomProperty, value);
    }

    public WriteableBitmap? LoupeBitmap
    {
        get => (WriteableBitmap?)GetValue(LoupeBitmapProperty);
        set => SetValue(LoupeBitmapProperty, value);
    }

    public bool EnableInteractiveLoupe
    {
        get => (bool)GetValue(EnableInteractiveLoupeProperty);
        set => SetValue(EnableInteractiveLoupeProperty, value);
    }

    public DirectWriteCanvas()
    {
        InitializeComponent();
        Loaded += (_, _) => RenderPreview();
        SizeChanged += (_, _) => RenderPreview();
        MouseMove += OnCanvasMouseMove;
        MouseLeftButtonDown += OnCanvasMouseLeftButtonDown;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RenderPreview();
    }

    private static void OnRenderInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DirectWriteCanvas canvas)
        {
            canvas.RenderPreview();
        }
    }

    private static void OnLoupeInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DirectWriteCanvas canvas)
        {
            canvas.UpdateLoupe();
        }
    }

    private static void OnFontSettingsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DirectWriteCanvas canvas) return;

        if (e.OldValue is DisplayFontSettings oldSettings)
        {
            oldSettings.PropertyChanged -= canvas.OnSettingsPropertyChanged;
        }
        if (e.NewValue is DisplayFontSettings newSettings)
        {
            newSettings.PropertyChanged += canvas.OnSettingsPropertyChanged;
        }

        canvas.RenderPreview();
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        RenderPreview();
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (!EnableInteractiveLoupe || _loupeLocked) return;
        _inspectDipPoint = e.GetPosition(this);
        UpdateLoupe();
    }

    private void OnCanvasMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!EnableInteractiveLoupe) return;
        _loupeLocked = !_loupeLocked;
        _inspectDipPoint = e.GetPosition(this);
        UpdateLoupe();
    }

    public void RenderPreview()
    {
        if (!IsLoaded || Renderer is null || ActualWidth < 32 || ActualHeight < 24)
        {
            return;
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        DisplayFontSettings effective = FontSettings ?? DisplayFontSettings.WindowsDefault();

        var request = new PreviewRenderRequest
        {
            Settings = effective,
            LogicalWidth = ActualWidth,
            LogicalHeight = ActualHeight,
            DpiScaleX = dpi.DpiScaleX,
            DpiScaleY = dpi.DpiScaleY,
            FontFamilyName = string.IsNullOrWhiteSpace(FontFamilyName) ? "Segoe UI" : FontFamilyName,
            FontSizeDip = (float)Math.Clamp(FontSizeDip, 9.0, 32.0),
            SampleText = SampleText ?? string.Empty,
            ThemeMode = ThemeMode,
            RenderMode = RenderMode,
            TargetRenderer = TargetRenderer,
            DWriteMode = DWriteRenderingMode
        };

        _lastBitmap = Renderer.RenderTextPreview(request);
        PreviewImage.Source = _lastBitmap;
        UpdateLoupe();
    }

    private void UpdateLoupe()
    {
        if (_lastBitmap is null) return;

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        Point dipPt = _inspectDipPoint ?? new Point(70, 48);
        int px = (int)Math.Round(dipPt.X * dpi.DpiScaleX);
        int py = (int)Math.Round(dipPt.Y * dpi.DpiScaleY);

        LoupeBitmap = DirectWritePreviewRenderer.CreateLoupeBitmap(
            _lastBitmap,
            px,
            py,
            sampleWidth: 44,
            sampleHeight: 18,
            zoomFactor: Math.Clamp(LoupeZoom, 4, 10),
            loupeMode: LoupeMode);
    }
}
