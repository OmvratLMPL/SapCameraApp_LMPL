using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using SapCameraApp.Helpers;
using SapCameraApp.Models;
using SapCameraApp.Services;

namespace SapCameraApp.ViewModels;

public sealed class MainViewModel : ViewModelBase
{
    private const string Cat = "MainViewModel";

    private readonly ILoggingService _log;
    private readonly ICameraService _camera;
    private readonly IViewerService _viewer;
    private readonly ITelemetryService _telemetryService;
    private readonly IFeatureService _featureService;
    private readonly ICalibrationService _calibrationService;
    private readonly IImageSaveService _imageSaveService;
    private readonly IProfileService _profileService;
    private SapCameraApp.Views.ProfileWindow? _profileWindow;

    private string _ccfPath = string.Empty;
    private string _stateText = "Disconnected";
    private string _cameraInfo = "(not connected)";
    private string _saperaVersion = string.Empty;
    private bool _busy;
    private TelemetrySnapshot _telemetry = TelemetrySnapshot.Empty;

    public MainViewModel(ILoggingService log, ICameraService camera, IViewerService viewer,
                         ITelemetryService telemetry, IFeatureService features, ICalibrationService calibration,
                         IImageSaveService imageSave, IProfileService profile)
    {
        _log = log;
        _camera = camera;
        _viewer = viewer;
        _telemetryService = telemetry;
        _featureService = features;
        _calibrationService = calibration;
        _imageSaveService = imageSave;
        _profileService = profile;
        _camera.StateChanged += OnCameraStateChanged;
        _viewer.StateChanged += OnViewerStateChanged;
        _telemetryService.Updated += OnTelemetryUpdated;

        CameraControl = new CameraControlViewModel(log, features, camera);
        Calibration = new CalibrationViewModel(log, calibration, camera);
        Resolution = new ResolutionViewModel(log, viewer, camera, calibration);
        ImageSave = new ImageSaveViewModel(log, imageSave, camera, viewer);

        SaperaVersion = $"Sapera LT {SaperaHelper.GetVersionString()}";

        BrowseCcfCommand = new RelayCommand(_ => BrowseCcf(), _ => !_busy);
        ConnectCommand = new RelayCommand(async _ => await ConnectAsync(), _ => CanConnect());
        DisconnectCommand = new RelayCommand(async _ => await DisconnectAsync(), _ => CanDisconnect());
        GrabCommand = new RelayCommand(async _ => await GrabAsync(), _ => CanGrab());
        FreezeCommand = new RelayCommand(async _ => await FreezeAsync(), _ => CanFreeze());
        SnapCommand = new RelayCommand(async _ => await SnapAsync(), _ => CanSnap());
        FitToWindowCommand = new RelayCommand(_ => _viewer.Zoom.FitToWindow(), _ => _viewer.IsReady);
        OpenProfileWindowCommand = new RelayCommand(_ => OpenProfileWindow(), _ => _camera.State == CameraConnectionState.Connected);
    }

    public IViewerService Viewer => _viewer;
    public CameraControlViewModel CameraControl { get; }
    public CalibrationViewModel Calibration { get; }
    public ResolutionViewModel Resolution { get; }
    public ImageSaveViewModel ImageSave { get; }

    public RelayCommand BrowseCcfCommand { get; }
    public RelayCommand ConnectCommand { get; }
    public RelayCommand DisconnectCommand { get; }
    public RelayCommand GrabCommand { get; }
    public RelayCommand FreezeCommand { get; }
    public RelayCommand SnapCommand { get; }
    public RelayCommand FitToWindowCommand { get; }
    public RelayCommand OpenProfileWindowCommand { get; }

    /// <summary>
    /// Open the pop-out Line-Profile window. If already open, brings it to the front.
    /// The window owns its own ProfileViewModel and starts/stops <see cref="IProfileService"/>
    /// on its Loaded/Closed events so closing the window stops all CPU work.
    ///
    /// We set Owner = the active main window so the Profile floats above it without
    /// stealing focus permanently. WPF then keeps it always-on-top relative to the owner,
    /// which fixes the "moves cursor onto window → it disappears" behaviour the user saw.
    /// </summary>
    private void OpenProfileWindow()
    {
        if (_profileWindow != null)
        {
            try { _profileWindow.Activate(); _profileWindow.Focus(); } catch { }
            return;
        }

        var pvm = new ProfileViewModel(_log, _profileService, _viewer);
        var win = new SapCameraApp.Views.ProfileWindow(pvm);
        win.Owner = System.Windows.Application.Current?.MainWindow;   // float above the main window
        win.Closed += (_, _) => _profileWindow = null;
        _profileWindow = win;
        win.Show();
    }

    public string SaperaVersion
    {
        get => _saperaVersion;
        private set => SetProperty(ref _saperaVersion, value);
    }

    public string CcfPath
    {
        get => _ccfPath;
        set { if (SetProperty(ref _ccfPath, value)) ConnectCommand.RaiseCanExecuteChanged(); }
    }

    public string StateText
    {
        get => _stateText;
        private set => SetProperty(ref _stateText, value);
    }

    public string CameraInfo
    {
        get => _cameraInfo;
        private set => SetProperty(ref _cameraInfo, value);
    }

    public TelemetrySnapshot Telemetry
    {
        get => _telemetry;
        private set => SetProperty(ref _telemetry, value);
    }

    public bool Busy
    {
        get => _busy;
        private set
        {
            if (SetProperty(ref _busy, value))
                RaiseAllCanExec();
        }
    }

    public ILoggingService Log => _log;

    private bool CanConnect() =>
        !_busy
        && !string.IsNullOrWhiteSpace(_ccfPath)
        && File.Exists(_ccfPath)
        && (_camera.State == CameraConnectionState.Disconnected
            || _camera.State == CameraConnectionState.Error);

    private bool CanDisconnect() =>
        !_busy
        && _camera.State == CameraConnectionState.Connected;

    private bool CanGrab() =>
        !_busy
        && _camera.State == CameraConnectionState.Connected
        && _viewer.IsReady
        && !_viewer.IsGrabbing;

    private bool CanFreeze() =>
        !_busy
        && _viewer.IsGrabbing;

    private bool CanSnap() =>
        !_busy
        && _camera.State == CameraConnectionState.Connected
        && _viewer.IsReady
        && !_viewer.IsGrabbing;

    private void BrowseCcf()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Camera Configuration File",
            Filter = "Camera Configuration (*.ccf;*.cca)|*.ccf;*.cca|All files (*.*)|*.*",
            CheckFileExists = true,
            CheckPathExists = true
        };
        if (!string.IsNullOrWhiteSpace(_ccfPath) && File.Exists(_ccfPath))
            dlg.InitialDirectory = Path.GetDirectoryName(_ccfPath);

        if (dlg.ShowDialog() == true)
        {
            CcfPath = dlg.FileName;
            _log.Info(Cat, $"CCF selected: {dlg.FileName}");
        }
    }

    private async Task ConnectAsync()
    {
        if (Busy) return;
        Busy = true;
        try
        {
            var snap = await _camera.ConnectAsync(_ccfPath).ConfigureAwait(true);
            CameraInfo = BuildCameraInfo(snap);
        }
        catch (Exception ex)
        {
            _log.Error(Cat, $"Connect failed: {ex.Message}", ex);
            MessageBox.Show(
                Application.Current.MainWindow,
                $"Connect failed:\n\n{ex.Message}\n\nSee log panel for details.",
                "SapCameraApp",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally { Busy = false; }
    }

    private async Task DisconnectAsync()
    {
        if (Busy) return;
        Busy = true;
        try
        {
            await _camera.DisconnectAsync().ConfigureAwait(true);
            CameraInfo = "(not connected)";
        }
        catch (Exception ex) { _log.Error(Cat, $"Disconnect failed: {ex.Message}", ex); }
        finally { Busy = false; }
    }

    private async Task GrabAsync()
    {
        if (Busy) return;
        Busy = true;
        try { await _viewer.GrabAsync().ConfigureAwait(true); }
        catch (Exception ex)
        {
            _log.Error(Cat, $"Grab failed: {ex.Message}", ex);
            MessageBox.Show(Application.Current.MainWindow,
                $"Grab failed:\n\n{ex.Message}",
                "SapCameraApp", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { Busy = false; }
    }

    private async Task FreezeAsync()
    {
        if (Busy) return;
        Busy = true;
        try { await _viewer.FreezeAsync().ConfigureAwait(true); }
        catch (Exception ex) { _log.Error(Cat, $"Freeze failed: {ex.Message}", ex); }
        finally { Busy = false; }
    }

    private async Task SnapAsync()
    {
        if (Busy) return;
        Busy = true;
        try { await _viewer.SnapAsync().ConfigureAwait(true); }
        catch (Exception ex) { _log.Error(Cat, $"Snap failed: {ex.Message}", ex); }
        finally { Busy = false; }
    }

    private void OnCameraStateChanged(object? sender, CameraConnectionState s)
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            StateText = s.ToString();
            RaiseAllCanExec();
        }));
    }

    private void OnViewerStateChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(RaiseAllCanExec));
    }

    private void RaiseAllCanExec()
    {
        BrowseCcfCommand.RaiseCanExecuteChanged();
        ConnectCommand.RaiseCanExecuteChanged();
        DisconnectCommand.RaiseCanExecuteChanged();
        GrabCommand.RaiseCanExecuteChanged();
        FreezeCommand.RaiseCanExecuteChanged();
        SnapCommand.RaiseCanExecuteChanged();
        FitToWindowCommand.RaiseCanExecuteChanged();
    }

    private void OnTelemetryUpdated(object? sender, TelemetrySnapshot snap)
    {
        // Fires on the telemetry timer's thread-pool thread. Marshal to UI thread.
        Application.Current?.Dispatcher.BeginInvoke(new Action(() => Telemetry = snap));
    }

    private static string BuildCameraInfo(CameraSnapshot s)
    {
        var cam = s.AcqDeviceOpened
            ? $"{s.CameraServerName} (idx {s.CameraResourceIndex})"
            : "(no GenICam server)";

        return $"Grabber : {s.GrabberServerName} (idx {s.GrabberResourceIndex})\n" +
               $"Label   : {s.AcquisitionLabel}\n" +
               $"FlatFld : {s.FlatFieldAvailable}    Bayer: {s.BayerAvailable}    LUTs: {s.NumLuts}\n" +
               $"\n" +
               $"Camera  : {cam}\n" +
               $"AcqDev  : {(s.AcqDeviceOpened ? "opened" : "NOT opened")}\n" +
               $"Model   : {s.DeviceModelName}\n" +
               $"Serial  : {s.DeviceSerialNumber}\n" +
               $"UserID  : {s.DeviceUserId}\n" +
               $"Counts  : Features={s.FeatureCount}  Events={s.EventCount}  Files={s.FileCount}";
    }
}
