using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace OledLens.Models;

/// <summary>
/// Global GDI font smoothing settings stored under HKCU\Control Panel\Desktop and applied via SystemParametersInfo.
/// </summary>
public sealed class GlobalFontSmoothingSettings : INotifyPropertyChanged, IEquatable<GlobalFontSmoothingSettings>
{
    private bool _fontSmoothingEnabled = true;
    private int _fontSmoothingType = 2;
    private int _fontSmoothingOrientation = 1;
    private int _fontSmoothingGamma = 1400;

    /// <summary>True = "2" in Registry (enabled), False = "0" (disabled).</summary>
    public bool FontSmoothingEnabled
    {
        get => _fontSmoothingEnabled;
        set
        {
            if (_fontSmoothingEnabled != value)
            {
                _fontSmoothingEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsClearTypeMode));
            }
        }
    }

    /// <summary>1 = Standard Grayscale AA, 2 = ClearType.</summary>
    public int FontSmoothingType
    {
        get => _fontSmoothingType;
        set
        {
            int clamped = value == 1 ? 1 : 2;
            if (_fontSmoothingType != clamped)
            {
                _fontSmoothingType = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FontSmoothingTypeLabel));
                OnPropertyChanged(nameof(IsClearTypeMode));
            }
        }
    }

    /// <summary>0 = BGR, 1 = RGB.</summary>
    public int FontSmoothingOrientation
    {
        get => _fontSmoothingOrientation;
        set
        {
            int clamped = value == 0 ? 0 : 1;
            if (_fontSmoothingOrientation != clamped)
            {
                _fontSmoothingOrientation = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FontSmoothingOrientationLabel));
            }
        }
    }

    /// <summary>1000..2200 GDI ClearType contrast/gamma.</summary>
    public int FontSmoothingGamma
    {
        get => _fontSmoothingGamma;
        set
        {
            int clamped = Math.Clamp(value, 1000, 2200);
            if (_fontSmoothingGamma != clamped)
            {
                _fontSmoothingGamma = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FontSmoothingGammaFormatted));
            }
        }
    }

    [JsonIgnore]
    public bool IsClearTypeMode => FontSmoothingEnabled && FontSmoothingType == 2;

    [JsonIgnore]
    public string FontSmoothingTypeLabel => FontSmoothingType == 1 ? "Standard Grayscale (1)" : "ClearType (2)";

    [JsonIgnore]
    public string FontSmoothingOrientationLabel => FontSmoothingOrientation == 0 ? "BGR (0)" : "RGB (1)";

    [JsonIgnore]
    public string FontSmoothingGammaFormatted => $"{FontSmoothingGamma / 1000.0:0.00}";

    public GlobalFontSmoothingSettings ValidateAndClamp() => new()
    {
        FontSmoothingEnabled = FontSmoothingEnabled,
        FontSmoothingType = FontSmoothingType == 1 ? 1 : 2,
        FontSmoothingOrientation = FontSmoothingOrientation == 0 ? 0 : 1,
        FontSmoothingGamma = Math.Clamp(FontSmoothingGamma, 1000, 2200)
    };

    public GlobalFontSmoothingSettings Clone() => new()
    {
        _fontSmoothingEnabled = _fontSmoothingEnabled,
        _fontSmoothingType = _fontSmoothingType,
        _fontSmoothingOrientation = _fontSmoothingOrientation,
        _fontSmoothingGamma = _fontSmoothingGamma
    };

    public void CopyFrom(GlobalFontSmoothingSettings source)
    {
        ArgumentNullException.ThrowIfNull(source);
        FontSmoothingEnabled = source.FontSmoothingEnabled;
        FontSmoothingType = source.FontSmoothingType;
        FontSmoothingOrientation = source.FontSmoothingOrientation;
        FontSmoothingGamma = source.FontSmoothingGamma;
    }

    public static GlobalFontSmoothingSettings WindowsDefault() => new()
    {
        FontSmoothingEnabled = true,
        FontSmoothingType = 2,
        FontSmoothingOrientation = 1,
        FontSmoothingGamma = 1400
    };

    public bool Equals(GlobalFontSmoothingSettings? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return FontSmoothingEnabled == other.FontSmoothingEnabled
            && FontSmoothingType == other.FontSmoothingType
            && FontSmoothingOrientation == other.FontSmoothingOrientation
            && FontSmoothingGamma == other.FontSmoothingGamma;
    }

    public override bool Equals(object? obj) => Equals(obj as GlobalFontSmoothingSettings);

    public override int GetHashCode() => HashCode.Combine(
        FontSmoothingEnabled,
        FontSmoothingType,
        FontSmoothingOrientation,
        FontSmoothingGamma);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
