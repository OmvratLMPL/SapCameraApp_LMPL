using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DALSA.SaperaLT.SapClassBasic;
using SapCameraApp.Helpers;
using SapCameraApp.Models;

namespace SapCameraApp.Services;

/// <summary>
/// Owns a <see cref="SapFeature"/> bound to the camera's SapLocation and shepherds three
/// GenICam features through their lifecycle:
///   - LoadAsync (on Connect): reads name → IsAvailable, AccessMode, Min, Max, Current, Unit, Description
///   - SetXxxAsync: clamps value to range, calls SapAcqDevice.SetFeatureValue, re-reads to confirm
///   - StartPeriodicReload: 1 Hz background re-read so external changes (e.g. CamExpert open in parallel) propagate
///   - TearDownBeforeDisconnectAsync (lifecycle hook): destroys SapFeature before CameraService destroys SapAcqDevice
///
/// Concurrency:
///   - One <see cref="SemaphoreSlim"/> serialises every Sapera call from this service.
///     The periodic poll uses <c>Wait(0)</c> so it never blocks a pending write — it just
///     skips that tick.
///   - The lock is released around any callback (<see cref="FeatureChanged"/>, <see cref="Loaded"/>)
///     so consumers can't deadlock by re-entering us.
/// </summary>
public sealed class FeatureService : IFeatureService
{
    private const string Cat = "FeatureService";

    private const string GainName = "Gain";
    private const string BlackLevelName = "BlackLevel";
    private const string ExposureTimeName = "ExposureTime";

    private readonly ILoggingService _log;
    private readonly ICameraService _camera;
    private readonly SemaphoreSlim _saperaLock = new(1, 1);
    private readonly object _stateLock = new();

    private SapFeature? _featureProbe;
    private CameraFeatureInfo _gain = CameraFeatureInfo.NotAvailable(GainName);
    private CameraFeatureInfo _blackLevel = CameraFeatureInfo.NotAvailable(BlackLevelName);
    private CameraFeatureInfo _exposureTime = CameraFeatureInfo.NotAvailable(ExposureTimeName);
    private CameraFeatureInfo _gainInitial = CameraFeatureInfo.NotAvailable(GainName);
    private CameraFeatureInfo _blackLevelInitial = CameraFeatureInfo.NotAvailable(BlackLevelName);
    private CameraFeatureInfo _exposureTimeInitial = CameraFeatureInfo.NotAvailable(ExposureTimeName);
    private bool _isLoaded;
    private bool _disposed;

    private System.Threading.Timer? _pollTimer;

    // Suspension counter. > 0 means "skip ticks until count returns to 0".
    // Set via SuspendPolling() returning a refcount-decrement IDisposable.
    private int _suspensionCount;
    private int _pollIntervalMs = 1000;

    public FeatureService(ILoggingService log, ICameraService camera)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _camera.StateChanged += OnCameraStateChanged;
        _camera.RegisterLifecycleHook(this);
    }

    public bool IsLoaded { get { lock (_stateLock) return _isLoaded; } }

    public CameraFeatureInfo Gain         { get { lock (_stateLock) return _gain; } }
    public CameraFeatureInfo BlackLevel   { get { lock (_stateLock) return _blackLevel; } }
    public CameraFeatureInfo ExposureTime { get { lock (_stateLock) return _exposureTime; } }

    public event EventHandler<FeatureChangedEventArgs>? FeatureChanged;
    public event EventHandler? Loaded;

    private void OnCameraStateChanged(object? sender, CameraConnectionState s)
    {
        if (s == CameraConnectionState.Connected)
        {
            _ = LoadAsync();
        }
        else if (s == CameraConnectionState.Disconnected || s == CameraConnectionState.Error)
        {
            StopPeriodicReload();
            lock (_stateLock)
            {
                _isLoaded = false;
                _gain = CameraFeatureInfo.NotAvailable(GainName);
                _blackLevel = CameraFeatureInfo.NotAvailable(BlackLevelName);
                _exposureTime = CameraFeatureInfo.NotAvailable(ExposureTimeName);
            }
            RaiseFeatureChanged(GainName, _gain);
            RaiseFeatureChanged(BlackLevelName, _blackLevel);
            RaiseFeatureChanged(ExposureTimeName, _exposureTime);
        }
    }

    public async Task LoadAsync()
    {
        if (_disposed) return;
        await _saperaLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var device = _camera.AcqDevice;
            var camLoc = _camera.CameraLocation;
            if (device == null || camLoc == null)
            {
                _log.Warn(Cat, "LoadAsync skipped: no AcqDevice or camera location yet");
                return;
            }

            // Lazy: build SapFeature once per camera location.
            EnsureFeatureProbe(camLoc);
            if (_featureProbe == null) return;

            _log.Info(Cat, "Reading initial feature values (Gain, BlackLevel, ExposureTime)");

            var gain  = ReadFeature(device, _featureProbe, GainName);
            var black = ReadFeature(device, _featureProbe, BlackLevelName);
            var exp   = ReadFeature(device, _featureProbe, ExposureTimeName);

            lock (_stateLock)
            {
                _gain = gain;        _gainInitial = gain;
                _blackLevel = black; _blackLevelInitial = black;
                _exposureTime = exp; _exposureTimeInitial = exp;
                _isLoaded = true;
            }

            _log.Info(Cat, $"  Gain         : avail={gain.IsAvailable} access={gain.AccessMode} type={gain.DataType} range=[{gain.Min}..{gain.Max}] current={gain.Current} incr={gain.Increment} unit='{gain.Unit}'");
            _log.Info(Cat, $"  BlackLevel   : avail={black.IsAvailable} access={black.AccessMode} type={black.DataType} range=[{black.Min}..{black.Max}] current={black.Current} incr={black.Increment} unit='{black.Unit}'");
            _log.Info(Cat, $"  ExposureTime : avail={exp.IsAvailable} access={exp.AccessMode} type={exp.DataType} range=[{exp.Min}..{exp.Max}] current={exp.Current} incr={exp.Increment} unit='{exp.Unit}'");

            RaiseFeatureChanged(GainName, gain);
            RaiseFeatureChanged(BlackLevelName, black);
            RaiseFeatureChanged(ExposureTimeName, exp);
            try { Loaded?.Invoke(this, EventArgs.Empty); } catch (Exception ex) { _log.Warn(Cat, $"Loaded handler threw: {ex.Message}"); }
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "LoadAsync failed", ex);
        }
        finally
        {
            _saperaLock.Release();
        }

        StartPeriodicReload(_pollIntervalMs);
    }

    public async Task ReloadAsync()
    {
        if (_disposed) return;
        await _saperaLock.WaitAsync().ConfigureAwait(false);
        try { ReloadCurrentValuesUnderLock(); }
        finally { _saperaLock.Release(); }
    }

    public async Task ResetToInitialAsync()
    {
        if (_disposed) return;
        CameraFeatureInfo gIni, bIni, eIni;
        lock (_stateLock)
        {
            gIni = _gainInitial; bIni = _blackLevelInitial; eIni = _exposureTimeInitial;
        }
        _log.Info(Cat, "Resetting Gain/BlackLevel/ExposureTime to initial-captured values");
        if (gIni.IsWritable) await SetGainAsync(gIni.Current).ConfigureAwait(false);
        if (bIni.IsWritable) await SetBlackLevelAsync(bIni.Current).ConfigureAwait(false);
        if (eIni.IsWritable) await SetExposureTimeAsync(eIni.Current).ConfigureAwait(false);
    }

    public Task SetGainAsync(double value) =>
        WriteFeatureAsync(GainName, value, info =>
        {
            lock (_stateLock) _gain = info;
        });

    public Task SetBlackLevelAsync(double value) =>
        WriteFeatureAsync(BlackLevelName, value, info =>
        {
            lock (_stateLock) _blackLevel = info;
        });

    public Task SetExposureTimeAsync(double value) =>
        WriteFeatureAsync(ExposureTimeName, value, info =>
        {
            lock (_stateLock) _exposureTime = info;
        });

    private async Task WriteFeatureAsync(string name, double value, Action<CameraFeatureInfo> store)
    {
        if (_disposed) return;
        await _saperaLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var device = _camera.AcqDevice;
            if (device == null) { _log.Warn(Cat, $"Set{name}: no AcqDevice"); return; }

            // Always re-read this feature's INFO first — its range may have shifted since we
            // last cached it (cross-dependency on other features written between then and now).
            var current = ReadFeature(device, _featureProbe!, name);
            store(current);
            if (!current.IsAvailable) { _log.Warn(Cat, $"Set{name}: feature not available"); return; }
            if (!current.IsWritable)  { _log.Warn(Cat, $"Set{name}: feature is {current.AccessMode}, not writable"); return; }

            double clamped = ClampToRange(value, current);
            if (current.IsInteger)
                clamped = Math.Round(clamped);
            else if (current.Increment > 1e-9)
                clamped = Math.Round(clamped / current.Increment) * current.Increment;

            if (Math.Abs(clamped - current.Current) < 1e-9 && Math.Abs(value - clamped) < 1e-9)
            {
                // No-op write; skip the Sapera round-trip.
                return;
            }
            if (Math.Abs(clamped - value) > 1e-9)
                _log.Debug(Cat, $"Set{name}: requested {value:F4} clamped to {clamped:F4} (range [{current.Min:F2}..{current.Max:F2}] type={current.DataType})");

            bool ok;
            try
            {
                ok = SendFeatureValue(device, name, clamped, current.DataType);
            }
            catch (Exception ex)
            {
                _log.Error(Cat, $"Set{name}({clamped}) threw: {ex.Message}", ex);
                RevertOnFailure(device, name, store);
                return;
            }
            if (!ok)
            {
                _log.Error(Cat, $"Set{name}({clamped}) returned false: {SapManager.LastStatusMessage}");
                RevertOnFailure(device, name, store);
                return;
            }

            // Re-read everything: the written feature (to catch quantisation) AND the others
            // (because writing Gain can shift BlackLevel's valid range, etc — standard
            // GenICam cross-dependency).
            var actual = ReadFeature(device, _featureProbe!, name);
            store(actual);
            if (Math.Abs(actual.Current - current.Current) > 1e-9)
                _log.Info(Cat, $"Set {name}: {current.Current} → {actual.Current} (requested {clamped})");
            RaiseFeatureChanged(name, actual);

            RefreshAllFeaturesUnderLock(device, skip: name);
        }
        finally
        {
            _saperaLock.Release();
        }
    }

    /// <summary>
    /// Use the typed SetFeatureValue overload that matches the feature's declared DataType.
    /// Sending a <see cref="Double"/> into an Int32 GenICam feature is interpreted by Sapera
    /// as raw bytes — produces the "Value = 4637547939287562977" style OutOfRange errors.
    /// </summary>
    private static bool SendFeatureValue(SapAcqDevice device, string name, double value, SapFeature.Type type)
    {
        return type switch
        {
            SapFeature.Type.Int32 => device.SetFeatureValue(name, (int)Math.Round(value)),
            SapFeature.Type.Int64 => device.SetFeatureValue(name, (long)Math.Round(value)),
            SapFeature.Type.Float => device.SetFeatureValue(name, (float)value),
            SapFeature.Type.Double => device.SetFeatureValue(name, value),
            _ => device.SetFeatureValue(name, value),
        };
    }

    /// <summary>
    /// On a failed write, re-read the written feature so UI snaps back to actual camera value
    /// (instead of leaving the slider stuck at the rejected user input). Always fires
    /// FeatureChanged, even when the value didn't change, so the slider snaps back visibly.
    /// </summary>
    private void RevertOnFailure(SapAcqDevice device, string name, Action<CameraFeatureInfo> store)
    {
        var refreshed = ReadFeature(device, _featureProbe!, name);
        store(refreshed);
        RaiseFeatureChanged(name, refreshed);   // unconditional — UI may be showing rejected value
        RefreshAllFeaturesUnderLock(device, skip: name);
    }

    /// <summary>
    /// Re-read full feature info (range, access mode, current) for every known feature.
    /// Used after any write to catch cross-dependent range shifts. Only raises FeatureChanged
    /// for features whose info actually changed.
    /// </summary>
    private void RefreshAllFeaturesUnderLock(SapAcqDevice device, string? skip = null)
    {
        if (_featureProbe == null) return;

        // Visibility for the user: announce the cross-dependency sweep before doing it,
        // so the log clearly shows the chain even when nothing changes.
        _log.Info(Cat, $"Cross-feature refresh (triggered by write to '{skip ?? "(none)"}')");

        RefreshOne(device, GainName, info => { lock (_stateLock) _gain = info; }, () => Gain, skip);
        RefreshOne(device, BlackLevelName, info => { lock (_stateLock) _blackLevel = info; }, () => BlackLevel, skip);
        RefreshOne(device, ExposureTimeName, info => { lock (_stateLock) _exposureTime = info; }, () => ExposureTime, skip);
    }

    private void RefreshOne(SapAcqDevice device, string name,
                            Action<CameraFeatureInfo> store, Func<CameraFeatureInfo> get,
                            string? skip)
    {
        if (name == skip) return;
        var prev = get();
        var fresh = ReadFeature(device, _featureProbe!, name);

        bool rangeShifted = Math.Abs(fresh.Min - prev.Min) > 1e-9 || Math.Abs(fresh.Max - prev.Max) > 1e-9;
        bool currentChanged = Math.Abs(fresh.Current - prev.Current) > 1e-9;
        bool accessChanged = prev.AccessMode != fresh.AccessMode || prev.IsAvailable != fresh.IsAvailable;

        if (HasChanged(prev, fresh))
        {
            store(fresh);
            // Promoted to Info so the user can clearly see in the log whether the camera
            // actually reports a shifted range (otherwise we know the camera's BL range
            // is static for this CCF and the absence of UI change is a hardware fact, not a bug).
            if (rangeShifted)
                _log.Info(Cat, $"  {name} RANGE shifted: [{prev.Min:F2}..{prev.Max:F2}] → [{fresh.Min:F2}..{fresh.Max:F2}]");
            else if (currentChanged)
                _log.Debug(Cat, $"  {name} current changed: {prev.Current:F2} → {fresh.Current:F2} (range unchanged [{fresh.Min:F2}..{fresh.Max:F2}])");
            else if (accessChanged)
                _log.Info(Cat, $"  {name} access changed: {prev.AccessMode} → {fresh.AccessMode}");

            RaiseFeatureChanged(name, fresh);
        }
        else
        {
            // No change at all — record at Debug for noise control, but tell the user
            // "yes we checked, no the camera didn't move it".
            _log.Debug(Cat, $"  {name} unchanged after cross-refresh (range [{fresh.Min:F2}..{fresh.Max:F2}], current {fresh.Current:F2})");
        }
    }

    private static bool HasChanged(CameraFeatureInfo a, CameraFeatureInfo b)
    {
        return a.IsAvailable != b.IsAvailable
            || a.AccessMode != b.AccessMode
            || Math.Abs(a.Min - b.Min) > 1e-9
            || Math.Abs(a.Max - b.Max) > 1e-9
            || Math.Abs(a.Current - b.Current) > 1e-9
            || a.Unit != b.Unit;
    }

    public void StartPeriodicReload(int intervalMs = 1000)
    {
        if (_disposed) return;
        _pollIntervalMs = Math.Max(250, intervalMs);
        if (_pollTimer != null) return;
        _pollTimer = new System.Threading.Timer(_ => PollTick(), null, _pollIntervalMs, _pollIntervalMs);
        _log.Info(Cat, $"Periodic feature reload started ({_pollIntervalMs} ms)");
    }

    public void StopPeriodicReload()
    {
        var t = _pollTimer;
        _pollTimer = null;
        if (t != null)
        {
            try { t.Dispose(); } catch { }
            _log.Debug(Cat, "Periodic feature reload stopped");
        }
    }

    public IDisposable SuspendPolling()
    {
        Interlocked.Increment(ref _suspensionCount);
        return new PollingSuspender(this);
    }

    private sealed class PollingSuspender : IDisposable
    {
        private readonly FeatureService _owner;
        private int _disposed;
        public PollingSuspender(FeatureService owner) { _owner = owner; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Interlocked.Decrement(ref _owner._suspensionCount);
        }
    }

    private void PollTick()
    {
        if (_disposed) return;
        if (_camera.State != CameraConnectionState.Connected) return;
        // Skip while a long-running camera command holds a SuspendPolling lease
        // (e.g. CalibrationService during FPN/PRNU — they share the Camera Link serial line).
        if (Volatile.Read(ref _suspensionCount) > 0) return;
        // Skip if a write is in progress — we'll catch the value on the next tick.
        bool acquired = false;
        try { acquired = _saperaLock.Wait(0); }
        catch (ObjectDisposedException) { return; }   // race with Dispose
        if (!acquired) return;
        try { ReloadCurrentValuesUnderLock(); }
        catch (Exception ex) { _log.Warn(Cat, $"Poll threw: {ex.Message}"); }
        finally
        {
            // Race with Dispose: if Dispose ran between our Wait and here, Release throws.
            try { _saperaLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private void ReloadCurrentValuesUnderLock()
    {
        var device = _camera.AcqDevice;
        if (device == null || _featureProbe == null) return;

        // Re-read currents while preserving range/access info that loaded once on Connect.
        UpdateCurrent(device, GainName,         info => { lock (_stateLock) _gain = info; });
        UpdateCurrent(device, BlackLevelName,   info => { lock (_stateLock) _blackLevel = info; });
        UpdateCurrent(device, ExposureTimeName, info => { lock (_stateLock) _exposureTime = info; });
    }

    private void UpdateCurrent(SapAcqDevice device, string name, Action<CameraFeatureInfo> store)
    {
        var prev = GetInfoNoLock(name);
        if (!prev.IsReadable) return;
        try
        {
            // CRITICAL: use the typed GetFeatureValue overload matching the feature's DataType.
            // Sapera does NOT auto-convert; calling GetFeatureValue(out double) on an Int64
            // feature reinterprets the raw bytes and returns garbage (same root cause as the
            // earlier "Value = 4637547939287562977" write error). For BlackLevel (Int64) on
            // this camera the garbage resolves to a tiny near-zero double, which would snap
            // the slider to 0 every 1-second poll tick.
            if (!TryReadCurrent(device, name, prev.DataType, out double v)) return;
            if (Math.Abs(v - prev.Current) > 1e-9)
            {
                var updated = prev with { Current = v };
                store(updated);
                RaiseFeatureChanged(name, updated);
            }
        }
        catch { /* swallow — transient read errors are non-fatal */ }
    }

    private static bool TryReadCurrent(SapAcqDevice device, string name, SapFeature.Type type, out double value)
    {
        switch (type)
        {
            case SapFeature.Type.Int32:
                if (device.GetFeatureValue(name, out int iv)) { value = iv; return true; }
                break;
            case SapFeature.Type.Int64:
                if (device.GetFeatureValue(name, out long lv)) { value = lv; return true; }
                break;
            case SapFeature.Type.Float:
                if (device.GetFeatureValue(name, out float fv)) { value = fv; return true; }
                break;
            case SapFeature.Type.Double:
                if (device.GetFeatureValue(name, out double dv)) { value = dv; return true; }
                break;
        }
        value = 0;
        return false;
    }

    private void EnsureFeatureProbe(SapLocation camLoc)
    {
        if (_featureProbe != null) return;
        try
        {
            _featureProbe = new SapFeature(camLoc);
            if (!_featureProbe.Create())
            {
                _log.Error(Cat, $"SapFeature.Create failed: {SapManager.LastStatusMessage}");
                try { _featureProbe.Dispose(); } catch { }
                _featureProbe = null;
                return;
            }
            _log.Debug(Cat, "SapFeature probe created");
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "SapFeature ctor failed", ex);
            _featureProbe = null;
        }
    }

    private CameraFeatureInfo ReadFeature(SapAcqDevice device, SapFeature probe, string name)
    {
        try
        {
            if (!device.IsFeatureAvailable(name))
                return CameraFeatureInfo.NotAvailable(name);

            if (!device.GetFeatureInfo(name, probe))
                return CameraFeatureInfo.NotAvailable(name);

            double min = 0, max = 0, current = 0, increment = 0;
            string unit = "", description = "";
            var access = probe.DataAccessMode;
            var type = probe.DataType;

            try { unit = probe.SiUnit ?? ""; } catch { }
            try { description = probe.Description ?? ""; } catch { }

            switch (type)
            {
                case SapFeature.Type.Double:
                    probe.GetValueMin(out min);
                    probe.GetValueMax(out max);
                    try { probe.GetValueIncrement(out double dInc); increment = dInc; } catch { }
                    if (access == SapFeature.AccessMode.RW || access == SapFeature.AccessMode.RO)
                        device.GetFeatureValue(name, out current);
                    break;

                case SapFeature.Type.Float:
                    if (probe.GetValueMin(out float fMin)) min = fMin;
                    if (probe.GetValueMax(out float fMax)) max = fMax;
                    try { probe.GetValueIncrement(out float fInc); increment = fInc; } catch { }
                    if (access == SapFeature.AccessMode.RW || access == SapFeature.AccessMode.RO)
                    {
                        if (device.GetFeatureValue(name, out float fv)) current = fv;
                    }
                    break;

                case SapFeature.Type.Int64:
                    if (probe.GetValueMin(out long lMin)) min = lMin;
                    if (probe.GetValueMax(out long lMax)) max = lMax;
                    try { probe.GetValueIncrement(out long lInc); increment = lInc; } catch { increment = 1; }
                    if (access == SapFeature.AccessMode.RW || access == SapFeature.AccessMode.RO)
                    {
                        if (device.GetFeatureValue(name, out long lv)) current = lv;
                    }
                    break;

                case SapFeature.Type.Int32:
                    if (probe.GetValueMin(out int iMin)) min = iMin;
                    if (probe.GetValueMax(out int iMax)) max = iMax;
                    try { probe.GetValueIncrement(out int iInc); increment = iInc; } catch { increment = 1; }
                    if (access == SapFeature.AccessMode.RW || access == SapFeature.AccessMode.RO)
                    {
                        if (device.GetFeatureValue(name, out int iv)) current = iv;
                    }
                    break;

                default:
                    _log.Warn(Cat, $"Feature '{name}' has unsupported type {type}; treating as not available");
                    return CameraFeatureInfo.NotAvailable(name);
            }

            return new CameraFeatureInfo(
                Name: name,
                IsAvailable: true,
                AccessMode: access,
                DataType: type,
                Min: min,
                Max: max,
                Current: current,
                Increment: increment,
                Unit: unit,
                Description: description);
        }
        catch (Exception ex)
        {
            _log.Warn(Cat, $"ReadFeature({name}) failed: {ex.Message}");
            return CameraFeatureInfo.NotAvailable(name);
        }
    }

    private CameraFeatureInfo GetInfoNoLock(string name)
    {
        lock (_stateLock)
        {
            return name switch
            {
                GainName => _gain,
                BlackLevelName => _blackLevel,
                ExposureTimeName => _exposureTime,
                _ => CameraFeatureInfo.NotAvailable(name)
            };
        }
    }

    private static double ClampToRange(double v, CameraFeatureInfo info)
    {
        if (info.Max > info.Min) return Math.Clamp(v, info.Min, info.Max);
        return v;
    }

    private void RaiseFeatureChanged(string name, CameraFeatureInfo info)
    {
        try { FeatureChanged?.Invoke(this, new FeatureChangedEventArgs(name, info)); }
        catch (Exception ex) { _log.Warn(Cat, $"FeatureChanged handler threw: {ex.Message}"); }
    }

    public async Task SaveCameraSettingsAsync(string path)
    {
        if (_disposed) return;
        if (string.IsNullOrWhiteSpace(path)) return;

        await _saperaLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var device = _camera.AcqDevice;
            if (device == null) { _log.Warn(Cat, "SaveCameraSettings: no AcqDevice"); return; }

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            _log.Info(Cat, $"SapAcqDevice.SaveFeatures({path})");
            if (!device.SaveFeatures(path))
            {
                var msg = SapManager.LastStatusMessage;
                _log.Error(Cat, $"SaveFeatures returned false: {msg}");
                throw new SaperaException("SapAcqDevice.SaveFeatures", SapManager.LastStatusCode, msg);
            }
            _log.Info(Cat, "Camera settings saved successfully");
        }
        finally { _saperaLock.Release(); }
    }

    public async Task LoadCameraSettingsAsync(string path)
    {
        if (_disposed) return;
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!File.Exists(path)) throw new FileNotFoundException("Camera settings file not found", path);

        await _saperaLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var device = _camera.AcqDevice;
            if (device == null) { _log.Warn(Cat, "LoadCameraSettings: no AcqDevice"); return; }

            _log.Info(Cat, $"SapAcqDevice.LoadFeatures({path})");
            if (!device.LoadFeatures(path))
            {
                var msg = SapManager.LastStatusMessage;
                _log.Error(Cat, $"LoadFeatures returned false: {msg}");
                throw new SaperaException("SapAcqDevice.LoadFeatures", SapManager.LastStatusCode, msg);
            }
            _log.Info(Cat, "Camera settings loaded; refreshing feature cache");

            // Refresh our cached Gain/BlackLevel/ExposureTime + ranges from the camera's
            // new state. RefreshAllFeaturesUnderLock is internal-only, so just re-read each.
            if (_featureProbe != null)
            {
                RefreshAllFeaturesUnderLock(device);
            }
        }
        finally { _saperaLock.Release(); }
    }

    public async Task TearDownBeforeDisconnectAsync()
    {
        if (_disposed) return;
        StopPeriodicReload();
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
            lock (_stateLock) _isLoaded = false;
        }
        finally
        {
            _saperaLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _camera.StateChanged -= OnCameraStateChanged; } catch { }
        StopPeriodicReload();
        if (_featureProbe != null)
        {
            try { _featureProbe.Destroy(); } catch { }
            try { _featureProbe.Dispose(); } catch { }
            _featureProbe = null;
        }
        try { _saperaLock.Dispose(); } catch { }
    }
}
