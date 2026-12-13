using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using OledLens.Models;
using OledLens.Services;
using OledLens.Views;

namespace OledLens.ViewModels;

public enum CalibrationWizardStep
{
    Connect = 0,
    Prepare = 1,
    Capture = 2,
    Results = 3,
    Applied = 4
}

/// <summary>
/// Orchestrates the 5-step guided iPhone OLED font &amp; OSD calibration flow over plain HTTP + USB DCIM.
/// </summary>
public sealed class CameraOptimizerViewModel : ObservableObject, IAsyncDisposable, IDisposable
{
    private readonly MainViewModel _mainVm;
    private readonly IFontRegistryService _registryService;
    private readonly IDdcCiMonitorService _ddcService;
    private readonly IUsbIphoneImporter _usbImporter;
    private readonly OpticalReadabilityAnalyzer _analyzer = new();
    private readonly CalibrationOptimizerEngine _engine = new();
    private readonly PhoneCameraServer _server;

    private OpticalTargetWindow? _targetWindow;
    private CalibrationWizardStep _currentStep = CalibrationWizardStep.Connect;

    private bool _isServerRunning;
    private bool _isPhoneConnected;
    private string _httpUrl = string.Empty;
    private string _phoneConnectionText = "Waiting for iPhone — scan QR with iPhone Camera (plain HTTP, zero cert prompts).";
    private BitmapSource? _qrCodeBitmap;

    private bool _isUsbUnlocked;
    private string _usbStatusText = "Checking USB iPhone status...";

    private SweepPreset _selectedSweepPreset = SweepPreset.QuickOledSweep;
    private bool _includeHardwareInSweep = true;
    private bool _autoAdvanceAfterCapture = true;
    private bool _isSessionActive;

    private MonitorHardwareSettings _originalHardware = new();
    private MonitorHardwareSettings _draftHardware = new();

    private DisplayFontSettings? _preSessionOsSettings;
    private GlobalFontSmoothingSettings? _preSessionGlobalSettings;
    private MonitorHardwareSettings? _preSessionHardwareSettings;

    private int _activeCandidateIndex;
    private CalibrationCandidateConfig? _activeCandidate;
    private string _sweepStatusText = "Ready — select Sweep Depth and start guided calibration.";
    private string _sweepStepSummary = "Not started";
    private double _sweepProgressPercent;

    private CapturedSampleResult? _lastCapturedSample;
    private BitmapSource? _lastCaptureThumbnail;
    private bool _qualityFramedOk;
    private bool _qualityFocusOk;
    private bool _qualityShutterOk;
    private bool _qualityExposureOk;
    private bool _lastCaptureAllGood;
    private string _captureGuidanceText = "Point your iPhone camera at the 4 corner markers and snap a photo.";

    private CapturedSampleResult? _baselineSample;
    private OptimizationLeaderboardEntry? _selectedComparisonEntry;
    private OptimizationLeaderboardEntry? _winningEntry;
    private string _recommendationSummary = "Capture photos across candidate configs to compute the ranked OLED recommendation.";
    private string _appliedSummaryText = "No configuration applied from the wizard yet.";

    public MonitorInfoModel? SelectedMonitor => _mainVm.SelectedMonitor;
    public DirectWritePreviewRenderer PreviewRenderer => _mainVm.PreviewRenderer;

    public DisplayFontSettings ActiveDisplaySettings =>
        ActiveCandidate?.DisplaySettings
        ?? _mainVm.SelectedMonitor?.DraftSettings
        ?? new DisplayFontSettings();

    public ObservableCollection<CalibrationCandidateConfig> SweepCandidates { get; } = [];
    public ObservableCollection<CapturedSampleResult> CapturedSamples { get; } = [];
    public ObservableCollection<OptimizationLeaderboardEntry> Leaderboard { get; } = [];

    public IReadOnlyList<SweepPreset> SweepPresetOptions { get; } =
    [
        SweepPreset.QuickOledSweep,
        SweepPreset.FullMatrixSweep,
        SweepPreset.SingleCurrentConfig
    ];

    public CalibrationWizardStep CurrentStep
    {
        get => _currentStep;
        private set
        {
            if (SetProperty(ref _currentStep, value))
            {
                OnPropertyChanged(nameof(IsStepConnect));
                OnPropertyChanged(nameof(IsStepPrepare));
                OnPropertyChanged(nameof(IsStepAlign));
                OnPropertyChanged(nameof(IsStepCapture));
                OnPropertyChanged(nameof(IsStepAlignOrCapture));
                OnPropertyChanged(nameof(IsStepResults));
                OnPropertyChanged(nameof(IsStepApplied));
                SyncServerMetadata();
            }
        }
    }

    public bool IsStepConnect => CurrentStep == CalibrationWizardStep.Connect;
    public bool IsStepPrepare => CurrentStep == CalibrationWizardStep.Prepare;
    public bool IsStepAlign => CurrentStep == CalibrationWizardStep.Prepare;
    public bool IsStepCapture => CurrentStep == CalibrationWizardStep.Capture;
    public bool IsStepAlignOrCapture => CurrentStep is CalibrationWizardStep.Prepare or CalibrationWizardStep.Capture;
    public bool IsStepResults => CurrentStep == CalibrationWizardStep.Results;
    public bool IsStepApplied => CurrentStep == CalibrationWizardStep.Applied;

    public bool IsServerRunning
    {
        get => _isServerRunning;
        private set
        {
            if (SetProperty(ref _isServerRunning, value))
                RaiseCommandStates();
        }
    }

    public bool IsPhoneConnected
    {
        get => _isPhoneConnected;
        private set => SetProperty(ref _isPhoneConnected, value);
    }

    public string HttpUrl
    {
        get => _httpUrl;
        private set => SetProperty(ref _httpUrl, value);
    }

    public string ActiveQrUrl => HttpUrl;

    public string PhoneConnectionText
    {
        get => _phoneConnectionText;
        private set => SetProperty(ref _phoneConnectionText, value);
    }

    public BitmapSource? QrCodeBitmap
    {
        get => _qrCodeBitmap;
        private set => SetProperty(ref _qrCodeBitmap, value);
    }

    public bool IsUsbUnlocked
    {
        get => _isUsbUnlocked;
        private set => SetProperty(ref _isUsbUnlocked, value);
    }

    public string UsbStatusText
    {
        get => _usbStatusText;
        private set => SetProperty(ref _usbStatusText, value);
    }

    public SweepPreset SelectedSweepPreset
    {
        get => _selectedSweepPreset;
        set
        {
            if (SetProperty(ref _selectedSweepPreset, value))
                RebuildCandidates();
        }
    }

    public bool IncludeHardwareInSweep
    {
        get => _includeHardwareInSweep;
        set
        {
            if (SetProperty(ref _includeHardwareInSweep, value))
                RebuildCandidates();
        }
    }

    public bool AutoAdvanceAfterCapture
    {
        get => _autoAdvanceAfterCapture;
        set => SetProperty(ref _autoAdvanceAfterCapture, value);
    }

    public bool IsSessionActive
    {
        get => _isSessionActive;
        private set
        {
            if (SetProperty(ref _isSessionActive, value))
                RaiseCommandStates();
        }
    }

    public MonitorHardwareSettings OriginalHardware
    {
        get => _originalHardware;
        private set
        {
            if (SetProperty(ref _originalHardware, value))
                RaiseCommandStates();
        }
    }

    public MonitorHardwareSettings DraftHardware
    {
        get => _draftHardware;
        private set
        {
            if (SetProperty(ref _draftHardware, value))
                RaiseCommandStates();
        }
    }

    public CalibrationCandidateConfig? ActiveCandidate
    {
        get => _activeCandidate;
        private set
        {
            if (SetProperty(ref _activeCandidate, value))
            {
                OnPropertyChanged(nameof(ActiveDisplaySettings));
                SyncServerMetadata();
            }
        }
    }

    public string SweepStatusText
    {
        get => _sweepStatusText;
        private set => SetProperty(ref _sweepStatusText, value);
    }

    public string SweepStepSummary
    {
        get => _sweepStepSummary;
        private set => SetProperty(ref _sweepStepSummary, value);
    }

    public double SweepProgressPercent
    {
        get => _sweepProgressPercent;
        private set => SetProperty(ref _sweepProgressPercent, value);
    }

    public CapturedSampleResult? LastCapturedSample
    {
        get => _lastCapturedSample;
        private set => SetProperty(ref _lastCapturedSample, value);
    }

    public BitmapSource? LastCaptureThumbnail
    {
        get => _lastCaptureThumbnail;
        private set => SetProperty(ref _lastCaptureThumbnail, value);
    }

    public bool QualityFramedOk
    {
        get => _qualityFramedOk;
        private set => SetProperty(ref _qualityFramedOk, value);
    }

    public bool QualityFocusOk
    {
        get => _qualityFocusOk;
        private set => SetProperty(ref _qualityFocusOk, value);
    }

    public bool QualityShutterOk
    {
        get => _qualityShutterOk;
        private set => SetProperty(ref _qualityShutterOk, value);
    }

    public bool QualityExposureOk
    {
        get => _qualityExposureOk;
        private set => SetProperty(ref _qualityExposureOk, value);
    }

    public bool LastCaptureAllGood
    {
        get => _lastCaptureAllGood;
        private set => SetProperty(ref _lastCaptureAllGood, value);
    }

    public string CaptureGuidanceText
    {
        get => _captureGuidanceText;
        private set => SetProperty(ref _captureGuidanceText, value);
    }

    public CapturedSampleResult? BaselineSample
    {
        get => _baselineSample;
        private set => SetProperty(ref _baselineSample, value);
    }

    public OptimizationLeaderboardEntry? SelectedComparisonEntry
    {
        get => _selectedComparisonEntry;
        set => SetProperty(ref _selectedComparisonEntry, value);
    }

    public OptimizationLeaderboardEntry? WinningEntry
    {
        get => _winningEntry;
        private set
        {
            if (SetProperty(ref _winningEntry, value))
                RaiseCommandStates();
        }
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

    public RelayCommand StartServerCommand { get; }
    public RelayCommand StopServerCommand { get; }
    public RelayCommand RefreshUsbStatusCommand { get; }
    public RelayCommand ReadHardwareCommand { get; }
    public RelayCommand ApplyHardwareCommand { get; }
    public RelayCommand RestoreOriginalHardwareCommand { get; }
    public RelayCommand OpenTargetWindowCommand { get; }
    public RelayCommand StartGuidedSessionCommand { get; }
    public RelayCommand CancelSessionCommand { get; }
    public RelayCommand FinishSessionToResultsCommand { get; }
    public RelayCommand StepNextCandidateCommand { get; }
    public RelayCommand StepPrevCandidateCommand { get; }
    public RelayCommand ImportFromUsbIphoneCommand { get; }
    public RelayCommand ClearSamplesCommand { get; }
    public RelayCommand ApplyOptimalConfigCommand { get; }
    public RelayCommand LoadOptimalIntoTunerCommand { get; }
    public RelayCommand GoToStepCommand { get; }
    public RelayCommand RunAnotherLensPassCommand { get; }
    public RelayCommand RestoreOriginalFromWizardCommand { get; }
    public RelayCommand OpenInspectFromWizardCommand { get; }

    public CameraOptimizerViewModel(
        MainViewModel mainVm,
        IFontRegistryService registryService,
        IDdcCiMonitorService ddcService,
        IUsbIphoneImporter usbImporter)
    {
        _mainVm = mainVm;
        _registryService = registryService;
        _ddcService = ddcService;
        _usbImporter = usbImporter;

        _server = new PhoneCameraServer();
        _server.OnPhotoCapturedAsync = HandleServerPhotoCapturedAsync;
        _server.VideoCaptured += OnVideoCaptured;
        _server.RemoteStepRequested += OnRemoteStepRequested;
        _server.RemoteFinishRequested += OnRemoteFinishRequested;
        _server.PhoneConnectionChanged += OnPhoneConnectionChanged;

        StartServerCommand = new RelayCommand(() => _ = StartServerAsync(), () => !IsServerRunning);
        StopServerCommand = new RelayCommand(() => _ = StopServerAsync(), () => IsServerRunning);
        RefreshUsbStatusCommand = new RelayCommand(() => _ = RefreshUsbStatusAsync());
        ReadHardwareCommand = new RelayCommand(() => _ = ReadHardwareAsync());
        ApplyHardwareCommand = new RelayCommand(() => _ = ApplyHardwareAsync(), () => DraftHardware.IsSupported);
        RestoreOriginalHardwareCommand = new RelayCommand(() => _ = RestoreOriginalHardwareAsync(), () => OriginalHardware.IsSupported);
        OpenTargetWindowCommand = new RelayCommand(OpenOrUpdateTargetWindow);
        StartGuidedSessionCommand = new RelayCommand(() => _ = StartGuidedSessionAsync(), () => SweepCandidates.Count > 0);
        CancelSessionCommand = new RelayCommand(() => _ = CancelSessionAsync(), () => IsSessionActive);
        FinishSessionToResultsCommand = new RelayCommand(() => _ = FinishSessionToResultsAsync(), () => CapturedSamples.Count > 0 || IsSessionActive);
        StepNextCandidateCommand = new RelayCommand(() => _ = StepCandidateAsync(+1), () => SweepCandidates.Count > 1);
        StepPrevCandidateCommand = new RelayCommand(() => _ = StepCandidateAsync(-1), () => SweepCandidates.Count > 1);
        ImportFromUsbIphoneCommand = new RelayCommand(() => _ = ImportFromUsbIphoneAsync());
        ClearSamplesCommand = new RelayCommand(ClearSamples, () => CapturedSamples.Count > 0);
        ApplyOptimalConfigCommand = new RelayCommand(() => _ = ApplyOptimalConfigAsync(), () => WinningEntry is not null);
        LoadOptimalIntoTunerCommand = new RelayCommand(LoadOptimalIntoTuner, () => WinningEntry is not null);
        GoToStepCommand = new RelayCommand(p => GoToStep(p as string));
        RunAnotherLensPassCommand = new RelayCommand(() => CurrentStep = CalibrationWizardStep.Capture);
        RestoreOriginalFromWizardCommand = new RelayCommand(() => _ = RestoreOriginalFromWizardAsync());
        OpenInspectFromWizardCommand = new RelayCommand(() => _mainVm.OpenInspectWindow());

        RebuildCandidates();
    }

    public async Task OnMonitorChangedAsync()
    {
        OnPropertyChanged(nameof(SelectedMonitor));
        await ReadHardwareAsync().ConfigureAwait(true);
        RebuildCandidates();
    }

    public async Task StartServerAsync(int httpPort = 8088)
    {
        try
        {
            string url = await _server.StartAsync(httpPort).ConfigureAwait(true);
            HttpUrl = url;
            QrCodeBitmap = PhoneCameraServer.GenerateQrCode(url);
            IsServerRunning = true;
            PhoneConnectionText = IsPhoneConnected
                ? $"iPhone connected over HTTP ({HttpUrl})"
                : $"Server live at {HttpUrl} — scan QR with iPhone Camera (zero cert errors).";
            OnPropertyChanged(nameof(ActiveQrUrl));
            SyncServerMetadata();
        }
        catch (Exception ex)
        {
            IsServerRunning = false;
            PhoneConnectionText = $"Could not start HTTP server: {ex.Message}";
        }
    }

    public async Task StopServerAsync()
    {
        await _server.StopAsync().ConfigureAwait(true);
        IsServerRunning = false;
        IsPhoneConnected = false;
        HttpUrl = string.Empty;
        QrCodeBitmap = null;
        PhoneConnectionText = "HTTP companion server stopped.";
        OnPropertyChanged(nameof(ActiveQrUrl));
    }

    public async Task RefreshUsbStatusAsync()
    {
        try
        {
            var status = await _usbImporter.ProbeStatusAsync().ConfigureAwait(true);
            IsUsbUnlocked = status.IsUnlocked;
            UsbStatusText = status.StatusMessage;
        }
        catch (Exception ex)
        {
            IsUsbUnlocked = false;
            UsbStatusText = $"USB check failed: {ex.Message}";
        }
    }

    public async Task ReadHardwareAsync()
    {
        MonitorInfoModel? monitor = SelectedMonitor;
        if (monitor is null)
        {
            OriginalHardware = new MonitorHardwareSettings();
            DraftHardware = new MonitorHardwareSettings();
            return;
        }

        try
        {
            MonitorHardwareSettings hw = await _ddcService.ReadHardwareSettingsAsync(monitor.DisplayKey).ConfigureAwait(true);
            OriginalHardware = hw.Clone();
            DraftHardware = hw.Clone();
        }
        catch
        {
            OriginalHardware = new MonitorHardwareSettings();
            DraftHardware = new MonitorHardwareSettings();
        }

        RebuildCandidates();
    }

    public async Task ApplyHardwareAsync()
    {
        MonitorInfoModel? monitor = SelectedMonitor;
        if (monitor is null || !DraftHardware.IsSupported)
            return;

        bool ok = await _ddcService.ApplyHardwareSettingsAsync(monitor.DisplayKey, DraftHardware).ConfigureAwait(true);
        SweepStatusText = ok
            ? $"Applied OSD hardware ({DraftHardware.Summary})."
            : "Monitor rejected DDC/CI write (check monitor DDC/CI setting).";
    }

    public async Task RestoreOriginalHardwareAsync()
    {
        MonitorInfoModel? monitor = SelectedMonitor;
        if (monitor is null || !OriginalHardware.IsSupported)
            return;

        DraftHardware.CopyFrom(OriginalHardware);
        await _ddcService.ApplyHardwareSettingsAsync(monitor.DisplayKey, OriginalHardware).ConfigureAwait(true);
        SweepStatusText = "Restored original monitor OSD hardware settings.";
    }

    public void GoToStep(string? stepName)
    {
        if (string.IsNullOrWhiteSpace(stepName))
            return;

        CurrentStep = stepName.Trim().ToLowerInvariant() switch
        {
            "connect" => CalibrationWizardStep.Connect,
            "prepare" or "align" => CalibrationWizardStep.Prepare,
            "capture" => CalibrationWizardStep.Capture,
            "results" => CalibrationWizardStep.Results,
            "applied" => CalibrationWizardStep.Applied,
            _ => CurrentStep
        };
    }

    public void OpenOrUpdateTargetWindow()
    {
        if (_targetWindow is null || !_targetWindow.IsLoaded)
        {
            _targetWindow = new OpticalTargetWindow(PreviewRenderer);
            _targetWindow.Closed += (_, _) => _targetWindow = null;
            _targetWindow.Show();
        }
        else
        {
            _targetWindow.Activate();
        }

        if (ActiveCandidate is not null)
            _targetWindow.UpdateTargetConfig(ActiveCandidate, SelectedMonitor);
    }

    public async Task StartGuidedSessionAsync()
    {
        RebuildCandidates();
        if (SweepCandidates.Count == 0)
            return;

        MonitorInfoModel? monitor = SelectedMonitor;
        _preSessionOsSettings = (monitor?.AppliedSettings ?? new DisplayFontSettings()).Clone();
        _preSessionGlobalSettings = _mainVm.GlobalAppliedSettings.Clone();
        _preSessionHardwareSettings = OriginalHardware.IsSupported ? OriginalHardware.Clone() : null;

        IsSessionActive = true;
        _activeCandidateIndex = 0;
        CurrentStep = CalibrationWizardStep.Capture;
        await ActivateCandidateAsync(0).ConfigureAwait(true);
    }

    public async Task CancelSessionAsync()
    {
        IsSessionActive = false;
        await RestorePreSessionStateAsync().ConfigureAwait(true);
        SweepStatusText = "Calibration session cancelled — restored pre-session Windows & monitor settings.";
        CurrentStep = CalibrationWizardStep.Prepare;
    }

    public async Task FinishSessionToResultsAsync()
    {
        IsSessionActive = false;
        await RestorePreSessionStateAsync().ConfigureAwait(true);
        RecomputeLeaderboard();
        SweepStatusText = $"Calibration complete — scored {CapturedSamples.Count} capture(s).";
        CurrentStep = CalibrationWizardStep.Results;
    }

    public async Task StepCandidateAsync(int delta)
    {
        if (SweepCandidates.Count == 0)
            return;

        int next = (_activeCandidateIndex + delta) % SweepCandidates.Count;
        if (next < 0)
            next += SweepCandidates.Count;

        await ActivateCandidateAsync(next).ConfigureAwait(true);
    }

    public async Task ImportFromUsbIphoneAsync()
    {
        await RefreshUsbStatusAsync().ConfigureAwait(true);
        IReadOnlyList<string> importedFiles = await _usbImporter.ImportRecentPhotosAsync(8, _server.CaptureDirectory).ConfigureAwait(true);

        if (importedFiles.Count == 0)
        {
            if (IsUsbUnlocked)
                UsbStatusText = "No photos found on iPhone DCIM — take a photo first and tap Refresh/Pull again.";
            return;
        }

        UsbStatusText = $"Imported {importedFiles.Count} photo(s) from USB iPhone.";
        await ImportLocalFilesAsync(importedFiles).ConfigureAwait(true);
    }

    public async Task ImportLocalFilesAsync(IEnumerable<string> filePaths)
    {
        int added = 0;
        foreach (string path in filePaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                continue;

            await AnalyzeAndRecordCaptureAsync(path, "Imported Photo", null, advanceAfterCapture: false).ConfigureAwait(true);
            added++;
        }

        if (added > 0 && !IsSessionActive && CurrentStep == CalibrationWizardStep.Connect)
            CurrentStep = CalibrationWizardStep.Results;
    }

    private async Task<PhoneUploadFeedback> HandleServerPhotoCapturedAsync(
        string imagePath,
        string sourceLabel,
        string? lensHint)
    {
        return await AnalyzeAndRecordCaptureAsync(imagePath, sourceLabel, lensHint, advanceAfterCapture: AutoAdvanceAfterCapture)
            .ConfigureAwait(false);
    }

    private async Task<PhoneUploadFeedback> AnalyzeAndRecordCaptureAsync(
        string imagePath,
        string sourceLabel,
        string? lensHint,
        bool advanceAfterCapture)
    {
        CalibrationCandidateConfig candidate = ActiveCandidate
            ?? SweepCandidates.FirstOrDefault()
            ?? CreateFallbackCandidate();

        (OpticalMetrics metrics, CaptureMetadata metadata, BitmapSource thumbnail) = await Task
            .Run(() => _analyzer.AnalyzeFile(imagePath, sourceLabel, lensHint))
            .ConfigureAwait(false);

        bool framedOk = metrics.TargetBeaconsLocked;
        bool focusOk = metrics.FocusConfidence >= 0.45;
        bool shutterOk = !metadata.BandingRiskWarning;
        bool exposureOk = metrics.ClippedPixelFraction <= 0.12;
        bool allGood = framedOk && focusOk && shutterOk && exposureOk;

        string guidance = BuildQualityGuidance(metrics, metadata, framedOk, focusOk, shutterOk, exposureOk, allGood);

        var sample = new CapturedSampleResult
        {
            CandidateConfig = candidate,
            ImagePath = imagePath,
            Metadata = metadata,
            Metrics = metrics,
            ThumbnailBitmap = thumbnail,
            CapturedLocalTime = DateTime.Now
        };

        bool shouldAdvance = false;
        bool shouldFinish = false;

        await InvokeOnUiAsync(async () =>
        {
            LastCapturedSample = sample;
            LastCaptureThumbnail = thumbnail;
            QualityFramedOk = framedOk;
            QualityFocusOk = focusOk;
            QualityShutterOk = shutterOk;
            QualityExposureOk = exposureOk;
            LastCaptureAllGood = allGood;
            CaptureGuidanceText = guidance;

            CapturedSamples.Add(sample);
            RecomputeLeaderboard();
            RaiseCommandStates();

            SweepStepSummary = $"Captured {CapturedSamples.Count} sample(s) · Candidate {_activeCandidateIndex + 1}/{Math.Max(1, SweepCandidates.Count)}";
            SweepProgressPercent = SweepCandidates.Count > 0
                ? Math.Min(100.0, 100.0 * (_activeCandidateIndex + (allGood ? 1.0 : 0.4)) / SweepCandidates.Count)
                : 100.0;
            SweepStatusText = $"{candidate.Name}: {metrics.OverallScore:0.0}/100 — {guidance}";

            if (IsSessionActive && advanceAfterCapture && allGood && SweepCandidates.Count > 0)
            {
                if (_activeCandidateIndex + 1 < SweepCandidates.Count)
                    shouldAdvance = true;
                else
                    shouldFinish = true;
            }

            if (shouldAdvance)
                await ActivateCandidateAsync(_activeCandidateIndex + 1).ConfigureAwait(true);
            else if (shouldFinish)
                await FinishSessionToResultsAsync().ConfigureAwait(true);
            else
                SyncServerMetadata();
        }).ConfigureAwait(false);

        string activeName = ActiveCandidate?.Name ?? candidate.Name;
        string responseMessage = shouldFinish
            ? $"All {SweepCandidates.Count} candidates captured! Check Results on your PC."
            : shouldAdvance
                ? $"Scored {metrics.OverallScore:0.0}/100 ({guidance}) — PC advanced to: {activeName}"
                : $"Scored {metrics.OverallScore:0.0}/100 — {guidance}";

        return new PhoneUploadFeedback(
            Accepted: true,
            Message: responseMessage,
            OverallScore: metrics.OverallScore,
            FringingScore: metrics.ChromaticFringingScore,
            AcutanceScore: metrics.AcutanceScore,
            FramedOk: framedOk,
            FocusOk: focusOk,
            ShutterOk: shutterOk,
            ExposureOk: exposureOk,
            AllGood: allGood,
            ActiveLabel: activeName,
            CapturedCount: CapturedSamples.Count,
            TotalCandidates: SweepCandidates.Count);
    }

    private void OnVideoCaptured(string videoPath, string lensHint)
    {
        _ = InvokeOnUiAsync(() =>
        {
            SweepStatusText = $"Saved focus sweep video ({Path.GetFileName(videoPath)}, {lensHint}).";
            return Task.CompletedTask;
        });
    }

    private void OnRemoteStepRequested(string direction)
    {
        _ = InvokeOnUiAsync(async () =>
        {
            switch (direction)
            {
                case "prev":
                    await StepCandidateAsync(-1).ConfigureAwait(true);
                    break;
                case "next":
                    await StepCandidateAsync(+1).ConfigureAwait(true);
                    break;
                case "start":
                    await StartGuidedSessionAsync().ConfigureAwait(true);
                    break;
                case "finish":
                    await FinishSessionToResultsAsync().ConfigureAwait(true);
                    break;
            }
        });
    }

    private void OnRemoteFinishRequested()
    {
        _ = InvokeOnUiAsync(FinishSessionToResultsAsync);
    }

    private void OnPhoneConnectionChanged(bool connected)
    {
        _ = InvokeOnUiAsync(() =>
        {
            IsPhoneConnected = connected;
            PhoneConnectionText = connected
                ? $"iPhone Safari connected over plain HTTP ({HttpUrl})"
                : IsServerRunning
                    ? $"Waiting for iPhone — scan QR or open {HttpUrl}"
                    : "HTTP companion server stopped.";
            return Task.CompletedTask;
        });
    }

    private async Task ActivateCandidateAsync(int index)
    {
        if (SweepCandidates.Count == 0)
            return;

        _activeCandidateIndex = Math.Clamp(index, 0, SweepCandidates.Count - 1);
        CalibrationCandidateConfig cand = SweepCandidates[_activeCandidateIndex];
        ActiveCandidate = cand;

        MonitorInfoModel? monitor = SelectedMonitor;
        if (monitor is not null)
        {
            try
            {
                _registryService.ApplyDisplaySettings(monitor.DisplayKey, cand.DisplaySettings);
                _registryService.ApplyGlobalSmoothing(cand.GlobalSettings);

                if (IncludeHardwareInSweep && cand.HardwareSettings is { IsSupported: true } hw)
                {
                    DraftHardware.CopyFrom(hw);
                    await _ddcService.ApplyHardwareSettingsAsync(monitor.DisplayKey, hw).ConfigureAwait(true);
                }
            }
            catch
            {
            }
        }

        if (_targetWindow is { IsLoaded: true })
            _targetWindow.UpdateTargetConfig(cand, monitor);

        SweepStepSummary = $"Candidate {_activeCandidateIndex + 1} of {SweepCandidates.Count}";
        SweepProgressPercent = Math.Round(100.0 * _activeCandidateIndex / Math.Max(1, SweepCandidates.Count), 1);
        SweepStatusText = $"Active target: {cand.Name} — snap photo on iPhone.";
        SyncServerMetadata();
    }

    private async Task RestorePreSessionStateAsync()
    {
        MonitorInfoModel? monitor = SelectedMonitor;
        if (monitor is null)
            return;

        try
        {
            if (_preSessionOsSettings is not null)
                _registryService.ApplyDisplaySettings(monitor.DisplayKey, _preSessionOsSettings);
            if (_preSessionGlobalSettings is not null)
                _registryService.ApplyGlobalSmoothing(_preSessionGlobalSettings);
            if (_preSessionHardwareSettings is { IsSupported: true })
            {
                DraftHardware.CopyFrom(_preSessionHardwareSettings);
                await _ddcService.ApplyHardwareSettingsAsync(monitor.DisplayKey, _preSessionHardwareSettings).ConfigureAwait(true);
            }
        }
        catch
        {
        }
    }

    public void ClearSamples()
    {
        CapturedSamples.Clear();
        Leaderboard.Clear();
        BaselineSample = null;
        SelectedComparisonEntry = null;
        WinningEntry = null;
        LastCapturedSample = null;
        LastCaptureThumbnail = null;
        QualityFramedOk = false;
        QualityFocusOk = false;
        QualityShutterOk = false;
        QualityExposureOk = false;
        LastCaptureAllGood = false;
        CaptureGuidanceText = "Cleared captures — ready to shoot again.";
        RecommendationSummary = "Capture photos across candidate configs to compute the ranked OLED recommendation.";
        SweepProgressPercent = 0;
        RaiseCommandStates();
        SyncServerMetadata();
    }

    public async Task ApplyOptimalConfigAsync()
    {
        if (WinningEntry is null || SelectedMonitor is null)
            return;

        CalibrationCandidateConfig winner = WinningEntry.Config;
        SelectedMonitor.DraftSettings.CopyFrom(winner.DisplaySettings);
        _mainVm.GlobalDraftSettings.CopyFrom(winner.GlobalSettings);
        _mainVm.ApplyToWindows(allowAutoInspect: false);

        if (winner.HardwareSettings is { IsSupported: true } hw)
        {
            DraftHardware.CopyFrom(hw);
            await _ddcService.ApplyHardwareSettingsAsync(SelectedMonitor.DisplayKey, hw).ConfigureAwait(true);
        }

        AppliedSummaryText = $"Applied '{winner.Name}' ({winner.ParameterSummary}) to {SelectedMonitor.FriendlyName}. " +
                             $"Overall optical score: {WinningEntry.OverallFormatted}/100.";
        CurrentStep = CalibrationWizardStep.Applied;
    }

    public void LoadOptimalIntoTuner()
    {
        if (WinningEntry is null || SelectedMonitor is null)
            return;

        SelectedMonitor.DraftSettings.CopyFrom(WinningEntry.Config.DisplaySettings);
        _mainVm.GlobalDraftSettings.CopyFrom(WinningEntry.Config.GlobalSettings);
        _mainVm.OpenAdvancedTuner();
    }

    public async Task RestoreOriginalFromWizardAsync()
    {
        if (_mainVm.OriginalBackup is not null)
            _mainVm.RestoreBackup(_mainVm.OriginalBackup, allowAutoInspect: false);

        await RestoreOriginalHardwareAsync().ConfigureAwait(true);
        AppliedSummaryText = "Restored original pre-OledLens Windows font & monitor OSD settings.";
    }

    private void RebuildCandidates()
    {
        DisplayFontSettings baseOs = (SelectedMonitor?.AppliedSettings ?? new DisplayFontSettings()).Clone();
        GlobalFontSmoothingSettings baseGlobal = _mainVm.GlobalAppliedSettings.Clone();
        MonitorHardwareSettings? baseHw = OriginalHardware.IsSupported ? OriginalHardware.Clone() : null;

        IReadOnlyList<CalibrationCandidateConfig> built = _engine.BuildSweepConfigs(
            SelectedSweepPreset,
            baseOs,
            baseGlobal,
            baseHw,
            IncludeHardwareInSweep);

        SweepCandidates.Clear();
        foreach (var cand in built)
            SweepCandidates.Add(cand);

        _activeCandidateIndex = 0;
        ActiveCandidate = SweepCandidates.FirstOrDefault();
        RaiseCommandStates();
        SyncServerMetadata();
    }

    private void RecomputeLeaderboard()
    {
        IReadOnlyList<OptimizationLeaderboardEntry> ranked = _engine.RankConfigurations(CapturedSamples);
        Leaderboard.Clear();
        foreach (var entry in ranked)
            Leaderboard.Add(entry);

        BaselineSample ??= CapturedSamples.FirstOrDefault();
        WinningEntry = Leaderboard.FirstOrDefault();
        SelectedComparisonEntry = WinningEntry;

        if (WinningEntry is not null)
        {
            RecommendationSummary = $"Winner: {WinningEntry.Config.Name} ({WinningEntry.OverallFormatted}/100) · " +
                                    $"Fringing {WinningEntry.FringingFormatted} · Ringing Free {WinningEntry.RingingFormatted} · " +
                                    $"Acutance {WinningEntry.AcutanceFormatted} across {WinningEntry.CaptureCount} capture(s).";
        }
    }

    private void SyncServerMetadata()
    {
        _server.CurrentTargetLabel = ActiveCandidate?.Name ?? "Ready — start guided calibration";
        _server.CurrentTargetSubtitle = ActiveCandidate?.ParameterSummary ?? string.Empty;
        _server.CurrentCandidateIndex = SweepCandidates.Count > 0 ? _activeCandidateIndex + 1 : 0;
        _server.TotalCandidates = SweepCandidates.Count;
        _server.CapturedCount = CapturedSamples.Count;
        _server.SessionPhase = CurrentStep.ToString();
        _server.QualityFramedOk = QualityFramedOk;
        _server.QualityFocusOk = QualityFocusOk;
        _server.QualityShutterOk = QualityShutterOk;
        _server.QualityExposureOk = QualityExposureOk;
        _server.QualityStatusText = CaptureGuidanceText;
    }

    private static string BuildQualityGuidance(
        OpticalMetrics metrics,
        CaptureMetadata metadata,
        bool framedOk,
        bool focusOk,
        bool shutterOk,
        bool exposureOk,
        bool allGood)
    {
        if (!framedOk)
            return "Markers missed — frame all 4 colored corner squares inside the photo.";
        if (!focusOk)
            return $"Soft focus ({metrics.FocusConfidence * 100:0}%) — hold steady and tap the text on iPhone.";
        if (!shutterOk)
            return "OLED PWM/refresh banding risk — shoot slightly farther or use 1x Main lens.";
        if (!exposureOk)
            return $"Highlights clipped ({metadata.ExposureTimeSec:0.000}s) — tap target text on iPhone to meter.";
        return allGood
            ? $"Locked ({metrics.OverallScore:0.0}/100) — {metrics.DiagnosticNotes.FirstOrDefault() ?? "Crisp OLED sample."}"
            : "Captured.";
    }

    private static CalibrationCandidateConfig CreateFallbackCandidate() => new()
    {
        Id = "fallback",
        Name = "Active Display Configuration",
        DisplaySettings = new DisplayFontSettings(),
        GlobalSettings = GlobalFontSmoothingSettings.WindowsDefault()
    };

    private static Task InvokeOnUiAsync(Func<Task> action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess())
            return action();
        return disp.InvokeAsync(action).Task.Unwrap();
    }

    private void RaiseCommandStates()
    {
        StartServerCommand.RaiseCanExecuteChanged();
        StopServerCommand.RaiseCanExecuteChanged();
        ApplyHardwareCommand.RaiseCanExecuteChanged();
        RestoreOriginalHardwareCommand.RaiseCanExecuteChanged();
        StartGuidedSessionCommand.RaiseCanExecuteChanged();
        CancelSessionCommand.RaiseCanExecuteChanged();
        FinishSessionToResultsCommand.RaiseCanExecuteChanged();
        StepNextCandidateCommand.RaiseCanExecuteChanged();
        StepPrevCandidateCommand.RaiseCanExecuteChanged();
        ClearSamplesCommand.RaiseCanExecuteChanged();
        ApplyOptimalConfigCommand.RaiseCanExecuteChanged();
        LoadOptimalIntoTunerCommand.RaiseCanExecuteChanged();
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync().ConfigureAwait(false);
        _targetWindow?.Close();
        _targetWindow = null;
    }

    public void Dispose()
    {
        _server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        if (_targetWindow is not null)
        {
            var disp = _targetWindow.Dispatcher;
            if (disp.CheckAccess())
                _targetWindow.Close();
            else
                disp.Invoke(() => _targetWindow?.Close());
            _targetWindow = null;
        }
    }
}
