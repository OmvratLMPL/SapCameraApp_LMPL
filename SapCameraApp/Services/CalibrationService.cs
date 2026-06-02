using System;
using System.Threading;
using System.Threading.Tasks;
using DALSA.SaperaLT.SapClassBasic;
using SapCameraApp.Helpers;
using SapCameraApp.Models;

namespace SapCameraApp.Services;

/// <summary>
/// Drives the LA-CM-08K08A's on-board Flat Field Correction via GenICam features on
/// <see cref="SapAcqDevice"/>. This is the same path Teledyne CamExpert uses — the math
/// happens inside the camera firmware, NOT on the host CPU or grabber FPGA.
///
/// Feature surface (set at <see cref="InitializeOnConnect"/>):
///   flatfieldCorrectionMode        — enum, Off/Active (Mode toggle)
///   flatfieldCalibrationTarget     — int, target gray value
///   flatfieldCalibrationFPN        — bool command, write true to trigger
///   flatfieldCalibrationPRNU       — bool command, write true to trigger
///   flatfieldCalibrationPRNUStatus — enum, read-only result code
///
/// Workflow (matches CamExpert):
///   1. SetModeAsync(true)            → camera starts applying any existing FFC table
///   2. SetCalibrationTargetAsync(150) → tell camera what gray level PRNU should normalise to
///   3. CalibrateFpnAsync()           → user covers lens, camera averages dark frame
///   4. CalibratePrnuAsync()          → user shows uniform white, camera averages bright frame
///   5. Done — live image is flat at the target gray level
///
/// To remove correction: SetModeAsync(false). The camera *remembers* the FFC table internally
/// (stored in its current UserSet), so toggling Mode back On instantly restores it.
/// </summary>
public sealed class CalibrationService : ICalibrationService
{
    private const string Cat = "CalibrationService";

    // GenICam feature names (verified against this camera's CamExpert XML).
    private const string FeatMode       = "flatfieldCorrectionMode";
    private const string FeatTarget     = "flatfieldCalibrationTarget";
    private const string FeatCmdFpn     = "flatfieldCalibrationFPN";
    private const string FeatCmdPrnu    = "flatfieldCalibrationPRNU";
    private const string FeatPrnuStatus = "flatfieldCalibrationPRNUStatus";

    // Default Mode enum entry names if probing fails. The LA-CM-08K08A uses "Off"/"On"
    // (verified against CamExpert's own log). Some older Teledyne models use "Active"
    // — we probe SapFeature.EnumText at connect time, pick the right one, and fall back
    // to these defaults / to the bool overload if nothing matches.
    private const string DefaultModeOff = "Off";
    private const string DefaultModeOn  = "On";

    private readonly ILoggingService _log;
    private readonly ICameraService _camera;
    private readonly IViewerService _viewer;
    private readonly IFeatureService _features;
    private readonly SemaphoreSlim _saperaLock = new(1, 1);
    private readonly object _stateLock = new();

    private SapFeature? _featureProbe;

    // What the camera reports right now (cached so the UI doesn't fight a stale value).
    private bool _modeOn;
    private int _target = 150;
    private int _targetMin, _targetMax = 255;
    private SapFeature.Type _modeType = SapFeature.Type.Undefined;
    private SapFeature.Type _targetType = SapFeature.Type.Int32;

    // Discovered enum entry names — populated at connect time from the camera's GenICam XML.
    private string _modeOnName = DefaultModeOn;
    private string _modeOffName = DefaultModeOff;

    private bool _hasModeFeature, _hasTargetFeature, _hasFpnCmd, _hasPrnuCmd, _hasPrnuStatusFeature;
    private bool _disposed;

    private CalibrationPhase _phase = CalibrationPhase.Uninitialized;
    private bool _isBusy;
    private string _lastStatus = string.Empty;
    private string _lastPrnuStatus = string.Empty;

    public CalibrationService(ILoggingService log, ICameraService camera, IViewerService viewer, IFeatureService features)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _viewer = viewer ?? throw new ArgumentNullException(nameof(viewer));
        _features = features ?? throw new ArgumentNullException(nameof(features));
        _camera.StateChanged += OnCameraStateChanged;
        _camera.RegisterLifecycleHook(this);
    }

    // ──────────────────────────────────────────────────────────────
    // Acquisition pause helper
    //
    // The LA-CM-08K08A's GenICam feature server locks every flat-field feature while
    // SapTransfer's DMA channel is open. Trying to write Mode / Target / FPN / PRNU during
    // an active Grab returns "CorAcqDeviceSetFeatureValueByName ... Software error (3)" —
    // exactly the error CamExpert shows when you press Calibrate during a Grab. The fix is
    // simple and matches industrial practice: pause acquisition, write, resume.
    //
    // This runs INSIDE _saperaLock so two concurrent FFC writes don't double-pause/resume.
    // Failures in Freeze are logged but not fatal — we still attempt the write so the user
    // at least sees the camera's own error message, not just a swallowed Freeze exception.
    // ──────────────────────────────────────────────────────────────
    private async Task RunWithAcquisitionPausedAsync(string opName, Func<Task> work)
    {
        bool didPause = false;
        if (_viewer.IsGrabbing)
        {
            _log.Info(Cat, $"{opName}: pausing acquisition (camera locks FFC features during DMA)");
            try
            {
                await _viewer.FreezeAsync().ConfigureAwait(false);
                didPause = true;
            }
            catch (Exception ex)
            {
                _log.Warn(Cat, $"{opName}: Freeze threw: {ex.Message} — attempting write anyway");
            }
        }

        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            if (didPause)
            {
                _log.Info(Cat, $"{opName}: resuming acquisition");
                try { await _viewer.GrabAsync().ConfigureAwait(false); }
                catch (Exception ex) { _log.Error(Cat, $"{opName}: Grab resume failed", ex); }
            }
        }
    }

    // ──────────────────────────────────────────────────────────────
    // Public surface
    // ──────────────────────────────────────────────────────────────

    public bool IsAvailable { get { lock (_stateLock) return _hasModeFeature && _hasFpnCmd && _hasPrnuCmd; } }
    public bool IsModeOn { get { lock (_stateLock) return _modeOn; } }
    public int CalibrationTarget { get { lock (_stateLock) return _target; } }
    public int CalibrationTargetMin { get { lock (_stateLock) return _targetMin; } }
    public int CalibrationTargetMax { get { lock (_stateLock) return _targetMax; } }
    public bool IsBusy { get { lock (_stateLock) return _isBusy; } }
    public CalibrationPhase Phase { get { lock (_stateLock) return _phase; } }
    public string LastStatusMessage { get { lock (_stateLock) return _lastStatus; } }
    public string LastPrnuStatus { get { lock (_stateLock) return _lastPrnuStatus; } }

    public CalibrationSettings Settings
    {
        get { lock (_stateLock) return new CalibrationSettings(_modeOn, _target); }
    }

    public event EventHandler? StateChanged;

    public async Task SetModeAsync(bool on)
    {
        if (_disposed) return;
        await _saperaLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await RunWithAcquisitionPausedAsync("SetMode", async () =>
            {
                var dev = _camera.AcqDevice;
                if (dev == null || !_hasModeFeature)
                {
                    _log.Warn(Cat, "SetMode: camera or Mode feature not available");
                    return;
                }

                _log.Info(Cat, $"Writing {FeatMode} ← {(on ? _modeOnName : _modeOffName)} (via bool overload, falls back to string)");
                bool ok = TryWriteMode(dev, on);
                if (!ok)
                {
                    _log.Warn(Cat, $"Failed to write {FeatMode}: {SapManager.LastStatusMessage}");
                    SetStatus($"Mode write failed: {SapManager.LastStatusMessage}");
                    return;
                }

                // Read back authoritative value.
                ReadModeUnderLock(dev);
                SetStatus(_modeOn ? "Correction Mode = ON" : "Correction Mode = OFF");
                await Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "SetMode failed", ex);
            SetStatus($"Mode change error: {ex.Message}");
        }
        finally
        {
            _saperaLock.Release();
            RaiseChanged();
        }
    }

    public async Task SetCalibrationTargetAsync(int target)
    {
        if (_disposed) return;
        await _saperaLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await RunWithAcquisitionPausedAsync("SetTarget", async () =>
            {
                var dev = _camera.AcqDevice;
                if (dev == null || !_hasTargetFeature)
                {
                    _log.Warn(Cat, "SetTarget: camera or Target feature not available");
                    return;
                }

                int clamped = Math.Max(_targetMin, Math.Min(_targetMax, target));
                if (clamped != target)
                    _log.Debug(Cat, $"SetTarget: requested {target} clamped to {clamped} (range [{_targetMin}..{_targetMax}])");

                bool ok = TryWriteTarget(dev, clamped);
                if (!ok)
                {
                    _log.Warn(Cat, $"Failed to write {FeatTarget}={clamped}: {SapManager.LastStatusMessage}");
                    SetStatus($"Target write failed: {SapManager.LastStatusMessage}");
                    return;
                }

                ReadTargetUnderLock(dev);
                _log.Info(Cat, $"{FeatTarget} = {_target}");
                SetStatus($"Target = {_target}");
                await Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "SetCalibrationTarget failed", ex);
            SetStatus($"Target error: {ex.Message}");
        }
        finally
        {
            _saperaLock.Release();
            RaiseChanged();
        }
    }

    public async Task CalibrateFpnAsync()
    {
        await RunCalibrationCommandAsync(
            FeatCmdFpn,
            isFpn: true).ConfigureAwait(false);
    }

    public async Task CalibratePrnuAsync()
    {
        await RunCalibrationCommandAsync(
            FeatCmdPrnu,
            isFpn: false).ConfigureAwait(false);
    }

    private async Task RunCalibrationCommandAsync(string featureName, bool isFpn)
    {
        if (_disposed) return;

        // Camera REQUIRES Mode=On for these commands; otherwise SetFeatureValue returns
        // "fail to set information of ..." — same error you see in CamExpert when you try
        // to Calibrate while Mode=Off.
        if (!IsModeOn)
        {
            _log.Warn(Cat, $"{featureName}: blocked because Mode is OFF. Turn Mode On first.");
            SetStatus("Turn Mode On before calibrating");
            RaiseChanged();
            return;
        }

        ChangePhase(isFpn ? CalibrationPhase.CapturingFpn : CalibrationPhase.CapturingPrnu);
        SetBusy(true);
        SetStatus(isFpn ? "Capturing FPN (cover lens)..." : "Capturing PRNU (uniform white)...");
        RaiseChanged();

        // Suspend FeatureService's 1-second poll for the duration of the calibration command.
        // The camera and host share the Camera Link serial line; a Gain/BlackLevel/Exposure
        // poll arriving while the camera is mid-FPN/PRNU-averaging causes "GenCP Host E"
        // (camera tries to read from host, host is busy, command aborts after ~2 s).
        using var pollSuspension = _features.SuspendPolling();

        await _saperaLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await RunWithAcquisitionPausedAsync(isFpn ? "CalibrateFPN" : "CalibratePRNU", async () =>
            {
                var dev = _camera.AcqDevice;
                if (dev == null)
                {
                    SetStatus("Camera not available");
                    return;
                }

                _log.Info(Cat, $"Writing command {featureName} ← true");
                bool ok;
                try { ok = dev.SetFeatureValue(featureName, true); }
                catch (Exception ex)
                {
                    _log.Error(Cat, $"{featureName} threw", ex);
                    SetStatus($"{(isFpn ? "FPN" : "PRNU")} error: {ex.Message}");
                    return;
                }

                if (!ok)
                {
                    _log.Warn(Cat, $"{featureName} write returned false: {SapManager.LastStatusMessage}");
                    SetStatus($"{(isFpn ? "FPN" : "PRNU")} failed: {SapManager.LastStatusMessage}");
                    return;
                }

                // For PRNU, read the status enum the camera updates afterwards. The XML calls
                // it `flatfieldCalibrationPRNUStatus` and reports "Good" / "BadInput" / etc.
                if (!isFpn && _hasPrnuStatusFeature)
                {
                    ReadPrnuStatusUnderLock(dev);
                    _log.Info(Cat, $"PRNU completed. {FeatPrnuStatus} = '{_lastPrnuStatus}'");
                    SetStatus($"PRNU captured — status: {_lastPrnuStatus}");
                }
                else
                {
                    _log.Info(Cat, $"{(isFpn ? "FPN" : "PRNU")} command accepted by camera");
                    SetStatus(isFpn ? "FPN captured" : "PRNU captured");
                }
                await Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error(Cat, $"{featureName} failed", ex);
            SetStatus($"{(isFpn ? "FPN" : "PRNU")} error: {ex.Message}");
        }
        finally
        {
            _saperaLock.Release();
            SetBusy(false);
            ChangePhase(CalibrationPhase.Idle);
            RaiseChanged();
        }
    }

    // ──────────────────────────────────────────────────────────────
    // Lifecycle
    // ──────────────────────────────────────────────────────────────

    private void OnCameraStateChanged(object? sender, CameraConnectionState s)
    {
        if (s == CameraConnectionState.Connected)
        {
            _ = InitializeOnConnect();
        }
        else if (s == CameraConnectionState.Disconnected || s == CameraConnectionState.Error)
        {
            ClearAllStateOnDisconnect();
            RaiseChanged();
        }
    }

    private async Task InitializeOnConnect()
    {
        if (_disposed) return;
        await _saperaLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var dev = _camera.AcqDevice;
            if (dev == null)
            {
                _log.Warn(Cat, "Init skipped: no AcqDevice");
                ChangePhase(CalibrationPhase.Uninitialized);
                SetStatus("Camera not connected");
                return;
            }

            // SapFeature probe is recyclable across calls; create once, reuse.
            _featureProbe ??= new SapFeature(dev.Location);
            try { _featureProbe.Create(); } catch { /* already created is fine */ }

            // Probe each feature we depend on, with type detection.
            _hasModeFeature       = ProbeFeatureUnderLock(dev, FeatMode, out _modeType, out _, out _);
            _hasTargetFeature     = ProbeFeatureUnderLock(dev, FeatTarget, out _targetType, out _targetMin, out _targetMax);
            _hasFpnCmd            = dev.IsFeatureAvailable(FeatCmdFpn);
            _hasPrnuCmd           = dev.IsFeatureAvailable(FeatCmdPrnu);
            _hasPrnuStatusFeature = dev.IsFeatureAvailable(FeatPrnuStatus);

            // If Mode is an enum, discover the actual on/off entry names from the camera's
            // GenICam XML. The LA-CM-08K08A uses "Off"/"On" but other Teledyne firmwares
            // use "Off"/"Active". Hardcoding either is fragile — we probe instead.
            if (_hasModeFeature && _modeType == SapFeature.Type.Enum)
                ProbeModeEnumEntriesUnderLock(dev);

            _log.Info(Cat, $"Camera FFC features: Mode={_hasModeFeature}({_modeType}) Target={_hasTargetFeature}({_targetType} {_targetMin}..{_targetMax}) FpnCmd={_hasFpnCmd} PrnuCmd={_hasPrnuCmd} PrnuStatus={_hasPrnuStatusFeature}");
            if (_hasModeFeature && _modeType == SapFeature.Type.Enum)
                _log.Info(Cat, $"Mode enum entries resolved: On='{_modeOnName}' Off='{_modeOffName}'");

            if (!IsAvailable)
            {
                _log.Warn(Cat, "Camera does NOT expose the required flat-field GenICam features — calibration disabled");
                ChangePhase(CalibrationPhase.Uninitialized);
                SetStatus("Calibration not supported by this camera");
                return;
            }

            // Read live values so the UI shows what the camera actually has.
            ReadModeUnderLock(dev);
            ReadTargetUnderLock(dev);
            if (_hasPrnuStatusFeature) ReadPrnuStatusUnderLock(dev);

            _log.Info(Cat, $"Initial camera FFC state: Mode={(_modeOn ? "ON" : "OFF")} Target={_target} PrnuStatus='{_lastPrnuStatus}'");

            // Bonus diagnostic: log the rest of the FFC config the camera exposes. Helps
            // confirm SampleSize / ROI are sensible before the user attempts calibration.
            LogReadOnly(dev, "flatfieldCorrectionAlgorithm");
            LogReadOnly(dev, "flatfieldCalibrationSampleSize");
            LogReadOnly(dev, "flatfieldCalibrationROIOffsetX");
            LogReadOnly(dev, "flatfieldCalibrationROIWidth");
            ChangePhase(CalibrationPhase.Idle);
            SetStatus(_modeOn ? "Mode ON — existing calibration applied" : "Ready (Mode OFF)");
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "Initialize failed", ex);
            ChangePhase(CalibrationPhase.Error);
            SetStatus($"Init failed: {ex.Message}");
        }
        finally
        {
            _saperaLock.Release();
            RaiseChanged();
        }
    }

    public async Task TearDownBeforeDisconnectAsync()
    {
        if (_disposed) return;
        await _saperaLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_featureProbe != null)
            {
                _log.Debug(Cat, "Destroying SapFeature probe");
                try { _featureProbe.Destroy(); } catch (Exception ex) { _log.Warn(Cat, $"SapFeature.Destroy threw: {ex.Message}"); }
                try { _featureProbe.Dispose(); } catch { }
                _featureProbe = null;
            }
        }
        finally { _saperaLock.Release(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _camera.StateChanged -= OnCameraStateChanged; } catch { }
        if (_featureProbe != null)
        {
            try { _featureProbe.Destroy(); } catch { }
            try { _featureProbe.Dispose(); } catch { }
            _featureProbe = null;
        }
        try { _saperaLock.Dispose(); } catch { }
    }

    // ──────────────────────────────────────────────────────────────
    // GenICam read/write helpers (must be called under _saperaLock)
    // ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Probe a feature for availability + type + (for numeric features) min/max.
    /// Returns true if the feature is at least readable.
    /// </summary>
    private bool ProbeFeatureUnderLock(SapAcqDevice dev, string name, out SapFeature.Type type, out int min, out int max)
    {
        type = SapFeature.Type.Undefined;
        min = 0; max = 255;

        try
        {
            if (!dev.IsFeatureAvailable(name)) return false;
            if (_featureProbe == null) return false;
            if (!dev.GetFeatureInfo(name, _featureProbe)) return false;

            type = _featureProbe.DataType;
            switch (type)
            {
                case SapFeature.Type.Int32:
                    if (_featureProbe.GetValueMin(out int iMin)) min = iMin;
                    if (_featureProbe.GetValueMax(out int iMax)) max = iMax;
                    break;
                case SapFeature.Type.Int64:
                    if (_featureProbe.GetValueMin(out long lMin)) min = (int)Math.Max(int.MinValue, lMin);
                    if (_featureProbe.GetValueMax(out long lMax)) max = (int)Math.Min(int.MaxValue, lMax);
                    break;
                default:
                    // Enums and bools — leave min/max at defaults.
                    break;
            }
            return true;
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"Probe {name} threw: {ex.Message}");
            return false;
        }
    }

    private bool TryWriteMode(SapAcqDevice dev, bool on)
    {
        // Write order (most-robust first):
        //   1. Bool overload  — Sapera's GenICam mapping translates the bool to the right
        //      enum entry on its own; this is what the user's earlier test code proved works.
        //   2. Discovered enum entry string (probed from EnumText at connect time).
        //   3. Hardcoded "On"/"Off" defaults — last-ditch fallback.
        // We DO NOT hardcode "Active" anymore — that string isn't in this camera's enum and
        // returned "Software error (3)" for every write attempt.
        try
        {
            if (dev.SetFeatureValue(FeatMode, on)) return true;
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"TryWriteMode bool overload threw: {ex.Message}");
        }

        try
        {
            string entry = on ? _modeOnName : _modeOffName;
            if (dev.SetFeatureValue(FeatMode, entry)) return true;
            _log.Debug(Cat, $"TryWriteMode string '{entry}' returned false: {SapManager.LastStatusMessage}");
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"TryWriteMode string '{(on ? _modeOnName : _modeOffName)}' threw: {ex.Message}");
        }

        try
        {
            string def = on ? DefaultModeOn : DefaultModeOff;
            return dev.SetFeatureValue(FeatMode, def);
        }
        catch (Exception ex)
        {
            _log.Warn(Cat, $"TryWriteMode all paths failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Best-effort log of any GenICam feature as either string or int64 — used for the
    /// connect-time FFC config dump.
    /// </summary>
    private void LogReadOnly(SapAcqDevice dev, string name)
    {
        try
        {
            if (!dev.IsFeatureAvailable(name)) { _log.Debug(Cat, $"  {name}: not present"); return; }
            // Try string first (enums, descriptive values), fall back to int64.
            if (dev.GetFeatureValue(name, out string? s) && !string.IsNullOrEmpty(s))
            {
                _log.Info(Cat, $"  {name} = '{s}'");
                return;
            }
            if (dev.GetFeatureValue(name, out long i))
            {
                _log.Info(Cat, $"  {name} = {i}");
                return;
            }
            _log.Debug(Cat, $"  {name}: could not read");
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"  {name}: read threw {ex.Message}");
        }
    }

    /// <summary>
    /// Walk SapFeature.EnumText for the Mode feature and pick the on/off entry names.
    /// Different camera firmwares use different conventions:
    ///   LA-CM-08K08A     → "Off" / "On"        (verified from CamExpert output log)
    ///   Older Linea/HSi  → "Off" / "Active"
    /// </summary>
    private void ProbeModeEnumEntriesUnderLock(SapAcqDevice dev)
    {
        try
        {
            if (_featureProbe == null) return;
            if (!dev.GetFeatureInfo(FeatMode, _featureProbe)) return;

            string[]? entries = _featureProbe.EnumText;
            if (entries == null || entries.Length == 0)
            {
                _log.Debug(Cat, $"{FeatMode}: EnumText empty, keeping defaults On='{_modeOnName}' Off='{_modeOffName}'");
                return;
            }

            _log.Info(Cat, $"{FeatMode} enum entries ({entries.Length}): {string.Join(", ", entries)}");

            // Off: try canonical names in priority order.
            string? offMatch = entries.FirstOrDefault(s => string.Equals(s, "Off",      StringComparison.OrdinalIgnoreCase))
                            ?? entries.FirstOrDefault(s => string.Equals(s, "Disabled", StringComparison.OrdinalIgnoreCase));
            if (offMatch != null) _modeOffName = offMatch;

            // On: try canonical names in priority order.
            string? onMatch = entries.FirstOrDefault(s => string.Equals(s, "On",      StringComparison.OrdinalIgnoreCase))
                           ?? entries.FirstOrDefault(s => string.Equals(s, "Active",  StringComparison.OrdinalIgnoreCase))
                           ?? entries.FirstOrDefault(s => string.Equals(s, "Enabled", StringComparison.OrdinalIgnoreCase));
            if (onMatch != null) _modeOnName = onMatch;
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"ProbeModeEnumEntries threw: {ex.Message}");
        }
    }

    private bool TryWriteTarget(SapAcqDevice dev, int value)
    {
        try
        {
            return _targetType switch
            {
                SapFeature.Type.Int64 => dev.SetFeatureValue(FeatTarget, (long)value),
                SapFeature.Type.Int32 => dev.SetFeatureValue(FeatTarget, value),
                SapFeature.Type.Float => dev.SetFeatureValue(FeatTarget, (float)value),
                SapFeature.Type.Double => dev.SetFeatureValue(FeatTarget, (double)value),
                _ => dev.SetFeatureValue(FeatTarget, value),
            };
        }
        catch (Exception ex)
        {
            _log.Warn(Cat, $"TryWriteTarget({value}) threw: {ex.Message}");
            return false;
        }
    }

    private void ReadModeUnderLock(SapAcqDevice dev)
    {
        try
        {
            bool isOn = false;
            if (_modeType == SapFeature.Type.Enum)
            {
                if (dev.GetFeatureValue(FeatMode, out string? s) && !string.IsNullOrEmpty(s))
                {
                    // "On state" = matches the discovered on-entry name (e.g. "On" or "Active").
                    // Anything else (including "Off") counts as off.
                    isOn = string.Equals(s, _modeOnName, StringComparison.OrdinalIgnoreCase);
                }
            }
            else if (_modeType == SapFeature.Type.Bool)
            {
                if (dev.GetFeatureValue(FeatMode, out bool b)) isOn = b;
            }
            else
            {
                // Fall back: try string then bool.
                if (dev.GetFeatureValue(FeatMode, out string? sFall) && !string.IsNullOrEmpty(sFall))
                    isOn = !string.Equals(sFall, _modeOffName, StringComparison.OrdinalIgnoreCase);
                else if (dev.GetFeatureValue(FeatMode, out bool bFall)) isOn = bFall;
            }
            lock (_stateLock) _modeOn = isOn;
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"ReadMode threw: {ex.Message}");
        }
    }

    private void ReadTargetUnderLock(SapAcqDevice dev)
    {
        try
        {
            int t = _target;
            switch (_targetType)
            {
                case SapFeature.Type.Int64:
                    if (dev.GetFeatureValue(FeatTarget, out long lv)) t = (int)lv;
                    break;
                case SapFeature.Type.Int32:
                    if (dev.GetFeatureValue(FeatTarget, out int iv)) t = iv;
                    break;
                case SapFeature.Type.Float:
                    if (dev.GetFeatureValue(FeatTarget, out float fv)) t = (int)Math.Round(fv);
                    break;
                case SapFeature.Type.Double:
                    if (dev.GetFeatureValue(FeatTarget, out double dv)) t = (int)Math.Round(dv);
                    break;
                default:
                    if (dev.GetFeatureValue(FeatTarget, out int iFall)) t = iFall;
                    break;
            }
            lock (_stateLock) _target = t;
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"ReadTarget threw: {ex.Message}");
        }
    }

    private void ReadPrnuStatusUnderLock(SapAcqDevice dev)
    {
        try
        {
            if (dev.GetFeatureValue(FeatPrnuStatus, out string? s) && !string.IsNullOrEmpty(s))
            {
                lock (_stateLock) _lastPrnuStatus = s;
            }
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"ReadPrnuStatus threw: {ex.Message}");
        }
    }

    public async Task<string> ReadCurrentPrnuStatusAsync()
    {
        if (_disposed) return string.Empty;
        // Suspend the FeatureService poll for the brief moment we read — same reason FPN/PRNU
        // commands do (avoids GenCP Host E during contended serial-line transactions).
        using var pollSuspension = _features.SuspendPolling();
        await _saperaLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var dev = _camera.AcqDevice;
            if (dev == null || !_hasPrnuStatusFeature) return string.Empty;
            ReadPrnuStatusUnderLock(dev);
            string s;
            lock (_stateLock) s = _lastPrnuStatus;
            return s ?? string.Empty;
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"ReadCurrentPrnuStatusAsync threw: {ex.Message}");
            return string.Empty;
        }
        finally
        {
            _saperaLock.Release();
        }
    }

    // ──────────────────────────────────────────────────────────────
    // Small bookkeeping helpers
    // ──────────────────────────────────────────────────────────────

    private void ClearAllStateOnDisconnect()
    {
        lock (_stateLock)
        {
            _hasModeFeature = false;
            _hasTargetFeature = false;
            _hasFpnCmd = false;
            _hasPrnuCmd = false;
            _hasPrnuStatusFeature = false;
            _modeOn = false;
            _isBusy = false;
            _phase = CalibrationPhase.Uninitialized;
            _lastStatus = string.Empty;
            _lastPrnuStatus = string.Empty;
        }
    }

    private void ChangePhase(CalibrationPhase phase)
    {
        bool changed;
        lock (_stateLock) { changed = _phase != phase; _phase = phase; }
        if (changed) _log.Debug(Cat, $"Phase -> {phase}");
    }

    private void SetBusy(bool busy) { lock (_stateLock) _isBusy = busy; }
    private void SetStatus(string status) { lock (_stateLock) _lastStatus = status; }

    private void RaiseChanged()
    {
        try { StateChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { _log.Warn(Cat, $"StateChanged handler threw: {ex.Message}"); }
    }
}
