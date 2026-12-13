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

public sealed class CameraOptimizerViewModel : ObservableObject, IAsyncDisposable, IDisposable
{
    private readonly MainViewModel _parent;
    private readonly IFontRegistryService _registryService;
    private readonly IDdcCiMonitorService _ddcService;
    private readonly IUsbIphoneImporter _usbImporter;
    private readonly LocalCertificateAuthorityService _caService;
    private readonly OpticalReadabilityAnalyzer _analyzer;
    private readonly CalibrationOptimizerEngine _optimizer;
    private readonly PhoneCameraServer _server;

    private OpticalTargetWindow? _targetWindow;
    private CancellationTokenSource? _sweepCts;
    private TaskCompletionSource<PhoneCaptureReceivedEventArgs>? _awaitingCaptureTcs;
    private long? _awaitingTriggerId;

    private WizardStep _currentStep = WizardStep.Connect;
    private bool _isServerRunning;
    private bool _useHttpsQr = true;
    private bool _showCaProfileQr;
    private string _httpUrl = "Starting...";
    private string _httpsUrl = "Starting...";
    private BitmapImage? _qrCodeBitmap;
    private string _phoneConnectionText = "Waiting for iPhone to scan QR code...";
    private string _phoneActiveLens = "Not connected";

    // Local Windows CNG CA lifecycle (installable & removable directly in wizard)
    private bool _isWindowsCaTrusted;
    private string _caTrustStatusText = "Checking Local CA trust status...";
    private bool _autoRemoveCaOnExit;

    // USB WPD status (secondary/fallback photo pull)
    private bool _isUsbUnlocked;
    private string _usbStatusText = "Checking USB iPhone connection...";

    // Live alignment telemetry from iPhone HUD
    private bool _isPhoneConnected;
    private bool _isPhoneAligned;
    private bool _alignFrameOk;
    private bool _alignDistanceOk;
    private bool _alignLevelOk;
    private bool _alignFocusOk;
    private bool _alignSteadyOk;
    private string _alignGuidanceText = "Scan the QR code with your iPhone, then point it at the 4 colored corner markers";
    private BitmapImage? _livePhonePreviewBitmap;
    private bool _isPhoneRecording;
    private int _recordedVideosCount;

    private MonitorHardwareSettings _originalHardware = new();
    private MonitorHardwareSettings _draftHardware = new();
    private bool _includeHardwareInSweep = true;
    private SweepPreset _selectedSweepPreset = SweepPreset.QuickOledSweep;
    private int _activeCandidateIndex;
    private bool _isSweepRunning;
    private string _sweepStatusText = "Ready — line up your iPhone until all 5 indicators turn green.";
    private double _sweepProgressPercent;
    private string _sweepStepSummary = string.Empty;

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
                RefreshCaTrustStatus();
                SyncServerAndTargetWindow();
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

    public bool IsServerRunning
    {
        get => _isServerRunning;
        private set
        {
            if (SetProperty(ref _isServerRunning, value))
            {
                RaiseCommands();
            }
        }
    }

    public bool UseHttpsQr
    {
        get => _useHttpsQr;
        set
        {
            if (SetProperty(ref _useHttpsQr, value))
            {
                RefreshQrCode();
            }
        }
    }

    public bool ShowCaProfileQr
    {
        get => _showCaProfileQr;
        set
        {
            if (SetProperty(ref _showCaProfileQr, value))
            {
                OnPropertyChanged(nameof(ActiveQrUrl));
                OnPropertyChanged(nameof(ActiveQrModeLabel));
                RefreshQrCode();
            }
        }
    }

    public string HttpUrl
    {
        get => _httpUrl;
        private set => SetProperty(ref _httpUrl, value);
    }

    public string HttpsUrl
    {
        get => _httpsUrl;
        private set
        {
            if (SetProperty(ref _httpsUrl, value))
            {
                OnPropertyChanged(nameof(ActiveQrUrl));
            }
        }
    }

    public BitmapImage? QrCodeBitmap
    {
        get => _qrCodeBitmap;
        private set => SetProperty(ref _qrCodeBitmap, value);
    }

    public string ActiveQrUrl => ShowCaProfileQr
        ? (IsServerRunning ? $"{HttpUrl}/ca.mobileconfig" : HttpUrl)
        : (UseHttpsQr ? HttpsUrl : HttpUrl);

    public string ActiveQrModeLabel => ShowCaProfileQr
        ? "iPhone 1-Time CA Profile QR (HTTP)"
        : "Guided Camera HUD QR (HTTPS)";

    public bool IsWindowsCaTrusted
    {
        get => _isWindowsCaTrusted;
        private set
        {
            if (SetProperty(ref _isWindowsCaTrusted, value))
            {
                RaiseCommands();
            }
        }
    }

    public string CaTrustStatusText
    {
        get => _caTrustStatusText;
        private set => SetProperty(ref _caTrustStatusText, value);
    }

    public bool AutoRemoveCaOnExit
    {
        get => _autoRemoveCaOnExit;
        set => SetProperty(ref _autoRemoveCaOnExit, value);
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

    public string PhoneConnectionText
    {
        get => _phoneConnectionText;
        private set => SetProperty(ref _phoneConnectionText, value);
    }

    public string PhoneActiveLens
    {
        get => _phoneActiveLens;
        private set => SetProperty(ref _phoneActiveLens, value);
    }

    public bool IsPhoneConnected
    {
        get => _isPhoneConnected;
        private set => SetProperty(ref _isPhoneConnected, value);
    }

    public bool IsPhoneAligned
    {
        get => _isPhoneAligned;
        private set => SetProperty(ref _isPhoneAligned, value);
    }

    public bool AlignFrameOk
    {
        get => _alignFrameOk;
        private set => SetProperty(ref _alignFrameOk, value);
    }

    public bool AlignDistanceOk
    {
        get => _alignDistanceOk;
        private set => SetProperty(ref _alignDistanceOk, value);
    }

    public bool AlignLevelOk
    {
        get => _alignLevelOk;
        private set => SetProperty(ref _alignLevelOk, value);
    }

    public bool AlignFocusOk
    {
        get => _alignFocusOk;
        private set => SetProperty(ref _alignFocusOk, value);
    }

    public bool AlignSteadyOk
    {
        get => _alignSteadyOk;
        private set => SetProperty(ref _alignSteadyOk, value);
    }

    public string AlignGuidanceText
    {
        get => _alignGuidanceText;
        private set => SetProperty(ref _alignGuidanceText, value);
    }

    public BitmapImage? LivePhonePreviewBitmap
    {
        get => _livePhonePreviewBitmap;
        private set => SetProperty(ref _livePhonePreviewBitmap, value);
    }

    public bool IsPhoneRecording
    {
        get => _isPhoneRecording;
        private set => SetProperty(ref _isPhoneRecording, value);
    }

    public int RecordedVideosCount
    {
        get => _recordedVideosCount;
        private set => SetProperty(ref _recordedVideosCount, value);
    }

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
                SyncServerAndTargetWindow();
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

    public bool IsSweepRunning
    {
        get => _isSweepRunning;
        private set
        {
            if (SetProperty(ref _isSweepRunning, value))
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
    public RelayCommand StartServerCommand { get; }
    public RelayCommand StopServerCommand { get; }
    public RelayCommand InstallLocalCaCommand { get; }
    public RelayCommand RemoveLocalCaCommand { get; }
    public RelayCommand RefreshUsbStatusCommand { get; }
    public RelayCommand ReadHardwareCommand { get; }
    public RelayCommand ApplyHardwareCommand { get; }
    public RelayCommand RestoreOriginalHardwareCommand { get; }
    public RelayCommand OpenTargetWindowCommand { get; }
    public RelayCommand RunAutoSweepCommand { get; }
    public RelayCommand StartGuidedSweepCommand { get; }
    public RelayCommand CancelSweepCommand { get; }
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
        MainViewModel parent,
        IFontRegistryService registryService,
        IDdcCiMonitorService ddcService,
        IUsbIphoneImporter? usbImporter = null,
        LocalCertificateAuthorityService? caService = null)
    {
        _parent = parent;
        _registryService = registryService;
        _ddcService = ddcService;
        _usbImporter = usbImporter ?? new UsbIphoneImporter();
        _caService = caService ?? new LocalCertificateAuthorityService();
        _analyzer = new OpticalReadabilityAnalyzer();
        _optimizer = new CalibrationOptimizerEngine();
        _server = new PhoneCameraServer(caService: _caService);

        _server.PhotoCaptured += Server_PhotoCaptured;
        _server.HeartbeatReceived += Server_HeartbeatReceived;
        _server.TelemetryReceived += Server_TelemetryReceived;
        _server.RemoteSweepRequested += Server_RemoteSweepRequested;
        _server.VideoRecorded += Server_VideoRecorded;

        StartServerCommand = new RelayCommand(() => _ = StartServerAsync(), () => !IsServerRunning);
        StopServerCommand = new RelayCommand(() => _ = StopServerAsync(), () => IsServerRunning);
        InstallLocalCaCommand = new RelayCommand(() => _ = InstallLocalCaAsync());
        RemoveLocalCaCommand = new RelayCommand(() => _ = RemoveLocalCaAsync());
        RefreshUsbStatusCommand = new RelayCommand(() => _ = RefreshUsbStatusAsync());
        ReadHardwareCommand = new RelayCommand(() => _ = ReadHardwareAsync());
        ApplyHardwareCommand = new RelayCommand(() => _ = ApplyHardwareAsync(), () => DraftHardware.IsSupported);
        RestoreOriginalHardwareCommand = new RelayCommand(() => _ = RestoreOriginalHardwareAsync(), () => OriginalHardware.IsSupported);
        OpenTargetWindowCommand = new RelayCommand(OpenOrUpdateTargetWindow);
        RunAutoSweepCommand = new RelayCommand(() => _ = RunAutoSweepAsync(), () => !IsSweepRunning && SweepCandidates.Count > 0);
        StartGuidedSweepCommand = new RelayCommand(() =>
        {
            CurrentStep = WizardStep.Capture;
            _ = RunAutoSweepAsync();
        }, () => !IsSweepRunning && SweepCandidates.Count > 0);
        CancelSweepCommand = new RelayCommand(CancelSweep, () => IsSweepRunning);
        StepNextCandidateCommand = new RelayCommand(() => _ = StepCandidateAsync(1), () => !IsSweepRunning && ActiveCandidateIndex < SweepCandidates.Count - 1);
        StepPrevCandidateCommand = new RelayCommand(() => _ = StepCandidateAsync(-1), () => !IsSweepRunning && ActiveCandidateIndex > 0);
        ImportFromUsbIphoneCommand = new RelayCommand(() => _ = ImportFromUsbIphoneAsync());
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

        RefreshCaTrustStatus();
        RebuildSweepCandidates();
    }

    public void RefreshCaTrustStatus()
    {
        bool trusted = _caService.IsCaTrustedInWindowsStore();
        IsWindowsCaTrusted = trusted;
        CaTrustStatusText = trusted
            ? "Windows Local CA Trusted (CNG Non-Exportable · Restricted to LAN/USB Subnets Only)"
            : "Local CA Not Yet in Windows Root Store — click 'Install Local CA (Windows)' to trust local HTTPS";
    }

    public async Task InstallLocalCaAsync()
    {
        bool ok = _caService.InstallCaIntoWindowsStore(out string msg);
        RefreshCaTrustStatus();
        SweepStatusText = msg;

        if (ok && IsServerRunning)
        {
            await StopServerAsync();
            await StartServerAsync();
        }
    }

    public async Task RemoveLocalCaAsync()
    {
        if (IsServerRunning)
        {
            await StopServerAsync();
        }

        _caService.UninstallCaAndDestroyKeys(out string msg);
        RefreshCaTrustStatus();
        SweepStatusText = msg;
    }

    public async Task RefreshUsbStatusAsync()
    {
        UsbIphoneStatus status = await _usbImporter.ProbeStatusAsync();
        IsUsbUnlocked = status.IsUnlocked;
        UsbStatusText = status.StatusMessage;
    }

    public async Task OnMonitorChangedAsync()
    {
        OnPropertyChanged(nameof(SelectedMonitor));
        await ReadHardwareAsync();
        RebuildSweepCandidates();
    }

    public async Task StartServerAsync()
    {
        if (IsServerRunning) return;
        try
        {
            await _server.StartAsync();
            IsServerRunning = true;
            HttpUrl = _server.PreferredHttpUrl;
            HttpsUrl = _server.PreferredHttpsUrl;
            RefreshQrCode();
            SyncServerAndTargetWindow();
            RefreshCaTrustStatus();
            SweepStatusText = $"Ready — scan QR code on your iPhone ({ActiveQrUrl}).";
        }
        catch (Exception ex)
        {
            SweepStatusText = $"Could not start iPhone server: {ex.Message}";
        }
    }

    public async Task StopServerAsync()
    {
        await _server.DisposeAsync();
        IsServerRunning = false;
        IsPhoneConnected = false;
        HttpUrl = "Stopped";
        HttpsUrl = "Stopped";
        QrCodeBitmap = null;
        PhoneConnectionText = "Server stopped";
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
        SyncServerAndTargetWindow();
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

    public async Task StepCandidateAsync(int delta)
    {
        if (SweepCandidates.Count == 0) return;
        ActiveCandidateIndex = Math.Clamp(ActiveCandidateIndex + delta, 0, SweepCandidates.Count - 1);
        CalibrationCandidateConfig? cand = ActiveCandidate;
        if (cand is null) return;

        if (_parent.SelectedMonitor is not null)
        {
            _registryService.ApplyDisplaySettings(_parent.SelectedMonitor.DisplayKey, cand.DisplaySettings);
            _registryService.ApplyGlobalSmoothing(cand.GlobalSettings);
        }
        if (cand.HardwareSettings is { IsSupported: true } hw && _parent.SelectedMonitor is not null)
        {
            DraftHardware.CopyFrom(hw);
            await _ddcService.ApplyHardwareSettingsAsync(_parent.SelectedMonitor.DisplayKey, hw);
        }

        SweepStatusText = $"Showing [{ActiveCandidateIndex + 1}/{SweepCandidates.Count}]: {cand.Name}. Tap Photo or Record on your iPhone.";
    }

    public async Task RunAutoSweepAsync()
    {
        if (IsSweepRunning || SweepCandidates.Count == 0 || _parent.SelectedMonitor is null) return;
        if (!IsServerRunning)
        {
            await StartServerAsync();
        }

        CurrentStep = WizardStep.Capture;
        MonitorInfoModel monitor = _parent.SelectedMonitor;
        DisplayFontSettings savedOs = monitor.AppliedSettings.Clone();
        GlobalFontSmoothingSettings savedGlobal = _parent.GlobalAppliedSettings.Clone();
        MonitorHardwareSettings savedHw = OriginalHardware.Clone();

        _sweepCts = new CancellationTokenSource();
        CancellationToken ct = _sweepCts.Token;
        IsSweepRunning = true;
        SweepProgressPercent = 0;

        try
        {
            int capturedDuringSweep = 0;

            for (int i = 0; i < SweepCandidates.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                ActiveCandidateIndex = i;
                CalibrationCandidateConfig cand = SweepCandidates[i];
                SweepStepSummary = $"Config {i + 1} of {SweepCandidates.Count}";
                SweepProgressPercent = (i * 100.0) / SweepCandidates.Count;

                if (IsPhoneConnected && !IsPhoneAligned)
                {
                    SweepStatusText = $"[{i + 1}/{SweepCandidates.Count}] Hold iPhone steady on the 4 markers until green...";
                    for (int waitMs = 0; waitMs < 4000 && !IsPhoneAligned; waitMs += 200)
                    {
                        ct.ThrowIfCancellationRequested();
                        await Task.Delay(200, ct);
                    }
                }

                SweepStatusText = $"[{i + 1}/{SweepCandidates.Count}] Testing {cand.Name}...";
                _server.UpdateActiveTarget(
                    cand.Id,
                    cand.Name,
                    $"Capturing {i + 1}/{SweepCandidates.Count}",
                    activeStep: 3,
                    progressText: $"{i + 1} of {SweepCandidates.Count}");

                _registryService.ApplyDisplaySettings(monitor.DisplayKey, cand.DisplaySettings);
                _registryService.ApplyGlobalSmoothing(cand.GlobalSettings);

                if (IncludeHardwareInSweep && cand.HardwareSettings is { IsSupported: true } hw)
                {
                    DraftHardware.CopyFrom(hw);
                    await _ddcService.ApplyHardwareSettingsAsync(monitor.DisplayKey, hw, ct);
                }

                _targetWindow?.UpdateTargetConfig(cand, monitor);

                await Task.Delay(1050, ct);

                long triggerId = _server.QueueRemoteCaptureTrigger(cand.Id, cand.Name);
                _awaitingTriggerId = triggerId;
                _awaitingCaptureTcs = new TaskCompletionSource<PhoneCaptureReceivedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

                SweepStatusText = $"[{i + 1}/{SweepCandidates.Count}] Capturing from iPhone: {cand.Name}...";

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(14));
                try
                {
                    await _awaitingCaptureTcs.Task.WaitAsync(timeoutCts.Token);
                    capturedDuringSweep++;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    SweepStatusText = $"[{i + 1}/{SweepCandidates.Count}] Timed out waiting for iPhone frame.";
                }
            }

            SweepProgressPercent = 100;

            if (BestEntry is not null && capturedDuringSweep > 0)
            {
                SweepStatusText = $"Sweep complete! Best score: {BestEntry.Config.Name} ({BestEntry.OverallFormatted}/100).";
                CurrentStep = WizardStep.Results;
            }
            else
            {
                SweepStatusText = "Sweep finished without captures — make sure the iPhone Camera HUD is open on HTTPS, then try again.";
            }
        }
        catch (OperationCanceledException)
        {
            SweepStatusText = "Sweep cancelled.";
        }
        finally
        {
            _awaitingCaptureTcs = null;
            _awaitingTriggerId = null;
            _server.ClearPendingTriggers();
            _server.UpdateActiveTarget("idle", "Sweep Complete", "Idle", activeStep: (int)CurrentStep + 1);

            _registryService.ApplyDisplaySettings(monitor.DisplayKey, savedOs);
            _registryService.ApplyGlobalSmoothing(savedGlobal);
            if (savedHw.IsSupported)
            {
                DraftHardware.CopyFrom(savedHw);
                await _ddcService.ApplyHardwareSettingsAsync(monitor.DisplayKey, savedHw);
            }

            IsSweepRunning = false;
            _sweepCts.Dispose();
            _sweepCts = null;
        }
    }

    public void CancelSweep()
    {
        _sweepCts?.Cancel();
    }

    public async Task ImportFromUsbIphoneAsync()
    {
        try
        {
            SweepStatusText = "Scanning USB iPhone photos...";
            IReadOnlyList<string> paths = await _usbImporter.ImportRecentPhotosAsync(maxCount: 8);
            if (paths.Count == 0)
            {
                SweepStatusText = "No photos found on iPhone.";
                return;
            }
            await AnalyzeAndAddFilesAsync(paths, "USB iPhone");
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

    private async Task AnalyzeAndAddFilesAsync(IEnumerable<string> paths, string sourceLabel, string? forcedConfigId = null, string? liveLensHint = null)
    {
        int added = 0;
        foreach (string path in paths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                var (metrics, metadata, thumb) = await Task.Run(() => _analyzer.AnalyzeFile(path, sourceLabel, liveLensHint));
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
    }

    public void ClearSamples()
    {
        CapturedSamples.Clear();
        Leaderboard.Clear();
        BestEntry = null;
        SelectedComparisonEntry = null;
        BaselineSample = null;
        RecordedVideosCount = 0;
        RecommendationSummary = "Capture at least 2 configurations to calculate the best human-eye settings.";
        RaiseCommands();
    }

    public async Task ApplyOptimalConfigAsync()
    {
        if (BestEntry is null || _parent.SelectedMonitor is null) return;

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

    private void Server_PhotoCaptured(object? sender, PhoneCaptureReceivedEventArgs e)
    {
        Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            await AnalyzeAndAddFilesAsync([e.FilePath], e.CaptureMode, e.ConfigId, e.LensLabel);

            if (_awaitingCaptureTcs is not null &&
                (!e.TriggerId.HasValue || !_awaitingTriggerId.HasValue || e.TriggerId == _awaitingTriggerId))
            {
                _awaitingCaptureTcs.TrySetResult(e);
            }
        });
    }

    private void Server_HeartbeatReceived(object? sender, PhoneHeartbeatEventArgs e)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            PhoneConnectionText = $"Connected: {e.DeviceName} ({e.Mode})";
            PhoneActiveLens = e.ActiveLens;
        });
    }

    private void Server_TelemetryReceived(object? sender, PhoneAlignmentTelemetry t)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            IsPhoneConnected = true;
            IsPhoneAligned = t.IsAligned;
            AlignFrameOk = t.FrameOk;
            AlignDistanceOk = t.DistanceOk;
            AlignLevelOk = t.LevelOk;
            AlignFocusOk = t.FocusOk;
            AlignSteadyOk = t.SteadyOk;
            AlignGuidanceText = t.GuidanceText;
            PhoneActiveLens = t.ActiveLens;
            IsPhoneRecording = t.IsRecording;

            if (!string.IsNullOrEmpty(t.PreviewJpegBase64))
            {
                try
                {
                    byte[] bytes = Convert.FromBase64String(t.PreviewJpegBase64);
                    using var ms = new MemoryStream(bytes);
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    LivePhonePreviewBitmap = bmp;
                }
                catch
                {
                    // Ignore malformed preview frame.
                }
            }

            if (CurrentStep == WizardStep.Connect)
            {
                CurrentStep = WizardStep.Align;
            }
        });
    }

    private void Server_RemoteSweepRequested(object? sender, string lens)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            PhoneActiveLens = lens;
            if (!IsSweepRunning)
            {
                CurrentStep = WizardStep.Capture;
                _ = RunAutoSweepAsync();
            }
        });
    }

    private void Server_VideoRecorded(object? sender, PhoneVideoRecordedEventArgs e)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            RecordedVideosCount++;
            SweepStatusText = $"Saved iPhone recording ({Path.GetFileName(e.FilePath)}) + analyzed video keyframes.";
            if (Leaderboard.Count > 0 && !IsSweepRunning)
            {
                CurrentStep = WizardStep.Results;
            }
        });
    }

    private void SyncServerAndTargetWindow()
    {
        CalibrationCandidateConfig? cand = ActiveCandidate;
        if (cand is not null)
        {
            _server.UpdateActiveTarget(
                cand.Id,
                cand.Name,
                IsSweepRunning ? "Running" : CurrentStep.ToString(),
                activeStep: (int)CurrentStep + 1,
                progressText: IsSweepRunning ? $"{ActiveCandidateIndex + 1} of {SweepCandidates.Count}" : string.Empty,
                latestScoreText: BestEntry is not null ? $"{BestEntry.OverallFormatted}/100" : string.Empty);

            _targetWindow?.UpdateTargetConfig(cand, _parent.SelectedMonitor);
        }
    }

    private void RefreshQrCode()
    {
        if (!IsServerRunning)
        {
            QrCodeBitmap = null;
            return;
        }

        string url = ActiveQrUrl;
        QrCodeBitmap = PhoneCameraServer.GenerateQrCode(url);
        OnPropertyChanged(nameof(ActiveQrUrl));
    }

    private void RaiseCommands()
    {
        StartServerCommand.RaiseCanExecuteChanged();
        StopServerCommand.RaiseCanExecuteChanged();
        InstallLocalCaCommand.RaiseCanExecuteChanged();
        RemoveLocalCaCommand.RaiseCanExecuteChanged();
        RefreshUsbStatusCommand.RaiseCanExecuteChanged();
        ApplyHardwareCommand.RaiseCanExecuteChanged();
        RestoreOriginalHardwareCommand.RaiseCanExecuteChanged();
        RunAutoSweepCommand.RaiseCanExecuteChanged();
        StartGuidedSweepCommand.RaiseCanExecuteChanged();
        CancelSweepCommand.RaiseCanExecuteChanged();
        StepNextCandidateCommand.RaiseCanExecuteChanged();
        StepPrevCandidateCommand.RaiseCanExecuteChanged();
        ClearSamplesCommand.RaiseCanExecuteChanged();
        ApplyOptimalConfigCommand.RaiseCanExecuteChanged();
        LoadOptimalIntoTunerCommand.RaiseCanExecuteChanged();
    }

    public async ValueTask DisposeAsync()
    {
        _sweepCts?.Cancel();
        _targetWindow?.Close();
        await _server.DisposeAsync();
        if (AutoRemoveCaOnExit)
        {
            _caService.UninstallCaAndDestroyKeys(out _);
        }
    }

    public void Dispose()
    {
        _sweepCts?.Cancel();
        _targetWindow?.Close();
        _server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        if (AutoRemoveCaOnExit)
        {
            _caService.UninstallCaAndDestroyKeys(out _);
        }
    }
}
