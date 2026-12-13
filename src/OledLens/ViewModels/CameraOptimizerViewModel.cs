using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using OledLens.Models;
using OledLens.Services;
using OledLens.Views;

namespace OledLens.ViewModels;

public enum WizardStep
{
    Connect = 0,
    Align = 1,
    Capture = 2,
    Results = 3,
    Applied = 4
}

public sealed class CameraOptimizerViewModel : ObservableObject, IDisposable
{
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".heic", ".png"];

    private readonly MainViewModel _parent;
    private readonly IFontRegistryService _registryService;
    private readonly IDdcCiMonitorService _ddcService;
    private readonly IUsbIphoneImporter _usbImporter;
    private readonly OpticalReadabilityAnalyzer _analyzer;
    private readonly CalibrationOptimizerEngine _optimizer;

    private OpticalTargetWindow? _targetWindow;
    private CancellationTokenSource? _pollCts;
    private readonly SemaphoreSlim _captureLock = new(1, 1);

    private HashSet<string> _seenUsbPhotoKeys = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _seenWatchFolderFiles = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasUsbBaseline;

    private DisplayFontSettings? _savedOsSettings;
    private GlobalFontSmoothingSettings? _savedGlobalSettings;
    private MonitorHardwareSettings? _savedHardwareSettings;

    private WizardStep _currentStep = WizardStep.Connect;

    // USB & Watch Folder state (zero browser / TLS certificates)
    private bool _isUsbConnected;
    private bool _isUsbUnlocked;
    private string _usbDeviceName = string.Empty;
    private int _usbPhotoCount;
    private string _usbStatusText = "Checking USB iPhone connection...";
    private string? _watchFolderPath;

    private MonitorHardwareSettings _originalHardware = new();
    private MonitorHardwareSettings _draftHardware = new();
    private bool _includeHardwareInSweep = true;
    private SweepPreset _selectedSweepPreset = SweepPreset.QuickOledSweep;
    private bool _autoPollUsbPhotos = true;
    private bool _autoAdvanceAfterCapture = true;
    private int _activeCandidateIndex;
    private bool _isSessionActive;
    private string _sweepStatusText = "Ready — snap photos on your iPhone Camera app.";
    private double _sweepProgressPercent;
    private string _sweepStepSummary = "Ready";

    // Last analyzed photo quality indicators
    private CapturedSampleResult? _lastCapturedSample;
    private string _captureGuidanceText = "Snap a photo on your iPhone Camera app (1× or 0.5× Macro). OledLens pulls it over USB and scores it automatically.";

    private OptimizationLeaderboardEntry? _bestEntry;
    private OptimizationLeaderboardEntry? _selectedComparisonEntry;
    private CapturedSampleResult? _baselineSample;
    private string _recommendationSummary = "Capture at least 2 configurations to calculate the best human-eye settings.";
    private string _appliedSummaryText = string.Empty;

    public ObservableCollection<CalibrationCandidateConfig> SweepCandidates { get; } = [];
    public ObservableCollection<CapturedSampleResult> CapturedSamples { get; } = [];
    public ObservableCollection<OptimizationLeaderboardEntry> Leaderboard { get; } = [];

    public IReadOnlyList<SweepPreset> SweepPresetOptions { get; } =
    [
        SweepPreset.QuickOledSweep,
        SweepPreset.FullMatrixSweep,
        SweepPreset.SingleCurrentConfig
    ];

    public DirectWritePreviewRenderer PreviewRenderer => _parent.PreviewRenderer;
    public MonitorInfoModel? SelectedMonitor => _parent.SelectedMonitor;
    public IReadOnlyList<MonitorInfoModel> Monitors => _parent.Monitors;

    public WizardStep CurrentStep
    {
        get => _currentStep;
        set
        {
            if (SetProperty(ref _currentStep, value))
            {
                OnPropertyChanged(nameof(WizardStepIndex));
                OnPropertyChanged(nameof(IsStepConnect));
                OnPropertyChanged(nameof(IsStepAlign));
                OnPropertyChanged(nameof(IsStepCapture));
                OnPropertyChanged(nameof(IsStepAlignOrCapture));
                OnPropertyChanged(nameof(IsStepResults));
                OnPropertyChanged(nameof(IsStepApplied));
                SyncTargetWindow();
                RaiseCommands();
            }
        }
    }

    public int WizardStepIndex => (int)CurrentStep;
    public bool IsStepConnect => CurrentStep == WizardStep.Connect;
    public bool IsStepAlign => CurrentStep == WizardStep.Align;
    public bool IsStepCapture => CurrentStep == WizardStep.Capture;
    public bool IsStepAlignOrCapture => CurrentStep is WizardStep.Align or WizardStep.Capture;
    public bool IsStepResults => CurrentStep == WizardStep.Results;
    public bool IsStepApplied => CurrentStep == WizardStep.Applied;

    public bool IsUsbConnected
    {
        get => _isUsbConnected;
        private set => SetProperty(ref _isUsbConnected, value);
    }

    public bool IsUsbUnlocked
    {
        get => _isUsbUnlocked;
        private set => SetProperty(ref _isUsbUnlocked, value);
    }

    public string UsbDeviceName
    {
        get => _usbDeviceName;
        private set => SetProperty(ref _usbDeviceName, value);
    }

    public int UsbPhotoCount
    {
        get => _usbPhotoCount;
        private set => SetProperty(ref _usbPhotoCount, value);
    }

    public string UsbStatusText
    {
        get => _usbStatusText;
        private set => SetProperty(ref _usbStatusText, value);
    }

    public string? WatchFolderPath
    {
        get => _watchFolderPath;
        private set
        {
            if (SetProperty(ref _watchFolderPath, value))
            {
                OnPropertyChanged(nameof(HasWatchFolder));
                OnPropertyChanged(nameof(WatchFolderDisplay));
                RaiseCommands();
            }
        }
    }

    public bool HasWatchFolder => !string.IsNullOrWhiteSpace(WatchFolderPath);
    public string WatchFolderDisplay => string.IsNullOrWhiteSpace(WatchFolderPath)
        ? "None selected (optional for iCloud Photos / AirDrop folder)"
        : WatchFolderPath;

    public MonitorHardwareSettings OriginalHardware
    {
        get => _originalHardware;
        private set => SetProperty(ref _originalHardware, value);
    }

    public MonitorHardwareSettings DraftHardware
    {
        get => _draftHardware;
        private set => SetProperty(ref _draftHardware, value);
    }

    public bool IncludeHardwareInSweep
    {
        get => _includeHardwareInSweep;
        set
        {
            if (SetProperty(ref _includeHardwareInSweep, value))
            {
                RebuildSweepCandidates();
            }
        }
    }

    public SweepPreset SelectedSweepPreset
    {
        get => _selectedSweepPreset;
        set
        {
            if (SetProperty(ref _selectedSweepPreset, value))
            {
                RebuildSweepCandidates();
            }
        }
    }

    public bool AutoPollUsbPhotos
    {
        get => _autoPollUsbPhotos;
        set => SetProperty(ref _autoPollUsbPhotos, value);
    }

    public bool AutoAdvanceAfterCapture
    {
        get => _autoAdvanceAfterCapture;
        set => SetProperty(ref _autoAdvanceAfterCapture, value);
    }

    public int ActiveCandidateIndex
    {
        get => _activeCandidateIndex;
        set
        {
            int clamped = SweepCandidates.Count == 0 ? 0 : Math.Clamp(value, 0, SweepCandidates.Count - 1);
            if (SetProperty(ref _activeCandidateIndex, clamped))
            {
                OnPropertyChanged(nameof(ActiveCandidate));
                OnPropertyChanged(nameof(ActiveDisplaySettings));
                UpdateProgressMetrics();
                SyncTargetWindow();
                RaiseCommands();
            }
        }
    }

    public CalibrationCandidateConfig? ActiveCandidate =>
        SweepCandidates.Count > 0 && ActiveCandidateIndex >= 0 && ActiveCandidateIndex < SweepCandidates.Count
            ? SweepCandidates[ActiveCandidateIndex]
            : null;

    public DisplayFontSettings ActiveDisplaySettings =>
        ActiveCandidate?.DisplaySettings ?? DisplayFontSettings.WindowsDefault();

    public bool IsSessionActive
    {
        get => _isSessionActive;
        private set
        {
            if (SetProperty(ref _isSessionActive, value))
            {
                RaiseCommands();
            }
        }
    }

    public string SweepStatusText
    {
        get => _sweepStatusText;
        private set => SetProperty(ref _sweepStatusText, value);
    }

    public double SweepProgressPercent
    {
        get => _sweepProgressPercent;
        private set => SetProperty(ref _sweepProgressPercent, value);
    }

    public string SweepStepSummary
    {
        get => _sweepStepSummary;
        private set => SetProperty(ref _sweepStepSummary, value);
    }

    public CapturedSampleResult? LastCapturedSample
    {
        get => _lastCapturedSample;
        private set
        {
            if (SetProperty(ref _lastCapturedSample, value))
            {
                OnPropertyChanged(nameof(HasLastCapture));
                OnPropertyChanged(nameof(LastCaptureThumbnail));
                OnPropertyChanged(nameof(QualityFramedOk));
                OnPropertyChanged(nameof(QualityFocusOk));
                OnPropertyChanged(nameof(QualityShutterOk));
                OnPropertyChanged(nameof(QualityExposureOk));
                OnPropertyChanged(nameof(LastCaptureAllGood));
            }
        }
    }

    public bool HasLastCapture => LastCapturedSample is not null;
    public BitmapSource? LastCaptureThumbnail => LastCapturedSample?.ThumbnailBitmap;
    public bool QualityFramedOk => LastCapturedSample?.Metrics.TargetBeaconsLocked == true;
    public bool QualityFocusOk => LastCapturedSample?.Metrics.FocusConfidence >= 0.60;
    public bool QualityShutterOk => LastCapturedSample is not null && !LastCapturedSample.Metadata.BandingRiskWarning;
    public bool QualityExposureOk => LastCapturedSample is not null && LastCapturedSample.Metrics.ClippedPixelFraction <= 0.20;
    public bool LastCaptureAllGood => QualityFramedOk && QualityFocusOk && QualityShutterOk && QualityExposureOk;

    public string CaptureGuidanceText
    {
        get => _captureGuidanceText;
        private set => SetProperty(ref _captureGuidanceText, value);
    }

    public OptimizationLeaderboardEntry? BestEntry
    {
        get => _bestEntry;
        private set
        {
            if (SetProperty(ref _bestEntry, value))
            {
                RaiseCommands();
            }
        }
    }

    public OptimizationLeaderboardEntry? SelectedComparisonEntry
    {
        get => _selectedComparisonEntry;
        set => SetProperty(ref _selectedComparisonEntry, value);
    }

    public CapturedSampleResult? BaselineSample
    {
        get => _baselineSample;
        private set => SetProperty(ref _baselineSample, value);
    }

    public string RecommendationSummary
    {
        get => _recommendationSummary;
        private set => SetProperty(ref _recommendationSummary, value);
    }

    public string AppliedSummaryText
    {
        get => _appliedSummaryText;
        private set => SetProperty(ref _appliedSummaryText, value);
    }

    // Commands
    public RelayCommand RefreshUsbStatusCommand { get; }
    public RelayCommand ClearWatchFolderCommand { get; }
    public RelayCommand ReadHardwareCommand { get; }
    public RelayCommand ApplyHardwareCommand { get; }
    public RelayCommand RestoreOriginalHardwareCommand { get; }
    public RelayCommand OpenTargetWindowCommand { get; }
    public RelayCommand StartGuidedSessionCommand { get; }
    public RelayCommand CancelSessionCommand { get; }
    public RelayCommand FinishSessionToResultsCommand { get; }
    public RelayCommand PullLatestUsbPhotoCommand { get; }
    public RelayCommand ImportFromUsbIphoneCommand { get; }
    public RelayCommand StepNextCandidateCommand { get; }
    public RelayCommand StepPrevCandidateCommand { get; }
    public RelayCommand ClearSamplesCommand { get; }
    public RelayCommand ApplyOptimalConfigCommand { get; }
    public RelayCommand LoadOptimalIntoTunerCommand { get; }
    public RelayCommand GoToStepCommand { get; }
    public RelayCommand RunAnotherLensPassCommand { get; }
    public RelayCommand RestoreOriginalFromWizardCommand { get; }
    public RelayCommand OpenInspectFromWizardCommand { get; }

    public CameraOptimizerViewModel(
        MainViewModel parent,
        IFontRegistryService registryService,
        IDdcCiMonitorService ddcService,
        IUsbIphoneImporter? usbImporter = null)
    {
        _parent = parent;
        _registryService = registryService;
        _ddcService = ddcService;
        _usbImporter = usbImporter ?? new UsbIphoneImporter();
        _analyzer = new OpticalReadabilityAnalyzer();
        _optimizer = new CalibrationOptimizerEngine();

        RefreshUsbStatusCommand = new RelayCommand(() => _ = RefreshUsbStatusAsync());
        ClearWatchFolderCommand = new RelayCommand(ClearWatchFolder, () => HasWatchFolder);
        ReadHardwareCommand = new RelayCommand(() => _ = ReadHardwareAsync());
        ApplyHardwareCommand = new RelayCommand(() => _ = ApplyHardwareAsync(), () => DraftHardware.IsSupported);
        RestoreOriginalHardwareCommand = new RelayCommand(() => _ = RestoreOriginalHardwareAsync(), () => OriginalHardware.IsSupported);
        OpenTargetWindowCommand = new RelayCommand(OpenOrUpdateTargetWindow);
        StartGuidedSessionCommand = new RelayCommand(() => _ = StartGuidedSessionAsync(), () => SweepCandidates.Count > 0);
        CancelSessionCommand = new RelayCommand(() => _ = CancelSessionAsync());
        FinishSessionToResultsCommand = new RelayCommand(() => _ = FinishSessionToResultsAsync());
        PullLatestUsbPhotoCommand = new RelayCommand(() => _ = PullLatestUsbPhotoAsync());
        ImportFromUsbIphoneCommand = new RelayCommand(() => _ = ImportFromUsbIphoneAsync());
        StepNextCandidateCommand = new RelayCommand(() => _ = StepCandidateAsync(1), () => ActiveCandidateIndex < SweepCandidates.Count - 1);
        StepPrevCandidateCommand = new RelayCommand(() => _ = StepCandidateAsync(-1), () => ActiveCandidateIndex > 0);
        ClearSamplesCommand = new RelayCommand(ClearSamples, () => CapturedSamples.Count > 0);
        ApplyOptimalConfigCommand = new RelayCommand(() => _ = ApplyOptimalConfigAsync(), () => BestEntry is not null);
        LoadOptimalIntoTunerCommand = new RelayCommand(LoadOptimalIntoTuner, () => BestEntry is not null);
        GoToStepCommand = new RelayCommand(p =>
        {
            if (p is WizardStep ws) CurrentStep = ws;
            else if (p is string s && Enum.TryParse<WizardStep>(s, out WizardStep parsed)) CurrentStep = parsed;
        });
        RunAnotherLensPassCommand = new RelayCommand(() => CurrentStep = WizardStep.Align);
        RestoreOriginalFromWizardCommand = new RelayCommand(() => _ = RestoreAllOriginalAsync());
        OpenInspectFromWizardCommand = new RelayCommand(() => _parent.OpenInspectWindow());

        RebuildSweepCandidates();
    }

    public async Task OnMonitorChangedAsync()
    {
        OnPropertyChanged(nameof(SelectedMonitor));
        await ReadHardwareAsync();
        RebuildSweepCandidates();
    }

    public async Task RefreshUsbStatusAsync()
    {
        UsbIphoneStatus status = await _usbImporter.ProbeStatusAsync();
        IsUsbConnected = status.IsConnected;
        IsUsbUnlocked = status.IsUnlocked;
        UsbDeviceName = status.DeviceName;
        UsbPhotoCount = status.PhotoCount;
        UsbStatusText = status.StatusMessage;
    }

    public void SetWatchFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        WatchFolderPath = folderPath;
        _seenWatchFolderFiles = EnumerateFolderImages(folderPath);
        SweepStatusText = $"Watching folder '{Path.GetFileName(folderPath)}' for new iPhone photos.";
    }

    public void ClearWatchFolder()
    {
        WatchFolderPath = null;
        _seenWatchFolderFiles.Clear();
    }

    public async Task ReadHardwareAsync()
    {
        MonitorInfoModel? mon = _parent.SelectedMonitor;
        if (mon is null) return;

        try
        {
            MonitorHardwareSettings hw = await _ddcService.ReadHardwareSettingsAsync(mon.DisplayKey);
            OriginalHardware = hw.Clone();
            DraftHardware = hw.Clone();
            RaiseCommands();
        }
        catch (Exception ex)
        {
            SweepStatusText = $"DDC/CI probe warning: {ex.Message}";
        }
    }

    public async Task ApplyHardwareAsync()
    {
        MonitorInfoModel? mon = _parent.SelectedMonitor;
        if (mon is null || !DraftHardware.IsSupported) return;

        bool ok = await _ddcService.ApplyHardwareSettingsAsync(mon.DisplayKey, DraftHardware);
        SweepStatusText = ok
            ? $"Applied DDC/CI hardware settings to {mon.DisplayKey}: {DraftHardware.Summary}"
            : $"Monitor {mon.DisplayKey} rejected DDC/CI write.";
    }

    public async Task RestoreOriginalHardwareAsync()
    {
        MonitorInfoModel? mon = _parent.SelectedMonitor;
        if (mon is null || !OriginalHardware.IsSupported) return;

        DraftHardware.CopyFrom(OriginalHardware);
        await _ddcService.ApplyHardwareSettingsAsync(mon.DisplayKey, OriginalHardware);
        SweepStatusText = $"Restored original monitor hardware: {OriginalHardware.Summary}";
    }

    public async Task RestoreAllOriginalAsync()
    {
        if (_parent.OriginalBackup is not null)
        {
            _parent.RestoreBackup(_parent.OriginalBackup, allowAutoInspect: false);
        }
        await RestoreOriginalHardwareAsync();
        AppliedSummaryText = "Restored original Windows DirectWrite/GDI & Monitor OSD settings.";
    }

    public void RebuildSweepCandidates()
    {
        MonitorInfoModel? mon = _parent.SelectedMonitor;
        DisplayFontSettings os = mon?.DraftSettings ?? DisplayFontSettings.WindowsDefault();
        IReadOnlyList<CalibrationCandidateConfig> items = _optimizer.BuildSweepConfigs(
            SelectedSweepPreset,
            os,
            _parent.GlobalDraftSettings,
            DraftHardware,
            IncludeHardwareInSweep);

        SweepCandidates.Clear();
        foreach (CalibrationCandidateConfig item in items)
        {
            SweepCandidates.Add(item);
        }

        ActiveCandidateIndex = 0;
        OnPropertyChanged(nameof(ActiveCandidate));
        OnPropertyChanged(nameof(ActiveDisplaySettings));
        UpdateProgressMetrics();
        SyncTargetWindow();
        RaiseCommands();
    }

    public void OpenOrUpdateTargetWindow()
    {
        if (_targetWindow is null || !_targetWindow.IsLoaded)
        {
            _targetWindow = new OpticalTargetWindow(_parent.PreviewRenderer);
            _targetWindow.Closed += (_, _) => _targetWindow = null;
            _targetWindow.Show();
        }
        else
        {
            _targetWindow.Activate();
        }

        if (ActiveCandidate is not null)
        {
            _targetWindow.UpdateTargetConfig(ActiveCandidate, _parent.SelectedMonitor);
        }
    }

    public async Task StartGuidedSessionAsync()
    {
        if (SweepCandidates.Count == 0 || _parent.SelectedMonitor is null) return;

        StopPollingLoop();
        SavePreSessionState();

        await RefreshUsbStatusAsync();
        if (IsUsbUnlocked)
        {
            _seenUsbPhotoKeys = await _usbImporter.SnapshotExistingPhotoKeysAsync();
            _hasUsbBaseline = true;
        }
        else
        {
            _seenUsbPhotoKeys.Clear();
            _hasUsbBaseline = false;
        }

        if (!string.IsNullOrWhiteSpace(WatchFolderPath) && Directory.Exists(WatchFolderPath))
        {
            _seenWatchFolderFiles = EnumerateFolderImages(WatchFolderPath);
        }

        IsSessionActive = true;
        ActiveCandidateIndex = 0;
        CurrentStep = WizardStep.Capture;
        await ApplyActiveCandidateLiveAsync();

        CaptureGuidanceText = IsUsbUnlocked
            ? "Snap photo #1 on your iPhone Camera app — OledLens will pull & score it over USB automatically."
            : "Unlock your USB iPhone (or snap photos & click 'Pull Latest' / 'Import Photo for This Config').";

        StartPollingLoop();
    }

    public async Task CancelSessionAsync()
    {
        StopPollingLoop();
        IsSessionActive = false;
        await RestorePreSessionStateAsync();
        CurrentStep = WizardStep.Align;
        SweepStatusText = "Session cancelled — restored pre-session Windows & Monitor settings.";
    }

    public async Task FinishSessionToResultsAsync()
    {
        StopPollingLoop();
        IsSessionActive = false;
        await RestorePreSessionStateAsync();
        CurrentStep = WizardStep.Results;
    }

    public async Task StepCandidateAsync(int delta)
    {
        if (SweepCandidates.Count == 0) return;
        ActiveCandidateIndex = Math.Clamp(ActiveCandidateIndex + delta, 0, SweepCandidates.Count - 1);
        await ApplyActiveCandidateLiveAsync();
    }

    public async Task PullLatestUsbPhotoAsync()
    {
        await _captureLock.WaitAsync();
        try
        {
            await RefreshUsbStatusAsync();
            if (!IsUsbUnlocked)
            {
                SweepStatusText = UsbStatusText;
                CaptureGuidanceText = UsbStatusText;
                return;
            }

            IReadOnlyList<string> paths = _hasUsbBaseline
                ? await _usbImporter.ImportNewPhotosAsync(_seenUsbPhotoKeys)
                : await _usbImporter.ImportRecentPhotosAsync(maxCount: 1);

            if (paths.Count == 0 && _hasUsbBaseline)
            {
                SweepStatusText = "No brand-new DCIM photos since last check — snap a photo on your iPhone first.";
                return;
            }

            if (!_hasUsbBaseline)
            {
                _seenUsbPhotoKeys = await _usbImporter.SnapshotExistingPhotoKeysAsync();
                _hasUsbBaseline = true;
            }

            await ScoreAndMaybeAdvanceAsync(paths, "USB iPhone Camera");
        }
        catch (Exception ex)
        {
            SweepStatusText = $"USB iPhone pull: {ex.Message}";
        }
        finally
        {
            _captureLock.Release();
        }
    }

    public async Task ImportFromUsbIphoneAsync()
    {
        try
        {
            SweepStatusText = "Scanning USB iPhone DCIM folder...";
            IReadOnlyList<string> paths = await _usbImporter.ImportRecentPhotosAsync(maxCount: 8);
            if (paths.Count == 0)
            {
                SweepStatusText = "No photos found in iPhone DCIM.";
                return;
            }
            await AnalyzeAndAddFilesAsync(paths, "USB DCIM");
            if (Leaderboard.Count > 0) CurrentStep = WizardStep.Results;
        }
        catch (Exception ex)
        {
            SweepStatusText = $"USB iPhone import: {ex.Message}";
        }
    }

    public async Task ImportLocalFilesAsync(IEnumerable<string> paths)
    {
        await AnalyzeAndAddFilesAsync(paths, "Local File");
        if (Leaderboard.Count > 0) CurrentStep = WizardStep.Results;
    }

    public async Task ImportPhotoForCurrentConfigAsync(IEnumerable<string> paths)
    {
        await _captureLock.WaitAsync();
        try
        {
            await ScoreAndMaybeAdvanceAsync(paths.ToList(), "Local Photo");
        }
        finally
        {
            _captureLock.Release();
        }
    }

    public void ClearSamples()
    {
        CapturedSamples.Clear();
        Leaderboard.Clear();
        LastCapturedSample = null;
        BestEntry = null;
        SelectedComparisonEntry = null;
        BaselineSample = null;
        CaptureGuidanceText = "Snap a photo on your iPhone Camera app (1× or 0.5× Macro). OledLens pulls it over USB and scores it automatically.";
        RecommendationSummary = "Capture at least 2 configurations to calculate the best human-eye settings.";
        RaiseCommands();
    }

    public async Task ApplyOptimalConfigAsync()
    {
        if (BestEntry is null || _parent.SelectedMonitor is null) return;

        StopPollingLoop();
        IsSessionActive = false;

        CalibrationCandidateConfig winner = BestEntry.Config;
        _parent.SelectedMonitor.DraftSettings.CopyFrom(winner.DisplaySettings);
        _parent.GlobalDraftSettings.CopyFrom(winner.GlobalSettings);
        _parent.ApplyToWindows(allowAutoInspect: false);

        string hwText = "Monitor OSD unchanged";
        if (winner.HardwareSettings is { IsSupported: true } hw)
        {
            DraftHardware.CopyFrom(hw);
            await _ddcService.ApplyHardwareSettingsAsync(_parent.SelectedMonitor.DisplayKey, hw);
            hwText = $"Monitor DDC/CI: {hw.Summary}";
        }

        AppliedSummaryText = $"Applied '{winner.Name}' ({BestEntry.OverallFormatted}/100) to {_parent.SelectedMonitor.DisplayKey} · {hwText}";
        SweepStatusText = AppliedSummaryText;
        CurrentStep = WizardStep.Applied;
    }

    public void LoadOptimalIntoTuner()
    {
        if (BestEntry is null || _parent.SelectedMonitor is null) return;
        _parent.SelectedMonitor.DraftSettings.CopyFrom(BestEntry.Config.DisplaySettings);
        _parent.GlobalDraftSettings.CopyFrom(BestEntry.Config.GlobalSettings);
        _parent.SelectedMonitor.NotifyDraftComparisonChanged();
        _parent.OpenAdvancedTuner();
    }

    private async Task ApplyActiveCandidateLiveAsync()
    {
        CalibrationCandidateConfig? cand = ActiveCandidate;
        MonitorInfoModel? mon = _parent.SelectedMonitor;
        if (cand is null || mon is null) return;

        _registryService.ApplyDisplaySettings(mon.DisplayKey, cand.DisplaySettings);
        _registryService.ApplyGlobalSmoothing(cand.GlobalSettings);
        if (IncludeHardwareInSweep && cand.HardwareSettings is { IsSupported: true } hw)
        {
            DraftHardware.CopyFrom(hw);
            await _ddcService.ApplyHardwareSettingsAsync(mon.DisplayKey, hw);
        }

        _targetWindow?.UpdateTargetConfig(cand, mon);
        UpdateProgressMetrics();
        SweepStatusText = $"Active [{ActiveCandidateIndex + 1}/{SweepCandidates.Count}]: {cand.Name}. Snap iPhone photo now.";
    }

    private async Task ScoreAndMaybeAdvanceAsync(IReadOnlyList<string> paths, string sourceLabel)
    {
        if (paths.Count == 0) return;

        string? configId = ActiveCandidate?.Id;
        int added = await AnalyzeAndAddFilesAsync(paths, sourceLabel, forcedConfigId: configId);
        if (added <= 0) return;

        UpdateLastCaptureGuidance();

        if (!AutoAdvanceAfterCapture || SweepCandidates.Count <= 1) return;

        if (ActiveCandidateIndex < SweepCandidates.Count - 1)
        {
            ActiveCandidateIndex++;
            await ApplyActiveCandidateLiveAsync();
        }
        else if (IsSessionActive)
        {
            SweepProgressPercent = 100;
            StopPollingLoop();
            IsSessionActive = false;
            await RestorePreSessionStateAsync();
            SweepStatusText = $"All {SweepCandidates.Count} configs captured! Winner: {BestEntry?.Config.Name} ({BestEntry?.OverallFormatted}/100).";
            CurrentStep = WizardStep.Results;
        }
    }

    private void UpdateLastCaptureGuidance()
    {
        CapturedSampleResult? latest = LastCapturedSample;
        if (latest is null) return;

        var issues = new List<string>();
        if (!latest.Metrics.TargetBeaconsLocked)
            issues.Add("Include all 4 colored corner squares inside photo");
        if (latest.Metrics.FocusConfidence < 0.60)
            issues.Add("Tap text on iPhone screen to lock sharp focus");
        if (latest.Metadata.BandingRiskWarning)
            issues.Add("Fast shutter detected — tap to expose text slightly brighter to reduce OLED scanlines");
        if (latest.Metrics.ClippedPixelFraction > 0.20)
            issues.Add("Highlights clipped — lower OLED brightness or iPhone exposure slider");

        CaptureGuidanceText = issues.Count == 0
            ? $"✓ Clean capture scored {latest.ScoreFormatted}/100 ({latest.Metadata.LensCategory})"
            : string.Join(" · ", issues);
    }

    private void StartPollingLoop()
    {
        StopPollingLoop();
        _pollCts = new CancellationTokenSource();
        CancellationToken ct = _pollCts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(2500, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || !AutoPollUsbPhotos || !IsSessionActive || CurrentStep != WizardStep.Capture)
                    {
                        continue;
                    }

                    if (!await _captureLock.WaitAsync(0, ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    try
                    {
                        var foundPaths = new List<(string Path, string Source)>();

                        // 1. Check optional Watch Folder
                        if (!string.IsNullOrWhiteSpace(WatchFolderPath) && Directory.Exists(WatchFolderPath))
                        {
                            foreach (string f in EnumerateFolderImages(WatchFolderPath))
                            {
                                if (_seenWatchFolderFiles.Add(f))
                                {
                                    foundPaths.Add((f, "Watch Folder"));
                                }
                            }
                        }

                        // 2. Check USB iPhone DCIM
                        UsbIphoneStatus usbStatus = await _usbImporter.ProbeStatusAsync().ConfigureAwait(false);
                        await InvokeOnUiAsync(() =>
                        {
                            IsUsbConnected = usbStatus.IsConnected;
                            IsUsbUnlocked = usbStatus.IsUnlocked;
                            UsbDeviceName = usbStatus.DeviceName;
                            UsbPhotoCount = usbStatus.PhotoCount;
                            UsbStatusText = usbStatus.StatusMessage;
                        }).ConfigureAwait(false);

                        if (usbStatus.IsUnlocked)
                        {
                            if (!_hasUsbBaseline)
                            {
                                _seenUsbPhotoKeys = await _usbImporter.SnapshotExistingPhotoKeysAsync().ConfigureAwait(false);
                                _hasUsbBaseline = true;
                            }
                            else
                            {
                                IReadOnlyList<string> newUsb = await _usbImporter.ImportNewPhotosAsync(_seenUsbPhotoKeys).ConfigureAwait(false);
                                foreach (string p in newUsb)
                                {
                                    foundPaths.Add((p, "USB iPhone Camera"));
                                }
                            }
                        }

                        if (foundPaths.Count > 0)
                        {
                            var paths = foundPaths.Select(x => x.Path).ToList();
                            string label = foundPaths[0].Source;
                            await InvokeOnUiAsync(() => ScoreAndMaybeAdvanceAsync(paths, label)).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        _captureLock.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Ignore transient WPD/USB polling errors while user is shooting.
                }
            }
        }, ct);
    }

    private void StopPollingLoop()
    {
        if (_pollCts is not null)
        {
            _pollCts.Cancel();
            _pollCts.Dispose();
            _pollCts = null;
        }
    }

    private static Task InvokeOnUiAsync(Func<Task> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        return dispatcher is not null ? dispatcher.InvokeAsync(action).Task.Unwrap() : action();
    }

    private static Task InvokeOnUiAsync(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        return dispatcher is not null ? dispatcher.InvokeAsync(action).Task : Task.Run(action);
    }

    private void SavePreSessionState()
    {
        MonitorInfoModel? mon = _parent.SelectedMonitor;
        if (mon is null) return;
        _savedOsSettings = mon.AppliedSettings.Clone();
        _savedGlobalSettings = _parent.GlobalAppliedSettings.Clone();
        _savedHardwareSettings = OriginalHardware.Clone();
    }

    private async Task RestorePreSessionStateAsync()
    {
        MonitorInfoModel? mon = _parent.SelectedMonitor;
        if (mon is not null && _savedOsSettings is not null)
        {
            _registryService.ApplyDisplaySettings(mon.DisplayKey, _savedOsSettings);
        }
        if (_savedGlobalSettings is not null)
        {
            _registryService.ApplyGlobalSmoothing(_savedGlobalSettings);
        }
        if (mon is not null && _savedHardwareSettings is { IsSupported: true })
        {
            DraftHardware.CopyFrom(_savedHardwareSettings);
            await _ddcService.ApplyHardwareSettingsAsync(mon.DisplayKey, _savedHardwareSettings);
        }
        _savedOsSettings = null;
        _savedGlobalSettings = null;
        _savedHardwareSettings = null;
    }

    private async Task<int> AnalyzeAndAddFilesAsync(IEnumerable<string> paths, string sourceLabel, string? forcedConfigId = null)
    {
        int added = 0;
        foreach (string path in paths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                var (metrics, metadata, thumb) = await Task.Run(() => _analyzer.AnalyzeFile(path, sourceLabel));
                CalibrationCandidateConfig config = ResolveCandidateConfig(forcedConfigId);

                var sample = new CapturedSampleResult
                {
                    CandidateConfig = config,
                    ImagePath = path,
                    Metadata = metadata,
                    Metrics = metrics,
                    ThumbnailBitmap = thumb,
                    CapturedLocalTime = DateTime.Now
                };

                CapturedSamples.Insert(0, sample);
                LastCapturedSample = sample;

                if (BaselineSample is null || config.Id.Contains("baseline", StringComparison.OrdinalIgnoreCase))
                {
                    BaselineSample ??= sample;
                    if (config.Id.Contains("baseline", StringComparison.OrdinalIgnoreCase))
                    {
                        BaselineSample = sample;
                    }
                }
                added++;
            }
            catch (Exception ex)
            {
                SweepStatusText = $"Failed to analyze {Path.GetFileName(path)}: {ex.Message}";
            }
        }

        if (added > 0)
        {
            RecomputeLeaderboard();
            SweepStatusText = $"Scored {CapturedSamples.Count} capture(s) · Best: {BestEntry?.Config.Name} ({BestEntry?.OverallFormatted}/100)";
        }
        RaiseCommands();
        return added;
    }

    private void RecomputeLeaderboard()
    {
        IReadOnlyList<OptimizationLeaderboardEntry> ranked = _optimizer.RankConfigurations(CapturedSamples);
        Leaderboard.Clear();
        foreach (OptimizationLeaderboardEntry entry in ranked)
        {
            Leaderboard.Add(entry);
        }

        BestEntry = Leaderboard.FirstOrDefault();
        SelectedComparisonEntry = BestEntry;

        if (BestEntry is not null)
        {
            OptimizationLeaderboardEntry? runnerUp = Leaderboard.Skip(1).FirstOrDefault();
            string delta = runnerUp is not null
                ? $" (+{BestEntry.WeightedOverallScore - runnerUp.WeightedOverallScore:0.0} pts ahead of #{runnerUp.Rank})"
                : string.Empty;

            RecommendationSummary =
                $"Winner: {BestEntry.Config.Name} — {BestEntry.OverallFormatted}/100{delta}. " +
                $"Fringing {BestEntry.FringingFormatted}, Ringing Freedom {BestEntry.RingingFormatted}, Acutance {BestEntry.AcutanceFormatted}. {BestEntry.SummaryNotes}";
        }
    }

    private CalibrationCandidateConfig ResolveCandidateConfig(string? configId)
    {
        if (!string.IsNullOrWhiteSpace(configId))
        {
            CalibrationCandidateConfig? match = SweepCandidates.FirstOrDefault(c => string.Equals(c.Id, configId, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }

        if (ActiveCandidate is not null) return ActiveCandidate;

        MonitorInfoModel? mon = _parent.SelectedMonitor;
        return new CalibrationCandidateConfig
        {
            Id = "manual",
            Name = "Active Windows Config",
            DisplaySettings = (mon?.AppliedSettings ?? DisplayFontSettings.WindowsDefault()).Clone(),
            GlobalSettings = _parent.GlobalAppliedSettings.Clone(),
            HardwareSettings = DraftHardware.IsSupported ? DraftHardware.Clone() : null
        };
    }

    private void UpdateProgressMetrics()
    {
        if (SweepCandidates.Count == 0)
        {
            SweepStepSummary = "Ready";
            SweepProgressPercent = 0;
            return;
        }
        SweepStepSummary = $"Config {ActiveCandidateIndex + 1} of {SweepCandidates.Count}";
        SweepProgressPercent = ((ActiveCandidateIndex + 1) * 100.0) / SweepCandidates.Count;
    }

    private void SyncTargetWindow()
    {
        if (ActiveCandidate is not null)
        {
            _targetWindow?.UpdateTargetConfig(ActiveCandidate, _parent.SelectedMonitor);
        }
    }

    private static HashSet<string> EnumerateFolderImages(string folderPath)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string file in Directory.EnumerateFiles(folderPath))
            {
                if (ImageExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                {
                    set.Add(file);
                }
            }
        }
        catch
        {
            // Ignore transient folder enumeration errors.
        }
        return set;
    }

    private void RaiseCommands()
    {
        RefreshUsbStatusCommand.RaiseCanExecuteChanged();
        ClearWatchFolderCommand.RaiseCanExecuteChanged();
        ApplyHardwareCommand.RaiseCanExecuteChanged();
        RestoreOriginalHardwareCommand.RaiseCanExecuteChanged();
        StartGuidedSessionCommand.RaiseCanExecuteChanged();
        CancelSessionCommand.RaiseCanExecuteChanged();
        FinishSessionToResultsCommand.RaiseCanExecuteChanged();
        PullLatestUsbPhotoCommand.RaiseCanExecuteChanged();
        StepNextCandidateCommand.RaiseCanExecuteChanged();
        StepPrevCandidateCommand.RaiseCanExecuteChanged();
        ClearSamplesCommand.RaiseCanExecuteChanged();
        ApplyOptimalConfigCommand.RaiseCanExecuteChanged();
        LoadOptimalIntoTunerCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        StopPollingLoop();
        _captureLock.Dispose();
        _targetWindow?.Close();
    }
}
