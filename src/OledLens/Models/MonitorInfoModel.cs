using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OledLens.Models;

public readonly record struct MonitorBounds(int Left, int Top, int Right, int Bottom);

/// <summary>
/// Represents an active Windows display along with its detected OLED panel info and font settings.
/// </summary>
public sealed class MonitorInfoModel : INotifyPropertyChanged
{
    private OledPanelType _selectedPanelType;
    private SubpixelLayout _selectedLayout;
    private double _viewingDistanceInches = 28.0; // ~70cm typical desk viewing distance
    private DisplayFontSettings _appliedSettings = DisplayFontSettings.WindowsDefault();
    private DisplayFontSettings _draftSettings = DisplayFontSettings.WindowsDefault();

    public required string DisplayKey { get; init; }
    public required string DeviceName { get; init; }
    public required string FriendlyName { get; init; }
    public string ManufacturerCode { get; init; } = string.Empty;
    public string ProductCodeHex { get; init; } = string.Empty;
    public ushort ProductCodeRaw { get; init; }
    public string MonitorDevicePath { get; init; } = string.Empty;
    public string OutputTechnology { get; init; } = "Unknown";
    public int Width { get; init; }
    public int Height { get; init; }
    public int RefreshRate { get; init; }
    public uint DpiX { get; init; } = 96;
    public uint DpiY { get; init; } = 96;
    public uint RawDpiX { get; init; } = 96;
    public uint RawDpiY { get; init; } = 96;
    public int ScalePercent { get; init; } = 100;
    public bool IsPrimary { get; init; }
    public MonitorBounds Bounds { get; init; }

    // Signal-path & EDID HDR telemetry
    public string ColorEncoding { get; init; } = "RGB";
    public int BitsPerColorChannel { get; init; } = 8;
    public bool IsChromaSubsampled { get; init; }
    public bool IsHdrEnabled { get; init; }
    public double SdrWhiteLevelNits { get; init; } = 80.0;
    public bool HasEdidOledSignature { get; init; }
    public double? EdidMinLuminanceNits { get; init; }
    public double? EdidMaxLuminanceNits { get; init; }
    public double? EdidMaxAvgLuminanceNits { get; init; }
    public bool HasHklmFallbackValues { get; set; }
    public string HklmSummary { get; set; } = string.Empty;

    public SubpixelLayout DetectedLayout { get; init; }
    public OledPanelType DetectedPanelType { get; init; }
    public string PanelMatchReason { get; init; } = string.Empty;

    public SubpixelLayout SelectedLayout
    {
        get => _selectedLayout;
        set
        {
            if (_selectedLayout != value)
            {
                _selectedLayout = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedLayoutDisplayName));
            }
        }
    }

    public double ViewingDistanceInches
    {
        get => _viewingDistanceInches;
        set
        {
            double clamped = Math.Clamp(value, 12.0, 96.0);
            if (Math.Abs(_viewingDistanceInches - clamped) > 0.1)
            {
                _viewingDistanceInches = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PixelsPerDegree));
                OnPropertyChanged(nameof(SignalPathBadge));
            }
        }
    }

    public double PixelsPerDegree => Math.Round(RawDpiX * ViewingDistanceInches * Math.Tan(Math.PI / 180.0), 1);

    public string SelectedLayoutDisplayName => SelectedLayout.ToDisplayName();

    public string SignalPathBadge
    {
        get
        {
            string hdr = IsHdrEnabled ? $"HDR (SDR {SdrWhiteLevelNits:0} nits)" : "SDR";
            string chroma = IsChromaSubsampled ? $"⚠ {ColorEncoding}" : ColorEncoding;
            string ppi = RawDpiX > 0 ? $"{RawDpiX} PPI (~{PixelsPerDegree:0} PPD)" : "";
            return $"{OutputTechnology} · {chroma} {BitsPerColorChannel} bpc · {hdr} · {ppi}".Trim(' ', '·');
        }
    }

    public OledPanelType SelectedPanelType
    {
        get => _selectedPanelType;
        set
        {
            if (_selectedPanelType != value)
            {
                _selectedPanelType = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedPanelDisplayName));
                OnPropertyChanged(nameof(SelectedPanelDescription));
            }
        }
    }

    public DisplayFontSettings AppliedSettings
    {
        get => _appliedSettings;
        set
        {
            if (!ReferenceEquals(_appliedSettings, value))
            {
                _appliedSettings = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsDirty));
            }
        }
    }

    public DisplayFontSettings DraftSettings
    {
        get => _draftSettings;
        set
        {
            if (!ReferenceEquals(_draftSettings, value))
            {
                if (_draftSettings is not null)
                {
                    _draftSettings.PropertyChanged -= DraftSettings_PropertyChanged;
                }
                _draftSettings = value;
                if (_draftSettings is not null)
                {
                    _draftSettings.PropertyChanged += DraftSettings_PropertyChanged;
                }
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsDirty));
            }
        }
    }

    public bool IsDirty => !_draftSettings.Equals(_appliedSettings);

    public string ResolutionSummary => RefreshRate > 0
        ? $"{Width}×{Height} @ {RefreshRate} Hz · {ScalePercent}%"
        : $"{Width}×{Height} · {ScalePercent}%";

    public string SelectedPanelDisplayName => SelectedPanelType.ToDisplayName();
    public string SelectedPanelDescription => SelectedPanelType.ToShortSubpixelDescription();
    public bool IsAutoDetectedOled =>
        HasEdidOledSignature ||
        DetectedPanelType is OledPanelType.QdOled or OledPanelType.Woled or OledPanelType.HighPpiOled or OledPanelType.StripeOled;

    public MonitorInfoModel()
    {
        _draftSettings.PropertyChanged += DraftSettings_PropertyChanged;
    }

    private void DraftSettings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(IsDirty));
        DraftChanged?.Invoke(this, EventArgs.Empty);
    }

    public void NotifyDraftComparisonChanged() => OnPropertyChanged(nameof(IsDirty));

    public event EventHandler? DraftChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
