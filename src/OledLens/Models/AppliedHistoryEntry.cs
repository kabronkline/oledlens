using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OledLens.Models;

/// <summary>
/// Represents a configuration state applied during the current interactive session so the user
/// can compare, undo, or jump back between previously applied settings.
/// </summary>
public sealed class AppliedHistoryEntry : INotifyPropertyChanged
{
    private bool _isCurrent;

    public required int Index { get; init; }
    public required string Label { get; init; }
    public required DateTime AppliedLocalTime { get; init; }
    public required string Summary { get; init; }
    public required Dictionary<string, DisplayFontSettings> DisplaySettingsByKey { get; init; }
    public required GlobalFontSmoothingSettings GlobalSettings { get; init; }

    public string TimeFormatted => AppliedLocalTime.ToString("HH:mm:ss");

    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent != value)
            {
                _isCurrent = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
