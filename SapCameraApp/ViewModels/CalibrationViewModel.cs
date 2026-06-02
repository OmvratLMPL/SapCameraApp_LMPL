using System;
using System.Threading.Tasks;
using System.Windows;
using SapCameraApp.Helpers;
using SapCameraApp.Models;
using SapCameraApp.Services;

namespace SapCameraApp.ViewModels;

/// <summary>
/// ViewModel for the Calibration card. Mirrors the on-camera GenICam FFC surface
/// exposed by <see cref="ICalibrationService"/>:
///   - <see cref="ModeSelection"/> ("On" / "Off") drives the Mode dropdown.
///   - <see cref="CalibrationTarget"/> is the target gray level (numeric input).
///   - <see cref="CalibrateFpnCommand"/> / <see cref="CalibratePrnuCommand"/> trigger camera commands.
///
/// Mode dropdown is always enabled while the camera is connected and the feature is available.
/// The Target input and the two Calibrate buttons are gated on <see cref="IsModeOn"/>.
/// </summary>
public sealed class CalibrationViewModel : ViewModelBase, IDisposable
{
    private const string Cat = "CalibrationVM";

    private readonly ILoggingService _log;
    private readonly ICalibrationService _service;
    private readonly ICameraService _camera;

    // Two-entry list bound to the Mode ComboBox. Order matters — "Off" first so the
    // default (disconnected/uninit) state shows Off rather than On.
    public string[] ModeOptions { get; } = new[] { "Off", "On" };

    public CalibrationViewModel(ILoggingService log, ICalibrationService service, ICameraService camera)
    {
        _log = log;
        _service = service;
        _camera = camera;
        _service.StateChanged += OnServiceChanged;
        _camera.StateChanged += (_, _) => RefreshAll();

        CalibrateFpnCommand  = new RelayCommand(async _ => await _service.CalibrateFpnAsync(),  _ => CanCalibrate);
        CalibratePrnuCommand = new RelayCommand(async _ => await _service.CalibratePrnuAsync(), _ => CanCalibrate);
    }

    public RelayCommand CalibrateFpnCommand { get; }
    public RelayCommand CalibratePrnuCommand { get; }

    // ──────────────────────────────────────────────────────────────
    // Read-only state surfaced from the service
    // ──────────────────────────────────────────────────────────────

    public bool IsAvailable => _service.IsAvailable;
    public bool IsModeOn => _service.IsModeOn;
    public bool IsBusy => _service.IsBusy;

    public int TargetMin => _service.CalibrationTargetMin;
    public int TargetMax => _service.CalibrationTargetMax;

    public string PhaseText => _service.Phase switch
    {
        CalibrationPhase.Uninitialized => _camera.State == CameraConnectionState.Connected ? "Not supported" : "Disconnected",
        CalibrationPhase.Idle => _service.IsModeOn ? "Correction ON" : "Idle",
        CalibrationPhase.CapturingFpn => "Capturing FPN…",
        CalibrationPhase.CapturingPrnu => "Capturing PRNU…",
        CalibrationPhase.Error => "Error",
        _ => ""
    };

    public string StatusMessage => _service.LastStatusMessage;
    public string PrnuStatusText => string.IsNullOrEmpty(_service.LastPrnuStatus)
        ? "Last PRNU status: —"
        : $"Last PRNU status: {_service.LastPrnuStatus}";

    /// <summary>
    /// Tooltip / hint shown under the dropdown so the user knows which control is gated.
    /// </summary>
    public string ModeHint => _service.IsModeOn
        ? "Mode is ON — Target editable, Capture buttons enabled."
        : "Mode is OFF — turn it ON to capture or change Target.";

    // ──────────────────────────────────────────────────────────────
    // Two-way bindings
    // ──────────────────────────────────────────────────────────────

    /// <summary>Bound to the Mode ComboBox SelectedItem. Maps "On"/"Off" ⇄ bool.</summary>
    public string ModeSelection
    {
        get => _service.IsModeOn ? "On" : "Off";
        set
        {
            bool wantOn = string.Equals(value, "On", StringComparison.OrdinalIgnoreCase);
            if (wantOn != _service.IsModeOn)
            {
                _ = _service.SetModeAsync(wantOn);
                // We don't OnPropertyChanged here — the service will raise StateChanged
                // once the camera confirms, and RefreshAll fires through that path.
            }
        }
    }

    /// <summary>Bound to the Target TextBox. Setter clamps via the service.</summary>
    public int CalibrationTarget
    {
        get => _service.CalibrationTarget;
        set
        {
            if (value != _service.CalibrationTarget)
                _ = _service.SetCalibrationTargetAsync(value);
        }
    }

    // ──────────────────────────────────────────────────────────────
    // Command enable predicates
    // ──────────────────────────────────────────────────────────────

    private bool Connected => _camera.State == CameraConnectionState.Connected;
    private bool Idle => _service.Phase == CalibrationPhase.Idle;
    private bool CanCalibrate => Connected && _service.IsAvailable && _service.IsModeOn && Idle && !_service.IsBusy;

    // ──────────────────────────────────────────────────────────────
    // Event plumbing
    // ──────────────────────────────────────────────────────────────

    private void OnServiceChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshAll));
    }

    private void RefreshAll()
    {
        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(IsModeOn));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(TargetMin));
        OnPropertyChanged(nameof(TargetMax));
        OnPropertyChanged(nameof(PhaseText));
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(PrnuStatusText));
        OnPropertyChanged(nameof(ModeHint));
        OnPropertyChanged(nameof(ModeSelection));
        OnPropertyChanged(nameof(CalibrationTarget));
        CalibrateFpnCommand.RaiseCanExecuteChanged();
        CalibratePrnuCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        try { _service.StateChanged -= OnServiceChanged; } catch { }
    }
}
