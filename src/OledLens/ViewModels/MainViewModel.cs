using System.Collections.ObjectModel;
using System.ComponentModel;
using OledLens.Models;
using OledLens.Services;

namespace OledLens.ViewModels;

public enum AppMode
{
    Wizard = 0,
    Advanced = 1
}

public enum AppSection
{
    Tuner = 0,
    Calibration = 1,
    TestBench = 2,
    Backups = 3,
    CameraOptimizer = 4
}

public sealed class CalibrationCandidate : ObservableObject
{
    private bool _isSelected;

    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public required DisplayFontSettings Settings { get; init; }
    public PreviewThemeMode PreviewTheme { get; init; } = PreviewThemeMode.SplitDarkLight;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed record PanelTypeOption(OledPanelType Value, string DisplayName);
public sealed record TargetRendererOption(PreviewTargetRenderer Value, string DisplayName);
public sealed record DWriteModeOption(PreviewDWriteMode Value, string DisplayName);
public sealed record LoupeModeOption(SubpixelLoupeMode Value, string DisplayName);

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly IFontRegistryService _registryService;
    private readonly MonitorService _monitorService;
    private readonly BackupService _backupService;
    private readonly Action? _launchInspectWindow;
    private readonly Func<bool>? _isInspectWindowOpen;
    private readonly Action? _closeInspectWindow;
    private readonly bool _autoStartCameraServer;
    private bool _isSyncingGdi;
    private int _applyCounter;

    private AppMode _currentMode = AppMode.Wizard;
    private AppSection _currentSection = AppSection.Tuner;
    private MonitorInfoModel? _selectedMonitor;
    private GlobalFontSmoothingSettings _globalAppliedSettings;
    private GlobalFontSmoothingSettings _globalDraftSettings;
    private SettingsBackup? _originalBackup;
    private string _newBackupName = string.Empty;
    private string _statusMessage = "Adjust sliders or load a starting preset, then click Apply to Windows to test.";
    private bool _isStatusError;
    private bool _showGlobalSettings;
    private bool _showAppliedComparison;
    private bool _keepOnTop;
    private bool _autoOpenInspectWindowOnApply = false;
    private bool _syncGdiWithDirectWrite;
    private string _previewFontFamily = "Segoe UI";
    private double _previewFontSize = 14.0;
    private PreviewThemeMode _previewTheme = PreviewThemeMode.DarkCharcoal;
    private PreviewRenderMode _testBenchRenderMode = PreviewRenderMode.FringingStress;
    private PreviewTargetRenderer _previewTargetRenderer = PreviewTargetRenderer.AutoPerApp;
    private PreviewDWriteMode _previewDWriteMode = PreviewDWriteMode.NaturalSymmetric;
    private SubpixelLoupeMode _previewLoupeMode = SubpixelLoupeMode.WoledRgwb;
    private string _customSampleText =
        "The quick brown fox jumps over the lazy dog. 0123456789\n" +
        "Subpixel fringing check: Il1| O0Q eacgmrw [{()}] => != ===\n" +
        "Small 11px UI labels, crisp stems, and clean dark-mode contrast.";

    // Calibration wizard state
    private int _calibrationStepIndex;
    private int _chosenPixelStructure;
    private int _chosenClearTypeLevel;
    private int _chosenContrast = 150;
    private int _chosenGamma = 1800;

    public DirectWritePreviewRenderer PreviewRenderer { get; }
    public CameraOptimizerViewModel CameraOptimizer { get; }

    public ObservableCollection<MonitorInfoModel> Monitors { get; } = [];
    public ObservableCollection<OledPreset> Presets { get; } = [];
    public ObservableCollection<SettingsBackup> Backups { get; } = [];
    public ObservableCollection<RegistryInspectorEntry> RegistryEntries { get; } = [];
    public ObservableCollection<CalibrationCandidate> CalibrationCandidates { get; } = [];
    public ObservableCollection<AppliedHistoryEntry> AppliedHistory { get; } = [];

    public IReadOnlyList<string> AvailableFonts { get; } =
    [
        "Segoe UI",
        "Segoe UI Variable Text",
        "Cascadia Mono",
        "Consolas",
        "Calibri",
        "Arial"
    ];

    public IReadOnlyList<PanelTypeOption> PanelTypeOptions { get; } =
        OledPanelTypeExtensions.AllTypes
            .Select(t => new PanelTypeOption(t, t.ToDisplayName()))
            .ToList();

    public IReadOnlyList<TargetRendererOption> TargetRendererOptions { get; } =
    [
        new(PreviewTargetRenderer.AutoPerApp, "Auto (Current Setting)"),
        new(PreviewTargetRenderer.ChromiumSkia, "Chrome / Edge / VS Code (Skia)"),
        new(PreviewTargetRenderer.Direct2DClearType, "Direct2D (ClearType Mode)"),
        new(PreviewTargetRenderer.Direct2DGrayscale, "Direct2D (Grayscale Mode)"),
        new(PreviewTargetRenderer.WinUiXaml, "WinUI 3 / Settings (Always Gray)")
    ];

    public IReadOnlyList<DWriteModeOption> DWriteModeOptions { get; } =
    [
        new(PreviewDWriteMode.NaturalSymmetric, "NaturalSymmetric (WPF/Default)"),
        new(PreviewDWriteMode.Natural, "Natural"),
        new(PreviewDWriteMode.GdiNatural, "GDI Natural"),
        new(PreviewDWriteMode.GdiClassic, "GDI Classic (Crisp Stems)")
    ];

    public IReadOnlyList<LoupeModeOption> LoupeModeOptions { get; } =
    [
        new(SubpixelLoupeMode.FlatPixels, "Pixel Grid (Exact RGB)"),
        new(SubpixelLoupeMode.WoledRgwb, "WOLED RGWB Subpixels"),
        new(SubpixelLoupeMode.WoledRwbg, "WOLED RWBG Subpixels"),
        new(SubpixelLoupeMode.QdOledTriangle, "QD-OLED Triangular Subpixels"),
        new(SubpixelLoupeMode.RgbStripe, "RGB Stripe Subpixels"),
        new(SubpixelLoupeMode.BgrStripe, "BGR Stripe Subpixels")
    ];

    public AppMode CurrentMode
    {
        get => _currentMode;
        set
        {
            if (SetProperty(ref _currentMode, value))
            {
                OnPropertyChanged(nameof(IsWizardMode));
                OnPropertyChanged(nameof(IsAdvancedMode));
            }
        }
    }

    public bool IsWizardMode => CurrentMode == AppMode.Wizard;
    public bool IsAdvancedMode => CurrentMode == AppMode.Advanced;

    public AppSection CurrentSection
    {
        get => _currentSection;
        set
        {
            if (SetProperty(ref _currentSection, value))
            {
                if (value == AppSection.Backups)
                {
                    RefreshRegistryEntries();
                }
            }
        }
    }

    public MonitorInfoModel? SelectedMonitor
    {
        get => _selectedMonitor;
        set
        {
            if (SetProperty(ref _selectedMonitor, value))
            {
                OnPropertyChanged(nameof(ActivePreviewSettings));
                OnPropertyChanged(nameof(RecommendedPreset));
                OnPropertyChanged(nameof(HasUnsavedChanges));
                OnPropertyChanged(nameof(HasChromaSubsamplingWarning));
                OnPropertyChanged(nameof(HasHdrWarning));
                OnPropertyChanged(nameof(HasHklmFallbackWarning));
                UpdateDefaultLoupeForMonitor();
                RaiseAllCommandStates();
                _ = CameraOptimizer.OnMonitorChangedAsync();
            }
        }
    }

    public GlobalFontSmoothingSettings GlobalAppliedSettings
    {
        get => _globalAppliedSettings;
        private set
        {
            if (SetProperty(ref _globalAppliedSettings, value))
            {
                OnPropertyChanged(nameof(IsGlobalDirty));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public GlobalFontSmoothingSettings GlobalDraftSettings
    {
        get => _globalDraftSettings;
        private set
        {
            _globalDraftSettings.PropertyChanged -= GlobalDraft_PropertyChanged;
            if (SetProperty(ref _globalDraftSettings, value))
            {
                _globalDraftSettings.PropertyChanged += GlobalDraft_PropertyChanged;
                OnPropertyChanged(nameof(IsGlobalDirty));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public DisplayFontSettings ActivePreviewSettings
    {
        get
        {
            if (SelectedMonitor is null)
            {
                return DisplayFontSettings.WindowsDefault();
            }
            return ShowAppliedComparison
                ? SelectedMonitor.AppliedSettings
                : SelectedMonitor.DraftSettings;
        }
    }

    public OledPreset? RecommendedPreset =>
        SelectedMonitor is null ? null : OledPanelDatabase.GetRecommendedPreset(SelectedMonitor.SelectedPanelType, SelectedMonitor.IsHdrEnabled);

    public bool HasMultipleDisplaysWarning => Monitors.Count > 1;
    public string MultiDisplayBrowserNote
    {
        get
        {
            MonitorInfoModel? primary = Monitors.FirstOrDefault(m => m.IsPrimary) ?? Monitors.FirstOrDefault();
            return primary is null
                ? string.Empty
                : $"Multi-monitor note: Chrome, Edge, Electron (VS Code), and Firefox only read your PRIMARY display ({primary.DisplayKey}: {primary.FriendlyName}) on every monitor.";
        }
    }
    public bool HasChromaSubsamplingWarning => SelectedMonitor?.IsChromaSubsampled == true;
    public bool HasHdrWarning => SelectedMonitor?.IsHdrEnabled == true;
    public bool HasHklmFallbackWarning => SelectedMonitor?.HasHklmFallbackValues == true;

    public PreviewTargetRenderer PreviewTargetRenderer
    {
        get => _previewTargetRenderer;
        set => SetProperty(ref _previewTargetRenderer, value);
    }

    public PreviewDWriteMode PreviewDWriteMode
    {
        get => _previewDWriteMode;
        set => SetProperty(ref _previewDWriteMode, value);
    }

    public SubpixelLoupeMode PreviewLoupeMode
    {
        get => _previewLoupeMode;
        set => SetProperty(ref _previewLoupeMode, value);
    }

    public SettingsBackup? OriginalBackup
    {
        get => _originalBackup;
        private set => SetProperty(ref _originalBackup, value);
    }

    public string NewBackupName
    {
        get => _newBackupName;
        set => SetProperty(ref _newBackupName, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool IsStatusError
    {
        get => _isStatusError;
        private set => SetProperty(ref _isStatusError, value);
    }

    public bool ShowGlobalSettings
    {
        get => _showGlobalSettings;
        set => SetProperty(ref _showGlobalSettings, value);
    }

    public bool ShowAppliedComparison
    {
        get => _showAppliedComparison;
        set
        {
            if (SetProperty(ref _showAppliedComparison, value))
            {
                OnPropertyChanged(nameof(ActivePreviewSettings));
            }
        }
    }

    public bool KeepOnTop
    {
        get => _keepOnTop;
        set => SetProperty(ref _keepOnTop, value);
    }

    public bool AutoOpenInspectWindowOnApply
    {
        get => _autoOpenInspectWindowOnApply;
        set => SetProperty(ref _autoOpenInspectWindowOnApply, value);
    }

    public bool SyncGdiWithDirectWrite
    {
        get => _syncGdiWithDirectWrite;
        set
        {
            if (SetProperty(ref _syncGdiWithDirectWrite, value) && value)
            {
                SyncGdiFromSelectedMonitor();
            }
        }
    }

    public string PreviewFontFamily
    {
        get => _previewFontFamily;
        set => SetProperty(ref _previewFontFamily, value);
    }

    public double PreviewFontSize
    {
        get => _previewFontSize;
        set => SetProperty(ref _previewFontSize, Math.Clamp(value, 10.0, 22.0));
    }

    public PreviewThemeMode PreviewTheme
    {
        get => _previewTheme;
        set => SetProperty(ref _previewTheme, value);
    }

    public PreviewRenderMode TestBenchRenderMode
    {
        get => _testBenchRenderMode;
        set => SetProperty(ref _testBenchRenderMode, value);
    }

    public string CustomSampleText
    {
        get => _customSampleText;
        set => SetProperty(ref _customSampleText, value);
    }

    public bool IsGlobalDirty => !_globalDraftSettings.Equals(_globalAppliedSettings);

    public bool HasUnsavedChanges => IsGlobalDirty || Monitors.Any(m => m.IsDirty);

    // Calibration wizard properties
    public int CalibrationStepIndex
    {
        get => _calibrationStepIndex;
        private set
        {
            if (SetProperty(ref _calibrationStepIndex, value))
            {
                OnPropertyChanged(nameof(CalibrationStepTitle));
                OnPropertyChanged(nameof(CalibrationStepDescription));
                OnPropertyChanged(nameof(CalibrationStepProgress));
                OnPropertyChanged(nameof(IsCalibrationSummaryStep));
                OnPropertyChanged(nameof(CanGoBackCalibration));
                OnPropertyChanged(nameof(CanGoNextCalibration));
                BuildCalibrationCandidates();
                RaiseAllCommandStates();
            }
        }
    }

    public string CalibrationStepProgress => $"Step {CalibrationStepIndex + 1} of 5";
    public bool IsCalibrationSummaryStep => CalibrationStepIndex == 4;
    public bool CanGoBackCalibration => CalibrationStepIndex > 0;
    public bool CanGoNextCalibration => CalibrationStepIndex < 4;

    public string CalibrationStepTitle => CalibrationStepIndex switch
    {
        0 => "1. Subpixel Fringing Check (Flat vs RGB vs BGR)",
        1 => "2. ClearType Intensity (WPF & Firefox; Chrome ignores)",
        2 => "3. Dark-on-Light Weight (Enhanced Contrast — Light Mode Only)",
        3 => "4. Light-on-Dark Weight & Halation (Gamma — Affects Both Polarities)",
        _ => "5. Review Your Calibrated OLED Profile"
    };

    public string CalibrationStepDescription => CalibrationStepIndex switch
    {
        0 => "Inspect both dark and light halves. Choose the card with zero cyan/red or green/magenta color fringes on thin vertical stems.",
        1 => "Compare pure grayscale (0%) against 45% or 100% ClearType. Note: Chromium/VS Code ignore 45% and render 100% unless PixelStructure is Flat.",
        2 => "Direct2D suppresses Enhanced Contrast on white-on-black text (>= #C0C0C0), so this step tunes dark-on-light stroke weight only.",
        3 => "Gamma is the ONLY stroke-weight control for light text on dark OLED backgrounds. Lower gamma cuts dark-mode halation while strengthening dark-on-light strokes.",
        _ => "Your visual choices are combined below (keeping EC == GEC so Chrome, WPF, and Direct2D stay consistent)."
    };

    public DisplayFontSettings CalibrationResultSettings => new()
    {
        PixelStructure = _chosenPixelStructure,
        ClearTypeLevel = _chosenPixelStructure == 0 ? 0 : _chosenClearTypeLevel,
        GammaLevel = _chosenGamma,
        EnhancedContrastLevel = _chosenContrast,
        GrayscaleEnhancedContrastLevel = _chosenContrast,
        TextContrastLevel = 1
    };

    // Commands
    public RelayCommand RefreshMonitorsCommand { get; }
    public RelayCommand ApplyPresetCommand { get; }
    public RelayCommand ApplyRecommendedPresetCommand { get; }
    public RelayCommand ApplySelectedDisplayCommand { get; }
    public RelayCommand ApplyAllCommand { get; }
    public RelayCommand ApplyToWindowsCommand { get; }
    public RelayCommand UndoLastApplyCommand { get; }
    public RelayCommand ReapplyHistoryEntryCommand { get; }
    public RelayCommand OpenInspectWindowCommand { get; }
    public RelayCommand RevertDraftCommand { get; }
    public RelayCommand ClearHkcuOverridesCommand { get; }
    public RelayCommand SaveBackupCommand { get; }
    public RelayCommand RestoreBackupCommand { get; }
    public RelayCommand RestoreOriginalCommand { get; }
    public RelayCommand DeleteBackupCommand { get; }
    public RelayCommand SelectCalibrationCandidateCommand { get; }
    public RelayCommand NextCalibrationStepCommand { get; }
    public RelayCommand PreviousCalibrationStepCommand { get; }
    public RelayCommand ApplyCalibrationToSelectedCommand { get; }
    public RelayCommand LoadCalibrationIntoDraftCommand { get; }
    public RelayCommand ResetCalibrationCommand { get; }

    public MainViewModel()
        : this(new FontRegistryService(), new BackupService(), new DirectWritePreviewRenderer(), CreateDefaultInspectLauncher(), new DdcCiMonitorService(), new UsbIphoneImporter(), autoStartCameraServer: true)
    {
    }

    private static (Action Launch, Func<bool> IsOpen, Action Close) CreateDefaultInspectLauncher()
    {
        var launcher = new InspectWindowLauncher();
        return (launcher.LaunchOrRefresh, () => launcher.IsOpen, launcher.CloseExisting);
    }

    public MainViewModel(
        IFontRegistryService registryService,
        BackupService backupService,
        DirectWritePreviewRenderer previewRenderer,
        (Action Launch, Func<bool> IsOpen, Action Close)? inspectCallbacks = null,
        IDdcCiMonitorService? ddcService = null,
        IUsbIphoneImporter? usbImporter = null,
        bool autoStartCameraServer = false)
    {
        _registryService = registryService;
        _monitorService = new MonitorService(registryService);
        _backupService = backupService;
        _autoStartCameraServer = autoStartCameraServer;
        PreviewRenderer = previewRenderer;
        _launchInspectWindow = inspectCallbacks?.Launch;
        _isInspectWindowOpen = inspectCallbacks?.IsOpen;
        _closeInspectWindow = inspectCallbacks?.Close;

        _globalAppliedSettings = GlobalFontSmoothingSettings.WindowsDefault();
        _globalDraftSettings = GlobalFontSmoothingSettings.WindowsDefault();
        _globalDraftSettings.PropertyChanged += GlobalDraft_PropertyChanged;

        CameraOptimizer = new CameraOptimizerViewModel(
            this,
            _registryService,
            ddcService ?? new DdcCiMonitorService(),
            usbImporter ?? new UsbIphoneImporter());

        foreach (OledPreset preset in OledPanelDatabase.GetPresets())
        {
            Presets.Add(preset);
        }

        RefreshMonitorsCommand = new RelayCommand(() => _ = InitializeAsync(preserveDrafts: false));
        ApplyPresetCommand = new RelayCommand(p => { if (p is OledPreset preset) ApplyPreset(preset); });
        ApplyRecommendedPresetCommand = new RelayCommand(() => { if (RecommendedPreset is not null) ApplyPreset(RecommendedPreset); }, () => RecommendedPreset is not null);
        ApplySelectedDisplayCommand = new RelayCommand(ApplySelectedDisplay, () => SelectedMonitor is not null && SelectedMonitor.IsDirty);
        ApplyAllCommand = new RelayCommand(ApplyToWindows, () => HasUnsavedChanges);
        ApplyToWindowsCommand = new RelayCommand(ApplyToWindows, () => HasUnsavedChanges);
        UndoLastApplyCommand = new RelayCommand(UndoLastApply, CanUndoLastApply);
        ReapplyHistoryEntryCommand = new RelayCommand(h => { if (h is AppliedHistoryEntry entry) ReapplyHistoryEntry(entry); });
        OpenInspectWindowCommand = new RelayCommand(OpenInspectWindow);
        RevertDraftCommand = new RelayCommand(RevertDrafts, () => HasUnsavedChanges);
        ClearHkcuOverridesCommand = new RelayCommand(ClearSelectedHkcuOverrides, () => SelectedMonitor is not null);
        SaveBackupCommand = new RelayCommand(() => _ = SaveBackupAsync());
        RestoreBackupCommand = new RelayCommand(b => { if (b is SettingsBackup backup) RestoreBackup(backup); });
        RestoreOriginalCommand = new RelayCommand(() => { if (OriginalBackup is not null) RestoreBackup(OriginalBackup); }, () => OriginalBackup is not null);
        DeleteBackupCommand = new RelayCommand(b => { if (b is SettingsBackup backup) DeleteBackup(backup); });

        SelectCalibrationCandidateCommand = new RelayCommand(c => { if (c is CalibrationCandidate cand) SelectCalibrationCandidate(cand); });
        NextCalibrationStepCommand = new RelayCommand(() => CalibrationStepIndex++, () => CanGoNextCalibration);
        PreviousCalibrationStepCommand = new RelayCommand(() => CalibrationStepIndex--, () => CanGoBackCalibration);
        ApplyCalibrationToSelectedCommand = new RelayCommand(ApplyCalibrationToSelected, () => SelectedMonitor is not null);
        LoadCalibrationIntoDraftCommand = new RelayCommand(LoadCalibrationIntoDraft, () => SelectedMonitor is not null);
        ResetCalibrationCommand = new RelayCommand(ResetCalibration);

        BuildCalibrationCandidates();
    }

    public async Task InitializeAsync(bool preserveDrafts = false)
    {
        try
        {
            string? previousDisplayKey = SelectedMonitor?.DisplayKey;

            foreach (MonitorInfoModel m in Monitors)
            {
                m.DraftChanged -= Monitor_DraftChanged;
                m.PropertyChanged -= Monitor_PropertyChanged;
            }
            Monitors.Clear();

            IReadOnlyList<MonitorInfoModel> detected = _monitorService.GetMonitors();
            foreach (MonitorInfoModel monitor in detected)
            {
                monitor.DraftChanged += Monitor_DraftChanged;
                monitor.PropertyChanged += Monitor_PropertyChanged;
                Monitors.Add(monitor);
            }

            GlobalAppliedSettings = _registryService.ReadGlobalSmoothingSettings();
            if (!preserveDrafts)
            {
                GlobalDraftSettings = GlobalAppliedSettings.Clone();
            }

            SelectedMonitor = Monitors.FirstOrDefault(m => string.Equals(m.DisplayKey, previousDisplayKey, StringComparison.OrdinalIgnoreCase))
                ?? Monitors.FirstOrDefault();

            var snapshotDisplays = Monitors.ToDictionary(m => m.DisplayKey, m => m.AppliedSettings.Clone(), StringComparer.OrdinalIgnoreCase);
            OriginalBackup = await _backupService.EnsureOriginalBackupAsync(snapshotDisplays, GlobalAppliedSettings);

            await RefreshBackupsListAsync();
            RefreshRegistryEntries();

            if (AppliedHistory.Count == 0)
            {
                _applyCounter = 0;
                RecordAppliedSnapshot(0, "Initial Windows State");
            }

            if (_autoStartCameraServer)
            {
                await CameraOptimizer.StartServerAsync();
            }
            await CameraOptimizer.RefreshUsbStatusAsync();

            OnPropertyChanged(nameof(HasMultipleDisplaysWarning));
            OnPropertyChanged(nameof(MultiDisplayBrowserNote));
            OnPropertyChanged(nameof(HasChromaSubsamplingWarning));
            OnPropertyChanged(nameof(HasHdrWarning));
            OnPropertyChanged(nameof(HasHklmFallbackWarning));
            UpdateDefaultLoupeForMonitor();

            SetStatus($"Detected {Monitors.Count} active display(s). Follow the guided iPhone camera wizard or switch to Manual Tuner.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Initialization warning: {ex.Message}", isError: true);
        }
        finally
        {
            RaiseAllCommandStates();
        }
    }

    public async Task RefreshBackupsListAsync()
    {
        IReadOnlyList<SettingsBackup> items = await _backupService.ListBackupsAsync();
        Backups.Clear();
        foreach (SettingsBackup item in items)
        {
            if (item.IsOriginal)
            {
                OriginalBackup = item;
            }
            else
            {
                Backups.Add(item);
            }
        }
    }

    public void RefreshRegistryEntries()
    {
        RegistryEntries.Clear();
        IEnumerable<string> activeKeys = Monitors.Select(m => m.DisplayKey);
        foreach (RegistryInspectorEntry entry in _registryService.GetRegistryInspectorEntries(activeKeys))
        {
            RegistryEntries.Add(entry);
        }
    }

    public void ApplyPreset(OledPreset preset)
    {
        if (SelectedMonitor is null)
        {
            SetStatus("No monitor selected.", isError: true);
            return;
        }

        _isSyncingGdi = true;
        try
        {
            SelectedMonitor.DraftSettings.CopyFrom(preset.DisplaySettings);
            GlobalDraftSettings.CopyFrom(preset.GlobalSettings);
        }
        finally
        {
            _isSyncingGdi = false;
        }

        SelectedMonitor.NotifyDraftComparisonChanged();
        OnPropertyChanged(nameof(ActivePreviewSettings));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        RaiseAllCommandStates();
        SetStatus($"Loaded '{preset.Name}' into draft for {SelectedMonitor.FriendlyName}. Click Apply to Windows to test.", isError: false);
    }

    public void ApplySelectedDisplay()
    {
        if (SelectedMonitor is null) return;

        try
        {
            _registryService.ApplyDisplaySettings(SelectedMonitor.DisplayKey, SelectedMonitor.DraftSettings);
            SelectedMonitor.AppliedSettings = SelectedMonitor.DraftSettings.ValidateAndClamp();
            SelectedMonitor.AppliedSettings.KeyExistedInRegistry = true;
            SelectedMonitor.NotifyDraftComparisonChanged();
            RecordAppliedSnapshot(++_applyCounter, $"Applied #{_applyCounter} ({SelectedMonitor.DisplayKey})");
            RefreshRegistryEntries();
            OnPropertyChanged(nameof(HasUnsavedChanges));
            RaiseAllCommandStates();
            if (AutoOpenInspectWindowOnApply || (_isInspectWindowOpen?.Invoke() ?? false))
            {
                OpenInspectWindow();
            }
            SetStatus($"Applied DirectWrite settings to {SelectedMonitor.DisplayKey} ({SelectedMonitor.FriendlyName}).", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to apply display settings: {ex.Message}", isError: true);
        }
    }

    public void ApplyToWindows() => ApplyToWindows(allowAutoInspect: true);

    public void ApplyToWindows(bool allowAutoInspect)
    {
        try
        {
            int updatedDisplays = 0;
            foreach (MonitorInfoModel monitor in Monitors)
            {
                if (monitor.IsDirty)
                {
                    _registryService.ApplyDisplaySettings(monitor.DisplayKey, monitor.DraftSettings);
                    monitor.AppliedSettings = monitor.DraftSettings.ValidateAndClamp();
                    monitor.AppliedSettings.KeyExistedInRegistry = true;
                    monitor.NotifyDraftComparisonChanged();
                    updatedDisplays++;
                }
            }

            bool globalUpdated = IsGlobalDirty;
            if (globalUpdated)
            {
                _registryService.ApplyGlobalSmoothing(GlobalDraftSettings);
                GlobalAppliedSettings = GlobalDraftSettings.ValidateAndClamp();
            }

            RecordAppliedSnapshot(++_applyCounter, $"Applied #{_applyCounter}");
            RefreshRegistryEntries();
            OnPropertyChanged(nameof(HasUnsavedChanges));
            RaiseAllCommandStates();

            if ((allowAutoInspect && AutoOpenInspectWindowOnApply) || (_isInspectWindowOpen?.Invoke() ?? false))
            {
                OpenInspectWindow();
            }

            SetStatus($"Applied to Windows ({updatedDisplays} display(s){(globalUpdated ? " + GDI" : "")}).", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to apply changes: {ex.Message}", isError: true);
        }
    }

    public bool CanUndoLastApply()
    {
        AppliedHistoryEntry? current = AppliedHistory.FirstOrDefault(h => h.IsCurrent);
        if (current is null) return false;
        return AppliedHistory.Any(h => h.Index < current.Index);
    }

    public void UndoLastApply()
    {
        AppliedHistoryEntry? current = AppliedHistory.FirstOrDefault(h => h.IsCurrent);
        if (current is null) return;

        AppliedHistoryEntry? previous = AppliedHistory
            .Where(h => h.Index < current.Index)
            .OrderByDescending(h => h.Index)
            .FirstOrDefault();

        if (previous is not null)
        {
            ReapplyHistoryEntry(previous);
        }
    }

    public void ReapplyHistoryEntry(AppliedHistoryEntry entry)
    {
        try
        {
            _isSyncingGdi = true;
            try
            {
                foreach (var (displayKey, settings) in entry.DisplaySettingsByKey)
                {
                    if (!FontRegistryService.IsValidDisplayKey(displayKey)) continue;
                    _registryService.ApplyDisplaySettings(displayKey, settings);

                    MonitorInfoModel? match = Monitors.FirstOrDefault(m => string.Equals(m.DisplayKey, displayKey, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        match.AppliedSettings = settings.ValidateAndClamp();
                        match.DraftSettings.CopyFrom(match.AppliedSettings);
                        match.NotifyDraftComparisonChanged();
                    }
                }

                _registryService.ApplyGlobalSmoothing(entry.GlobalSettings);
                GlobalAppliedSettings = entry.GlobalSettings.ValidateAndClamp();
                GlobalDraftSettings.CopyFrom(GlobalAppliedSettings);
            }
            finally
            {
                _isSyncingGdi = false;
            }

            foreach (AppliedHistoryEntry item in AppliedHistory)
            {
                item.IsCurrent = ReferenceEquals(item, entry);
            }

            RefreshRegistryEntries();
            OnPropertyChanged(nameof(ActivePreviewSettings));
            OnPropertyChanged(nameof(HasUnsavedChanges));
            RaiseAllCommandStates();

            if (AutoOpenInspectWindowOnApply || (_isInspectWindowOpen?.Invoke() ?? false))
            {
                OpenInspectWindow();
            }

            SetStatus($"Active Windows config switched to '{entry.Label}'.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to re-apply config '{entry.Label}': {ex.Message}", isError: true);
        }
    }

    public void OpenInspectWindow()
    {
        try
        {
            _launchInspectWindow?.Invoke();
        }
        catch (Exception ex)
        {
            SetStatus($"Could not open Real OS Inspection Window: {ex.Message}", isError: true);
        }
    }

    private void RecordAppliedSnapshot(int index, string label)
    {
        foreach (AppliedHistoryEntry existing in AppliedHistory)
        {
            existing.IsCurrent = false;
        }

        var map = Monitors.ToDictionary(m => m.DisplayKey, m => m.AppliedSettings.Clone(), StringComparer.OrdinalIgnoreCase);
        MonitorInfoModel? primary = SelectedMonitor ?? Monitors.FirstOrDefault();
        string displaySummary = primary is null
            ? "No display"
            : $"{primary.DisplayKey}: {primary.AppliedSettings.EffectiveModeSummary} · Γ {primary.AppliedSettings.GammaFormatted} · EC {primary.AppliedSettings.GrayscaleEnhancedContrastFormatted}";
        string gdiSummary = GlobalAppliedSettings.FontSmoothingEnabled
            ? (GlobalAppliedSettings.FontSmoothingType == 1 ? "GDI: Grayscale" : $"GDI: ClearType ({(GlobalAppliedSettings.FontSmoothingOrientation == 0 ? "BGR" : "RGB")})")
            : "GDI: Off";

        var entry = new AppliedHistoryEntry
        {
            Index = index,
            Label = label,
            AppliedLocalTime = DateTime.Now,
            Summary = $"{displaySummary} | {gdiSummary}",
            DisplaySettingsByKey = map,
            GlobalSettings = GlobalAppliedSettings.Clone(),
            IsCurrent = true
        };

        AppliedHistory.Insert(0, entry);
    }

    public void RevertDrafts()
    {
        _isSyncingGdi = true;
        try
        {
            foreach (MonitorInfoModel monitor in Monitors)
            {
                monitor.DraftSettings.CopyFrom(monitor.AppliedSettings);
                monitor.NotifyDraftComparisonChanged();
            }
            GlobalDraftSettings.CopyFrom(GlobalAppliedSettings);
        }
        finally
        {
            _isSyncingGdi = false;
        }
        OnPropertyChanged(nameof(ActivePreviewSettings));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        RaiseAllCommandStates();
        SetStatus("Reverted all draft sliders to currently applied Windows settings.", isError: false);
    }

    public async Task SaveBackupAsync()
    {
        try
        {
            var map = Monitors.ToDictionary(m => m.DisplayKey, m => m.AppliedSettings.Clone(), StringComparer.OrdinalIgnoreCase);
            SettingsBackup saved = await _backupService.SaveBackupAsync(NewBackupName, map, GlobalAppliedSettings);
            NewBackupName = string.Empty;
            await RefreshBackupsListAsync();
            SetStatus($"Saved backup profile '{saved.Name}'.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to save backup: {ex.Message}", isError: true);
        }
    }

    public void RestoreBackup(SettingsBackup backup) => RestoreBackup(backup, allowAutoInspect: true);

    public void RestoreBackup(SettingsBackup backup, bool allowAutoInspect)
    {
        try
        {
            _isSyncingGdi = true;
            try
            {
                foreach (var (displayKey, settings) in backup.DisplaySettingsByKey)
                {
                    if (!FontRegistryService.IsValidDisplayKey(displayKey)) continue;
                    _registryService.RestoreDisplaySettings(displayKey, settings);

                    MonitorInfoModel? match = Monitors.FirstOrDefault(m => string.Equals(m.DisplayKey, displayKey, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        DisplayFontSettings effective = _registryService.ReadDisplaySettings(displayKey);
                        match.AppliedSettings = effective;
                        match.DraftSettings.CopyFrom(effective);
                        match.NotifyDraftComparisonChanged();
                    }
                }

                _registryService.ApplyGlobalSmoothing(backup.GlobalSettings);
                GlobalAppliedSettings = backup.GlobalSettings.ValidateAndClamp();
                GlobalDraftSettings.CopyFrom(GlobalAppliedSettings);
            }
            finally
            {
                _isSyncingGdi = false;
            }

            RecordAppliedSnapshot(++_applyCounter, $"Restored: {backup.Name}");
            RefreshRegistryEntries();
            OnPropertyChanged(nameof(ActivePreviewSettings));
            OnPropertyChanged(nameof(HasUnsavedChanges));
            RaiseAllCommandStates();

            if ((allowAutoInspect && AutoOpenInspectWindowOnApply) || (_isInspectWindowOpen?.Invoke() ?? false))
            {
                OpenInspectWindow();
            }

            SetStatus($"Restored '{backup.Name}' to Windows Registry.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to restore backup: {ex.Message}", isError: true);
        }
    }

    public void DeleteBackup(SettingsBackup backup)
    {
        if (backup.IsOriginal)
        {
            SetStatus("Original Windows snapshot cannot be deleted.", isError: true);
            return;
        }

        if (_backupService.DeleteBackup(backup.Id))
        {
            Backups.Remove(backup);
            SetStatus($"Deleted profile '{backup.Name}'.", isError: false);
        }
    }

    public async Task ExportBackupAsync(SettingsBackup backup, string filePath)
    {
        try
        {
            await _backupService.ExportBackupAsync(backup, filePath);
            SetStatus($"Exported '{backup.Name}' to {filePath}.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Export failed: {ex.Message}", isError: true);
        }
    }

    public async Task ImportBackupAsync(string filePath)
    {
        try
        {
            SettingsBackup imported = await _backupService.ImportBackupAsync(filePath);
            await RefreshBackupsListAsync();
            SetStatus($"Imported backup '{imported.Name}'.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Import failed: {ex.Message}", isError: true);
        }
    }

    private void BuildCalibrationCandidates()
    {
        CalibrationCandidates.Clear();

        switch (CalibrationStepIndex)
        {
            case 0:
                CalibrationCandidates.Add(new CalibrationCandidate
                {
                    Id = "pixel-flat",
                    Title = "Option A — Flat / Grayscale",
                    Subtitle = "Zero RGB color fringes (Recommended for QD-OLED & WOLED)",
                    IsSelected = _chosenPixelStructure == 0,
                    Settings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1800, EnhancedContrastLevel = 150, GrayscaleEnhancedContrastLevel = 150 }
                });
                CalibrationCandidates.Add(new CalibrationCandidate
                {
                    Id = "pixel-rgb",
                    Title = "Option B — RGB Subpixel",
                    Subtitle = "Horizontal Red-Green-Blue stripe (Standard LCD)",
                    IsSelected = _chosenPixelStructure == 1,
                    Settings = new DisplayFontSettings { PixelStructure = 1, ClearTypeLevel = 100, GammaLevel = 1800, EnhancedContrastLevel = 50, GrayscaleEnhancedContrastLevel = 50 }
                });
                CalibrationCandidates.Add(new CalibrationCandidate
                {
                    Id = "pixel-bgr",
                    Title = "Option C — BGR Subpixel",
                    Subtitle = "Reversed Blue-Green-Red stripe",
                    IsSelected = _chosenPixelStructure == 2,
                    Settings = new DisplayFontSettings { PixelStructure = 2, ClearTypeLevel = 100, GammaLevel = 1800, EnhancedContrastLevel = 50, GrayscaleEnhancedContrastLevel = 50 }
                });
                break;

            case 1:
                int subpixelMode = _chosenPixelStructure == 0 ? 1 : _chosenPixelStructure;
                CalibrationCandidates.Add(new CalibrationCandidate
                {
                    Id = "ct-0",
                    Title = "Option A — Pure Grayscale (0%)",
                    Subtitle = "Pure monochrome antialiasing, zero color tint",
                    IsSelected = _chosenClearTypeLevel == 0,
                    Settings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1800, EnhancedContrastLevel = 150, GrayscaleEnhancedContrastLevel = 150 }
                });
                CalibrationCandidates.Add(new CalibrationCandidate
                {
                    Id = "ct-45",
                    Title = "Option B — Softened ClearType (45%)",
                    Subtitle = "Gentle subpixel hinting with reduced fringing",
                    IsSelected = _chosenClearTypeLevel == 45,
                    Settings = new DisplayFontSettings { PixelStructure = subpixelMode, ClearTypeLevel = 45, GammaLevel = 1800, EnhancedContrastLevel = 120, GrayscaleEnhancedContrastLevel = 120 }
                });
                CalibrationCandidates.Add(new CalibrationCandidate
                {
                    Id = "ct-100",
                    Title = "Option C — Full ClearType (100%)",
                    Subtitle = "Maximum subpixel sharpness",
                    IsSelected = _chosenClearTypeLevel == 100,
                    Settings = new DisplayFontSettings { PixelStructure = subpixelMode, ClearTypeLevel = 100, GammaLevel = 1800, EnhancedContrastLevel = 75, GrayscaleEnhancedContrastLevel = 75 }
                });
                break;

            case 2:
                foreach (var (id, title, sub, val) in new[]
                {
                    ("ec-50", "Option A — Default Light (0.50)", "Stock Windows dark-on-white stem weight", 50),
                    ("ec-125", "Option B — Balanced Crisp (1.25)", "Cleaner dark-on-light stems", 125),
                    ("ec-200", "Option C — Bold Dark-Text (2.00)", "Heavier dark-on-light strokes", 200)
                })
                {
                    CalibrationCandidates.Add(new CalibrationCandidate
                    {
                        Id = id,
                        Title = title,
                        Subtitle = sub,
                        PreviewTheme = PreviewThemeMode.PureWhite,
                        IsSelected = _chosenContrast == val,
                        Settings = new DisplayFontSettings
                        {
                            PixelStructure = _chosenPixelStructure,
                            ClearTypeLevel = _chosenClearTypeLevel,
                            GammaLevel = _chosenGamma,
                            EnhancedContrastLevel = val,
                            GrayscaleEnhancedContrastLevel = val,
                            TextContrastLevel = 1
                        }
                    });
                }
                break;

            case 3:
                foreach (var (id, title, sub, gamma) in new[]
                {
                    ("g-1450", "Option A — Anti-Halation (1.45)", "Thins white-on-black OLED glow (~5% lighter); dark-on-white gets bolder", 1450),
                    ("g-1800", "Option B — Balanced Standard (1.80)", "Default Windows dark & light polarity balance", 1800),
                    ("g-2100", "Option C — Heavy Dark Mode (2.10)", "Thickens white-on-black text; dark-on-white becomes thinner", 2100)
                })
                {
                    CalibrationCandidates.Add(new CalibrationCandidate
                    {
                        Id = id,
                        Title = title,
                        Subtitle = sub,
                        PreviewTheme = PreviewThemeMode.SplitDarkLight,
                        IsSelected = _chosenGamma == gamma,
                        Settings = new DisplayFontSettings
                        {
                            PixelStructure = _chosenPixelStructure,
                            ClearTypeLevel = _chosenClearTypeLevel,
                            GammaLevel = gamma,
                            EnhancedContrastLevel = _chosenContrast,
                            GrayscaleEnhancedContrastLevel = _chosenContrast,
                            TextContrastLevel = 1
                        }
                    });
                }
                break;

            default:
                OnPropertyChanged(nameof(CalibrationResultSettings));
                break;
        }
    }

    private void SelectCalibrationCandidate(CalibrationCandidate candidate)
    {
        foreach (CalibrationCandidate item in CalibrationCandidates)
        {
            item.IsSelected = ReferenceEquals(item, candidate);
        }

        switch (CalibrationStepIndex)
        {
            case 0:
                _chosenPixelStructure = candidate.Settings.PixelStructure;
                _chosenClearTypeLevel = _chosenPixelStructure == 0 ? 0 : 45;
                break;
            case 1:
                _chosenPixelStructure = candidate.Settings.PixelStructure;
                _chosenClearTypeLevel = candidate.Settings.ClearTypeLevel;
                break;
            case 2:
                _chosenContrast = candidate.Settings.GrayscaleEnhancedContrastLevel;
                break;
            case 3:
                _chosenGamma = candidate.Settings.GammaLevel;
                break;
        }

        OnPropertyChanged(nameof(CalibrationResultSettings));
    }

    private void ApplyCalibrationToSelected()
    {
        if (SelectedMonitor is null) return;
        SelectedMonitor.DraftSettings.CopyFrom(CalibrationResultSettings);
        // Keep GDI ClearType enabled so legacy Tahoma/Verdana/Arial ≤16px stay smooth;
        // Chrome/Edge/VS Code still render grayscale via PixelStructure = 0.
        if (_chosenPixelStructure != 0)
        {
            GlobalDraftSettings.FontSmoothingType = 2;
            GlobalDraftSettings.FontSmoothingOrientation = _chosenPixelStructure == 2 ? 0 : 1;
        }
        ApplyToWindows();
        CurrentSection = AppSection.Tuner;
    }

    public void ClearSelectedHkcuOverrides()
    {
        if (SelectedMonitor is null) return;
        try
        {
            _registryService.ClearDisplayOverrides(SelectedMonitor.DisplayKey);
            DisplayFontSettings effective = _registryService.ReadDisplaySettings(SelectedMonitor.DisplayKey);
            SelectedMonitor.AppliedSettings = effective;
            SelectedMonitor.DraftSettings.CopyFrom(effective);
            SelectedMonitor.NotifyDraftComparisonChanged();
            RefreshRegistryEntries();
            OnPropertyChanged(nameof(ActivePreviewSettings));
            OnPropertyChanged(nameof(HasUnsavedChanges));
            RaiseAllCommandStates();
            string note = SelectedMonitor.HasHklmFallbackValues
                ? $"Cleared HKCU overrides for {SelectedMonitor.DisplayKey} (HKLM values now active: {SelectedMonitor.HklmSummary})."
                : $"Cleared HKCU overrides for {SelectedMonitor.DisplayKey}; DirectWrite defaults active.";
            SetStatus(note, isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to clear HKCU overrides: {ex.Message}", isError: true);
        }
    }

    private void UpdateDefaultLoupeForMonitor()
    {
        if (SelectedMonitor is null) return;
        PreviewLoupeMode = SelectedMonitor.SelectedLayout switch
        {
            SubpixelLayout.QdOledTriangle => SubpixelLoupeMode.QdOledTriangle,
            SubpixelLayout.WoledRwbg => SubpixelLoupeMode.WoledRwbg,
            SubpixelLayout.WoledRgwb => SubpixelLoupeMode.WoledRgwb,
            SubpixelLayout.BgrStripe => SubpixelLoupeMode.BgrStripe,
            SubpixelLayout.RgbStripe or SubpixelLayout.WoledRgbStripe or SubpixelLayout.QdOledVStripe => SubpixelLoupeMode.RgbStripe,
            _ => SelectedMonitor.SelectedPanelType switch
            {
                OledPanelType.QdOled => SubpixelLoupeMode.QdOledTriangle,
                OledPanelType.Woled => SubpixelLoupeMode.WoledRgwb,
                _ => SubpixelLoupeMode.FlatPixels
            }
        };
    }

    private void LoadCalibrationIntoDraft()
    {
        if (SelectedMonitor is null) return;
        SelectedMonitor.DraftSettings.CopyFrom(CalibrationResultSettings);
        SelectedMonitor.NotifyDraftComparisonChanged();
        OnPropertyChanged(nameof(ActivePreviewSettings));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        RaiseAllCommandStates();
        CurrentSection = AppSection.Tuner;
        SetStatus($"Loaded calibrated profile into draft for {SelectedMonitor.FriendlyName}.", isError: false);
    }

    private void ResetCalibration()
    {
        _chosenPixelStructure = 0;
        _chosenClearTypeLevel = 0;
        _chosenContrast = 150;
        _chosenGamma = 1800;
        CalibrationStepIndex = 0;
        BuildCalibrationCandidates();
    }

    private void Monitor_DraftChanged(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, SelectedMonitor) && SyncGdiWithDirectWrite && !_isSyncingGdi)
        {
            SyncGdiFromSelectedMonitor();
        }
        OnPropertyChanged(nameof(ActivePreviewSettings));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        RaiseAllCommandStates();
    }

    private void SyncGdiFromSelectedMonitor()
    {
        if (SelectedMonitor is null || _isSyncingGdi) return;
        _isSyncingGdi = true;
        try
        {
            DisplayFontSettings s = SelectedMonitor.DraftSettings;
            if (s.PixelStructure == 0 || s.ClearTypeLevel == 0)
            {
                GlobalDraftSettings.FontSmoothingType = 1;
            }
            else
            {
                GlobalDraftSettings.FontSmoothingType = 2;
                GlobalDraftSettings.FontSmoothingOrientation = s.PixelStructure == 2 ? 0 : 1;
            }
        }
        finally
        {
            _isSyncingGdi = false;
        }
    }

    private void Monitor_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MonitorInfoModel.SelectedPanelType))
        {
            OnPropertyChanged(nameof(RecommendedPreset));
            RaiseAllCommandStates();
        }
    }

    private void GlobalDraft_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(IsGlobalDirty));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        RaiseAllCommandStates();
    }

    private void SetStatus(string message, bool isError)
    {
        StatusMessage = message;
        IsStatusError = isError;
    }

    private void RaiseAllCommandStates()
    {
        ApplyRecommendedPresetCommand.RaiseCanExecuteChanged();
        ApplySelectedDisplayCommand.RaiseCanExecuteChanged();
        ApplyAllCommand.RaiseCanExecuteChanged();
        ApplyToWindowsCommand.RaiseCanExecuteChanged();
        UndoLastApplyCommand.RaiseCanExecuteChanged();
        RevertDraftCommand.RaiseCanExecuteChanged();
        ClearHkcuOverridesCommand.RaiseCanExecuteChanged();
        RestoreOriginalCommand.RaiseCanExecuteChanged();
        NextCalibrationStepCommand.RaiseCanExecuteChanged();
        PreviousCalibrationStepCommand.RaiseCanExecuteChanged();
        ApplyCalibrationToSelectedCommand.RaiseCanExecuteChanged();
        LoadCalibrationIntoDraftCommand.RaiseCanExecuteChanged();
    }

    public void OpenAdvancedTuner()
    {
        CurrentMode = AppMode.Advanced;
        CurrentSection = AppSection.Tuner;
    }

    public void Dispose()
    {
        _closeInspectWindow?.Invoke();
        CameraOptimizer.Dispose();
        PreviewRenderer.Dispose();
    }
}
