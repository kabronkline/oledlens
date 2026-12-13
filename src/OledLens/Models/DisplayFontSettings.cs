using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace OledLens.Models;

/// <summary>
/// Per-display DirectWrite / Avalon.Graphics font rendering parameters stored under
/// HKCU\SOFTWARE\Microsoft\Avalon.Graphics\&lt;DISPLAY#&gt;.
/// </summary>
public sealed class DisplayFontSettings : INotifyPropertyChanged, IEquatable<DisplayFontSettings>
{
    private int _pixelStructure = 1;
    private int _clearTypeLevel = 100;
    private int _lastNonZeroClearTypeLevel = 100;
    private int _gammaLevel = 1800;
    private int _enhancedContrastLevel = 50;
    private int _grayscaleEnhancedContrastLevel = 100;
    private int _textContrastLevel = 1;

    /// <summary>0 = Flat / Grayscale, 1 = RGB, 2 = BGR.</summary>
    public int PixelStructure
    {
        get => _pixelStructure;
        set
        {
            int clamped = Math.Clamp(value, 0, 2);
            if (_pixelStructure != clamped)
            {
                bool wasFlat = _pixelStructure == 0;
                _pixelStructure = clamped;
                if (wasFlat && clamped != 0 && _clearTypeLevel == 0)
                {
                    _clearTypeLevel = _lastNonZeroClearTypeLevel;
                    OnPropertyChanged(nameof(ClearTypeLevel));
                }
                OnPropertyChanged();
                OnPropertyChanged(nameof(PixelStructureLabel));
                OnPropertyChanged(nameof(IsSubpixelMode));
                OnPropertyChanged(nameof(EffectiveModeSummary));
            }
        }
    }

    /// <summary>0..100 ClearType subpixel intensity.</summary>
    public int ClearTypeLevel
    {
        get => _clearTypeLevel;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (clamped > 0)
            {
                _lastNonZeroClearTypeLevel = clamped;
            }
            if (_clearTypeLevel != clamped)
            {
                _clearTypeLevel = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(EffectiveModeSummary));
            }
        }
    }

    /// <summary>1000..2200 representing 1.00..2.20 gamma.</summary>
    public int GammaLevel
    {
        get => _gammaLevel;
        set
        {
            int clamped = Math.Clamp(value, 1000, 2200);
            if (_gammaLevel != clamped)
            {
                _gammaLevel = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GammaFormatted));
            }
        }
    }

    /// <summary>0..400 representing 0.00..4.00 enhanced contrast for ClearType text.</summary>
    public int EnhancedContrastLevel
    {
        get => _enhancedContrastLevel;
        set
        {
            int clamped = Math.Clamp(value, 0, 400);
            if (_enhancedContrastLevel != clamped)
            {
                _enhancedContrastLevel = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(EnhancedContrastFormatted));
            }
        }
    }

    /// <summary>0..400 representing 0.00..4.00 enhanced contrast for grayscale text.</summary>
    public int GrayscaleEnhancedContrastLevel
    {
        get => _grayscaleEnhancedContrastLevel;
        set
        {
            int clamped = Math.Clamp(value, 0, 400);
            if (_grayscaleEnhancedContrastLevel != clamped)
            {
                _grayscaleEnhancedContrastLevel = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GrayscaleEnhancedContrastFormatted));
            }
        }
    }

    /// <summary>0..6 ClearType tuner contrast step.</summary>
    public int TextContrastLevel
    {
        get => _textContrastLevel;
        set
        {
            int clamped = Math.Clamp(value, 0, 6);
            if (_textContrastLevel != clamped)
            {
                _textContrastLevel = clamped;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Tracks whether this display's HKCU registry key originally existed. Excluded from value equality.
    /// </summary>
    public bool KeyExistedInRegistry { get; set; }

    /// <summary>
    /// Tracks which individual value names existed in HKCU (for faithful delete-on-restore). Excluded from value equality.
    /// </summary>
    public HashSet<string> PresentHkcuValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records the effective source ("HKCU", "HKLM", or "Default") of each parameter. Excluded from serialization/equality.
    /// </summary>
    [JsonIgnore]
    public Dictionary<string, string> ValueSources { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public string PixelStructureLabel => PixelStructure switch
    {
        0 => "Flat (Grayscale)",
        1 => "RGB",
        2 => "BGR",
        _ => "Unknown"
    };

    [JsonIgnore]
    public bool IsSubpixelMode => PixelStructure != 0;

    [JsonIgnore]
    public string EffectiveModeSummary
    {
        get
        {
            if (PixelStructure == 0 && ClearTypeLevel == 0)
            {
                return "Grayscale AA (Chrome, WPF, Direct2D)";
            }
            if (PixelStructure == 0 && ClearTypeLevel > 0)
            {
                return "Mixed: Grayscale in Chrome/WPF · RGB Fringing in Direct2D ClearType!";
            }
            if (ClearTypeLevel == 0)
            {
                return "Grayscale in Direct2D/WPF · ClearType in Chrome/Edge";
            }
            string order = PixelStructure == 2 ? "BGR" : "RGB";
            return ClearTypeLevel < 100
                ? $"{order} {ClearTypeLevel}% (WPF/Firefox) · 100% in Chrome/Edge"
                : $"{order} ClearType (100%)";
        }
    }

    [JsonIgnore]
    public string GammaFormatted => $"{GammaLevel / 1000.0:0.00}";

    [JsonIgnore]
    public string EnhancedContrastFormatted => $"{EnhancedContrastLevel / 100.0:0.00}";

    [JsonIgnore]
    public string GrayscaleEnhancedContrastFormatted => $"{GrayscaleEnhancedContrastLevel / 100.0:0.00}";

    public DisplayFontSettings ValidateAndClamp() => new()
    {
        PixelStructure = Math.Clamp(PixelStructure, 0, 2),
        ClearTypeLevel = Math.Clamp(ClearTypeLevel, 0, 100),
        GammaLevel = Math.Clamp(GammaLevel, 1000, 2200),
        EnhancedContrastLevel = Math.Clamp(EnhancedContrastLevel, 0, 400),
        GrayscaleEnhancedContrastLevel = Math.Clamp(GrayscaleEnhancedContrastLevel, 0, 400),
        TextContrastLevel = Math.Clamp(TextContrastLevel, 0, 6),
        KeyExistedInRegistry = KeyExistedInRegistry,
        PresentHkcuValues = new HashSet<string>(PresentHkcuValues, StringComparer.OrdinalIgnoreCase),
        ValueSources = new Dictionary<string, string>(ValueSources, StringComparer.OrdinalIgnoreCase)
    };

    public DisplayFontSettings Clone() => new()
    {
        _pixelStructure = _pixelStructure,
        _clearTypeLevel = _clearTypeLevel,
        _lastNonZeroClearTypeLevel = _lastNonZeroClearTypeLevel,
        _gammaLevel = _gammaLevel,
        _enhancedContrastLevel = _enhancedContrastLevel,
        _grayscaleEnhancedContrastLevel = _grayscaleEnhancedContrastLevel,
        _textContrastLevel = _textContrastLevel,
        KeyExistedInRegistry = KeyExistedInRegistry,
        PresentHkcuValues = new HashSet<string>(PresentHkcuValues, StringComparer.OrdinalIgnoreCase),
        ValueSources = new Dictionary<string, string>(ValueSources, StringComparer.OrdinalIgnoreCase)
    };

    public void CopyFrom(DisplayFontSettings source)
    {
        ArgumentNullException.ThrowIfNull(source);
        PixelStructure = source.PixelStructure;
        ClearTypeLevel = source.ClearTypeLevel;
        GammaLevel = source.GammaLevel;
        EnhancedContrastLevel = source.EnhancedContrastLevel;
        GrayscaleEnhancedContrastLevel = source.GrayscaleEnhancedContrastLevel;
        TextContrastLevel = source.TextContrastLevel;
        KeyExistedInRegistry = source.KeyExistedInRegistry;
        PresentHkcuValues = new HashSet<string>(source.PresentHkcuValues, StringComparer.OrdinalIgnoreCase);
        ValueSources = new Dictionary<string, string>(source.ValueSources, StringComparer.OrdinalIgnoreCase);
    }

    public static DisplayFontSettings WindowsDefault() => new()
    {
        PixelStructure = 1,
        ClearTypeLevel = 100,
        GammaLevel = 1800,
        EnhancedContrastLevel = 50,
        GrayscaleEnhancedContrastLevel = 100,
        TextContrastLevel = 1
    };

    public bool Equals(DisplayFontSettings? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return PixelStructure == other.PixelStructure
            && ClearTypeLevel == other.ClearTypeLevel
            && GammaLevel == other.GammaLevel
            && EnhancedContrastLevel == other.EnhancedContrastLevel
            && GrayscaleEnhancedContrastLevel == other.GrayscaleEnhancedContrastLevel
            && TextContrastLevel == other.TextContrastLevel;
    }

    public override bool Equals(object? obj) => Equals(obj as DisplayFontSettings);

    public override int GetHashCode() => HashCode.Combine(
        PixelStructure,
        ClearTypeLevel,
        GammaLevel,
        EnhancedContrastLevel,
        GrayscaleEnhancedContrastLevel,
        TextContrastLevel);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
