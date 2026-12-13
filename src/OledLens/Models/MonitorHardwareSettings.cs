using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OledLens.Models;

/// <summary>
/// Hardware monitor settings controlled over DDC/CI (dxva2.dll VCP codes 0x10, 0x12, 0x87, 0x16/18/1A).
/// </summary>
public sealed class MonitorHardwareSettings : INotifyPropertyChanged, IEquatable<MonitorHardwareSettings>
{
    private bool _isSupported;
    private int _brightness = 100;
    private int _brightnessMax = 100;
    private int _contrast = 70;
    private int _contrastMax = 100;
    private int _sharpness = 50;
    private int _sharpnessMax = 100;
    private int _redGain = 50;
    private int _greenGain = 50;
    private int _blueGain = 50;

    public bool IsSupported
    {
        get => _isSupported;
        set { if (_isSupported != value) { _isSupported = value; OnPropertyChanged(); } }
    }

    public int Brightness
    {
        get => _brightness;
        set
        {
            int clamped = Math.Clamp(value, 0, Math.Max(1, _brightnessMax));
            if (_brightness != clamped)
            {
                _brightness = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Summary));
            }
        }
    }

    public int BrightnessMax
    {
        get => _brightnessMax;
        set { if (_brightnessMax != value) { _brightnessMax = Math.Max(1, value); OnPropertyChanged(); } }
    }

    public int Contrast
    {
        get => _contrast;
        set
        {
            int clamped = Math.Clamp(value, 0, Math.Max(1, _contrastMax));
            if (_contrast != clamped)
            {
                _contrast = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Summary));
            }
        }
    }

    public int ContrastMax
    {
        get => _contrastMax;
        set { if (_contrastMax != value) { _contrastMax = Math.Max(1, value); OnPropertyChanged(); } }
    }

    public int Sharpness
    {
        get => _sharpness;
        set
        {
            int clamped = Math.Clamp(value, 0, Math.Max(1, _sharpnessMax));
            if (_sharpness != clamped)
            {
                _sharpness = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Summary));
            }
        }
    }

    public int SharpnessMax
    {
        get => _sharpnessMax;
        set { if (_sharpnessMax != value) { _sharpnessMax = Math.Max(1, value); OnPropertyChanged(); } }
    }

    public int RedGain
    {
        get => _redGain;
        set { int c = Math.Clamp(value, 0, 100); if (_redGain != c) { _redGain = c; OnPropertyChanged(); } }
    }

    public int GreenGain
    {
        get => _greenGain;
        set { int c = Math.Clamp(value, 0, 100); if (_greenGain != c) { _greenGain = c; OnPropertyChanged(); } }
    }

    public int BlueGain
    {
        get => _blueGain;
        set { int c = Math.Clamp(value, 0, 100); if (_blueGain != c) { _blueGain = c; OnPropertyChanged(); } }
    }

    public string Summary => IsSupported
        ? $"Bright {Brightness} · Contrast {Contrast} · Sharp {Sharpness}"
        : "DDC/CI unavailable";

    public MonitorHardwareSettings Clone() => new()
    {
        _isSupported = _isSupported,
        _brightness = _brightness,
        _brightnessMax = _brightnessMax,
        _contrast = _contrast,
        _contrastMax = _contrastMax,
        _sharpness = _sharpness,
        _sharpnessMax = _sharpnessMax,
        _redGain = _redGain,
        _greenGain = _greenGain,
        _blueGain = _blueGain
    };

    public void CopyFrom(MonitorHardwareSettings source)
    {
        ArgumentNullException.ThrowIfNull(source);
        IsSupported = source.IsSupported;
        BrightnessMax = source.BrightnessMax;
        ContrastMax = source.ContrastMax;
        SharpnessMax = source.SharpnessMax;
        Brightness = source.Brightness;
        Contrast = source.Contrast;
        Sharpness = source.Sharpness;
        RedGain = source.RedGain;
        GreenGain = source.GreenGain;
        BlueGain = source.BlueGain;
    }

    public bool Equals(MonitorHardwareSettings? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return IsSupported == other.IsSupported
            && Brightness == other.Brightness
            && Contrast == other.Contrast
            && Sharpness == other.Sharpness
            && RedGain == other.RedGain
            && GreenGain == other.GreenGain
            && BlueGain == other.BlueGain;
    }

    public override bool Equals(object? obj) => Equals(obj as MonitorHardwareSettings);

    public override int GetHashCode() => HashCode.Combine(IsSupported, Brightness, Contrast, Sharpness, RedGain, GreenGain, BlueGain);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
