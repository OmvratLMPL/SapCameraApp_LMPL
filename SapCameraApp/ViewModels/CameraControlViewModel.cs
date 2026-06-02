using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SapCameraApp.Helpers;
using SapCameraApp.Models;
using SapCameraApp.Services;

namespace SapCameraApp.ViewModels;

/// <summary>
/// ViewModel for the CAMERA CONTROL panel. Three feature rows (Gain, BlackLevel, ExposureTime),
/// each with: live-debounced slider, pending-text + Apply, range, current readback.
///
/// Feedback-loop protection: when <see cref="IFeatureService.FeatureChanged"/> fires (either
/// from our own write or the periodic 1s re-read), we set <c>_suppressDebounceWrite</c> while
/// updating the slider so the setter doesn't schedule another write.
/// </summary>
public sealed class CameraControlViewModel : ViewModelBase, IDisposable
{
    private const string Cat = "CameraControlVM";
    private const int DebounceMs = 150;

    private readonly ILoggingService _log;
    private readonly IFeatureService _features;
    private readonly ICameraService _camera;

    private CameraFeatureInfo _gain = CameraFeatureInfo.NotAvailable("Gain");
    private CameraFeatureInfo _blackLevel = CameraFeatureInfo.NotAvailable("BlackLevel");
    private CameraFeatureInfo _exposureTime = CameraFeatureInfo.NotAvailable("ExposureTime");

    private double _gainSlider;
    private double _blackLevelSlider;
    private double _exposureTimeSlider;

    private string _gainText = "0";
    private string _blackLevelText = "0";
    private string _exposureTimeText = "0";

    private bool _suppressDebounceWrite;
    private CancellationTokenSource? _gainDebounceCts;
    private CancellationTokenSource? _blackLevelDebounceCts;
    private CancellationTokenSource? _exposureTimeDebounceCts;
    private bool _busy;

    public CameraControlViewModel(ILoggingService log, IFeatureService features, ICameraService camera)
    {
        _log = log;
        _features = features;
        _camera = camera;
        _features.FeatureChanged += OnFeatureChanged;
        _camera.StateChanged += (_, _) => OnAllCommandsCanExecChanged();

        ApplyGainCommand = new RelayCommand(async _ => await ApplyFromTextAsync("Gain"), _ => CanApply(_gain));
        ApplyBlackLevelCommand = new RelayCommand(async _ => await ApplyFromTextAsync("BlackLevel"), _ => CanApply(_blackLevel));
        ApplyExposureTimeCommand = new RelayCommand(async _ => await ApplyFromTextAsync("ExposureTime"), _ => CanApply(_exposureTime));

        ResetCommand = new RelayCommand(async _ => await ResetAsync(), _ => CanReset());
        ReloadCommand = new RelayCommand(async _ => await ReloadAsync(), _ => CanReload());
        SaveSettingsCommand = new RelayCommand(async _ => await SaveSettingsAsync(), _ => CanSaveLoad());
        LoadSettingsCommand = new RelayCommand(async _ => await LoadSettingsAsync(), _ => CanSaveLoad());

        // Seed from whatever the service already knows (handles late VM construction).
        ApplyInfo("Gain", _features.Gain);
        ApplyInfo("BlackLevel", _features.BlackLevel);
        ApplyInfo("ExposureTime", _features.ExposureTime);
    }

    public RelayCommand ApplyGainCommand { get; }
    public RelayCommand ApplyBlackLevelCommand { get; }
    public RelayCommand ApplyExposureTimeCommand { get; }
    public RelayCommand ResetCommand { get; }
    public RelayCommand ReloadCommand { get; }
    public RelayCommand SaveSettingsCommand { get; }
    public RelayCommand LoadSettingsCommand { get; }

    // ----------- Gain bindings -----------
    public bool GainAvailable => _gain.IsAvailable;
    public bool GainWritable  => _gain.IsWritable;
    public double GainMin     => _gain.Min;
    public double GainMax     => _gain.Max;
    public double GainCurrent => _gain.Current;
    public string GainUnit    => _gain.Unit;
    public string GainRangeLabel => _gain.IsAvailable ? $"({_gain.Min:F2} – {_gain.Max:F2}{(string.IsNullOrEmpty(_gain.Unit) ? "" : " " + _gain.Unit)})" : "(not available on this camera)";
    public string GainCurrentLabel => _gain.IsAvailable ? $"Current: {_gain.Current:F3}{(string.IsNullOrEmpty(_gain.Unit) ? "" : " " + _gain.Unit)}" : "";

    public double GainSliderValue
    {
        get => _gainSlider;
        set
        {
            if (!SetProperty(ref _gainSlider, value)) return;
            if (_suppressDebounceWrite) return;
            UpdateText(ref _gainText, value, nameof(GainText));
            DebounceWrite("Gain", value, ref _gainDebounceCts, v => _features.SetGainAsync(v));
        }
    }

    public string GainText
    {
        get => _gainText;
        set => SetProperty(ref _gainText, value);
    }

    // ----------- BlackLevel bindings -----------
    public bool BlackLevelAvailable => _blackLevel.IsAvailable;
    public bool BlackLevelWritable  => _blackLevel.IsWritable;
    public double BlackLevelMin     => _blackLevel.Min;
    public double BlackLevelMax     => _blackLevel.Max;
    public double BlackLevelCurrent => _blackLevel.Current;
    public string BlackLevelRangeLabel => _blackLevel.IsAvailable ? $"({_blackLevel.Min:F2} – {_blackLevel.Max:F2}{(string.IsNullOrEmpty(_blackLevel.Unit) ? "" : " " + _blackLevel.Unit)})" : "(not available on this camera)";
    public string BlackLevelCurrentLabel => _blackLevel.IsAvailable ? $"Current: {_blackLevel.Current:F3}{(string.IsNullOrEmpty(_blackLevel.Unit) ? "" : " " + _blackLevel.Unit)}" : "";

    public double BlackLevelSliderValue
    {
        get => _blackLevelSlider;
        set
        {
            if (!SetProperty(ref _blackLevelSlider, value)) return;
            if (_suppressDebounceWrite) return;
            UpdateText(ref _blackLevelText, value, nameof(BlackLevelText));
            DebounceWrite("BlackLevel", value, ref _blackLevelDebounceCts, v => _features.SetBlackLevelAsync(v));
        }
    }

    public string BlackLevelText
    {
        get => _blackLevelText;
        set => SetProperty(ref _blackLevelText, value);
    }

    // ----------- ExposureTime bindings -----------
    public bool ExposureTimeAvailable => _exposureTime.IsAvailable;
    public bool ExposureTimeWritable  => _exposureTime.IsWritable;
    public double ExposureTimeMin     => _exposureTime.Min;
    public double ExposureTimeMax     => _exposureTime.Max;
    public double ExposureTimeCurrent => _exposureTime.Current;
    public string ExposureTimeRangeLabel => _exposureTime.IsAvailable ? $"({_exposureTime.Min:F2} – {_exposureTime.Max:F2}{(string.IsNullOrEmpty(_exposureTime.Unit) ? "" : " " + _exposureTime.Unit)})" : "(not available on this camera)";
    public string ExposureTimeCurrentLabel => _exposureTime.IsAvailable ? $"Current: {_exposureTime.Current:F3}{(string.IsNullOrEmpty(_exposureTime.Unit) ? "" : " " + _exposureTime.Unit)}" : "";

    public double ExposureTimeSliderValue
    {
        get => _exposureTimeSlider;
        set
        {
            if (!SetProperty(ref _exposureTimeSlider, value)) return;
            if (_suppressDebounceWrite) return;
            UpdateText(ref _exposureTimeText, value, nameof(ExposureTimeText));
            DebounceWrite("ExposureTime", value, ref _exposureTimeDebounceCts, v => _features.SetExposureTimeAsync(v));
        }
    }

    public string ExposureTimeText
    {
        get => _exposureTimeText;
        set => SetProperty(ref _exposureTimeText, value);
    }

    public bool Busy { get => _busy; private set { if (SetProperty(ref _busy, value)) OnAllCommandsCanExecChanged(); } }

    // ----------- impl -----------

    private void DebounceWrite(string name, double value, ref CancellationTokenSource? cts,
        Func<double, Task> writer)
    {
        cts?.Cancel();
        var newCts = new CancellationTokenSource();
        cts = newCts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DebounceMs, newCts.Token).ConfigureAwait(false);
                await writer(value).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { /* superseded — expected */ }
            catch (Exception ex)
            {
                _log.Warn(Cat, $"Live set {name}={value} failed: {ex.Message}");
            }
        });
    }

    private async Task ApplyFromTextAsync(string feature)
    {
        if (Busy) return;
        string text = feature switch
        {
            "Gain"         => _gainText,
            "BlackLevel"   => _blackLevelText,
            "ExposureTime" => _exposureTimeText,
            _ => ""
        };
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double v) &&
            !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
        {
            _log.Warn(Cat, $"Apply {feature}: '{text}' is not a number");
            return;
        }

        Busy = true;
        try
        {
            switch (feature)
            {
                case "Gain":         await _features.SetGainAsync(v).ConfigureAwait(true); break;
                case "BlackLevel":   await _features.SetBlackLevelAsync(v).ConfigureAwait(true); break;
                case "ExposureTime": await _features.SetExposureTimeAsync(v).ConfigureAwait(true); break;
            }
        }
        finally { Busy = false; }
    }

    private async Task ResetAsync()
    {
        if (Busy) return;
        Busy = true;
        try { await _features.ResetToInitialAsync().ConfigureAwait(true); }
        catch (Exception ex) { _log.Error(Cat, "Reset failed", ex); }
        finally { Busy = false; }
    }

    private async Task ReloadAsync()
    {
        if (Busy) return;
        Busy = true;
        try { await _features.ReloadAsync().ConfigureAwait(true); }
        catch (Exception ex) { _log.Error(Cat, "Reload failed", ex); }
        finally { Busy = false; }
    }

    private bool CanApply(CameraFeatureInfo f) =>
        !_busy
        && f.IsAvailable && f.IsWritable
        && _camera.State == CameraConnectionState.Connected;

    private bool CanReset() =>
        !_busy
        && _camera.State == CameraConnectionState.Connected
        && (_gain.IsWritable || _blackLevel.IsWritable || _exposureTime.IsWritable);

    private bool CanReload() =>
        !_busy
        && _camera.State == CameraConnectionState.Connected;

    private bool CanSaveLoad() =>
        !_busy
        && _camera.State == CameraConnectionState.Connected
        && _camera.AcqDevice != null;

    private async Task SaveSettingsAsync()
    {
        if (Busy) return;
        var dlg = new SaveFileDialog
        {
            Title = "Save Camera Settings",
            Filter = "Camera Settings (*.xml)|*.xml|All files (*.*)|*.*",
            DefaultExt = "xml",
            InitialDirectory = EnsureCameraSettingsDirectory(),
            FileName = $"camera_{DateTime.Now:yyyyMMdd_HHmmss}.xml"
        };
        if (dlg.ShowDialog() != true) return;
        Busy = true;
        try
        {
            await _features.SaveCameraSettingsAsync(dlg.FileName).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Error(Cat, $"Save settings failed: {ex.Message}", ex);
            System.Windows.MessageBox.Show(
                System.Windows.Application.Current.MainWindow,
                $"Save camera settings failed:\n\n{ex.Message}",
                "SapCameraApp", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        finally { Busy = false; }
    }

    private async Task LoadSettingsAsync()
    {
        if (Busy) return;
        var dlg = new OpenFileDialog
        {
            Title = "Load Camera Settings",
            Filter = "Camera Settings (*.xml)|*.xml|All files (*.*)|*.*",
            InitialDirectory = EnsureCameraSettingsDirectory(),
            CheckFileExists = true
        };
        if (dlg.ShowDialog() != true) return;
        Busy = true;
        try
        {
            await _features.LoadCameraSettingsAsync(dlg.FileName).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Error(Cat, $"Load settings failed: {ex.Message}", ex);
            System.Windows.MessageBox.Show(
                System.Windows.Application.Current.MainWindow,
                $"Load camera settings failed:\n\n{ex.Message}",
                "SapCameraApp", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        finally { Busy = false; }
    }

    private static string EnsureCameraSettingsDirectory()
    {
        var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "CameraSettings");
        try { if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir); } catch { }
        return dir;
    }

    private void OnFeatureChanged(object? sender, FeatureChangedEventArgs e)
    {
        // Marshal to UI thread — service raises this on its own thread (write task or poll timer).
        Application.Current?.Dispatcher.BeginInvoke(new Action(() => ApplyInfo(e.FeatureName, e.Info)));
    }

    private void ApplyInfo(string feature, CameraFeatureInfo info)
    {
        // Diagnostic: log exactly what the VM received so we can tell whether a UI-not-updating
        // bug is "VM never got it" vs "VM got it but WPF didn't redraw".
        _log.Info(Cat, $"VM ApplyInfo({feature}): range=[{info.Min:F2}..{info.Max:F2}] current={info.Current:F2} avail={info.IsAvailable} write={info.IsWritable}");

        _suppressDebounceWrite = true;
        try
        {
            switch (feature)
            {
                case "Gain":
                    _gain = info;
                    // Notify range FIRST so the WPF Slider's Maximum/Minimum are updated
                    // before we push a new Value into it. Otherwise the Slider clamps the
                    // new Value to the OLD range and back-propagates the clamped value,
                    // leaving the slider stuck at a stale position.
                    OnPropertyChanged(nameof(GainAvailable));
                    OnPropertyChanged(nameof(GainWritable));
                    OnPropertyChanged(nameof(GainMin));
                    OnPropertyChanged(nameof(GainMax));
                    OnPropertyChanged(nameof(GainRangeLabel));
                    OnPropertyChanged(nameof(GainUnit));
                    if (info.IsAvailable)
                    {
                        GainSliderValue = info.Current;
                        _gainText = info.Current.ToString("F2", CultureInfo.CurrentCulture);
                        OnPropertyChanged(nameof(GainText));
                    }
                    // else: leave slider/text alone — disabled controls already convey "not available".
                    OnPropertyChanged(nameof(GainCurrent));
                    OnPropertyChanged(nameof(GainCurrentLabel));
                    ApplyGainCommand.RaiseCanExecuteChanged();
                    break;

                case "BlackLevel":
                    _blackLevel = info;
                    OnPropertyChanged(nameof(BlackLevelAvailable));
                    OnPropertyChanged(nameof(BlackLevelWritable));
                    OnPropertyChanged(nameof(BlackLevelMin));
                    OnPropertyChanged(nameof(BlackLevelMax));
                    OnPropertyChanged(nameof(BlackLevelRangeLabel));
                    if (info.IsAvailable)
                    {
                        // CRITICAL: clamp BEFORE setting, in case the slider's old binding-coerced
                        // value is outside the new range. Then set Value, then force-notify
                        // Min/Max once more. The double-notification is belt-and-braces for a
                        // known WPF Slider quirk where Value coercion against the OLD Max can
                        // freeze the Slider's visual track at the old range until the next render.
                        double clamped = Math.Max(info.Min, Math.Min(info.Max, info.Current));
                        BlackLevelSliderValue = clamped;
                        _blackLevelText = clamped.ToString("F2", CultureInfo.CurrentCulture);
                        OnPropertyChanged(nameof(BlackLevelText));
                        // Re-notify Min/Max AFTER Value to force the Slider to re-measure with the
                        // freshly-coerced Value already in place.
                        OnPropertyChanged(nameof(BlackLevelMin));
                        OnPropertyChanged(nameof(BlackLevelMax));
                    }
                    OnPropertyChanged(nameof(BlackLevelCurrent));
                    OnPropertyChanged(nameof(BlackLevelCurrentLabel));
                    ApplyBlackLevelCommand.RaiseCanExecuteChanged();
                    break;

                case "ExposureTime":
                    _exposureTime = info;
                    OnPropertyChanged(nameof(ExposureTimeAvailable));
                    OnPropertyChanged(nameof(ExposureTimeWritable));
                    OnPropertyChanged(nameof(ExposureTimeMin));
                    OnPropertyChanged(nameof(ExposureTimeMax));
                    OnPropertyChanged(nameof(ExposureTimeRangeLabel));
                    if (info.IsAvailable)
                    {
                        ExposureTimeSliderValue = info.Current;
                        _exposureTimeText = info.Current.ToString("F2", CultureInfo.CurrentCulture);
                        OnPropertyChanged(nameof(ExposureTimeText));
                    }
                    OnPropertyChanged(nameof(ExposureTimeCurrent));
                    OnPropertyChanged(nameof(ExposureTimeCurrentLabel));
                    ApplyExposureTimeCommand.RaiseCanExecuteChanged();
                    break;
            }
            ResetCommand.RaiseCanExecuteChanged();
            ReloadCommand.RaiseCanExecuteChanged();
        }
        finally { _suppressDebounceWrite = false; }
    }

    private void UpdateText(ref string field, double value, string propName)
    {
        field = value.ToString("F2", CultureInfo.CurrentCulture);
        OnPropertyChanged(propName);
    }

    private void OnAllCommandsCanExecChanged()
    {
        ApplyGainCommand.RaiseCanExecuteChanged();
        ApplyBlackLevelCommand.RaiseCanExecuteChanged();
        ApplyExposureTimeCommand.RaiseCanExecuteChanged();
        ResetCommand.RaiseCanExecuteChanged();
        ReloadCommand.RaiseCanExecuteChanged();
        SaveSettingsCommand.RaiseCanExecuteChanged();
        LoadSettingsCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        try { _features.FeatureChanged -= OnFeatureChanged; } catch { }
        _gainDebounceCts?.Cancel();
        _blackLevelDebounceCts?.Cancel();
        _exposureTimeDebounceCts?.Cancel();
    }
}
