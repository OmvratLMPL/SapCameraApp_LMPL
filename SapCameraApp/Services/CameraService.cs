using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DALSA.SaperaLT.SapClassBasic;
using SapCameraApp.Helpers;
using SapCameraApp.Models;

namespace SapCameraApp.Services;

/// <summary>
/// Orchestrates SapAcquisition (frame grabber + CCF) AND SapAcqDevice (camera + GenICam features)
/// against this hardware's actual Sapera topology:
///
///   Server [N] 'Xtium2-CL_MX4_1'  type=Xtium2CLMX4   Acq=6  AcqDevice=0   ← frame grabber
///   Server [M] 'CameraLink_1'     type=CameraLink    Acq=0  AcqDevice=1   ← camera (GenCP)
///
/// SapAcquisition opens on the grabber server with the CCF (DMA + grabber-side params).
/// SapAcqDevice opens on the camera server WITHOUT a CCF (GenICam feature access).
/// Each binding gets its own SapLocation.
///
/// Phase 1 scope: connect + disconnect + feature enumeration. No buffers, no transfer, no view.
/// </summary>
public sealed class CameraService : ICameraService
{
    private const string Cat = "CameraService";

    private readonly ILoggingService _log;
    private readonly object _stateLock = new();
    private readonly List<IConnectionLifecycleHook> _hooks = new();

    private SapLocation? _grabberLocation;
    private SapLocation? _cameraLocation;
    private SapAcquisition? _acquisition;
    private SapAcqDevice? _acqDevice;
    private CameraConnectionState _state = CameraConnectionState.Disconnected;
    private CameraSnapshot? _snapshot;
    private bool _disposed;

    public CameraService(ILoggingService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public CameraConnectionState State
    {
        get { lock (_stateLock) return _state; }
    }

    public CameraSnapshot? LastSnapshot
    {
        get { lock (_stateLock) return _snapshot; }
    }

    public SapAcquisition? Acquisition { get { lock (_stateLock) return _acquisition; } }
    public SapAcqDevice? AcqDevice { get { lock (_stateLock) return _acqDevice; } }

    /// <summary>Frame-grabber location. Future Phase 2 buffer/transfer wiring will use this.</summary>
    public SapLocation? Location { get { lock (_stateLock) return _grabberLocation; } }

    /// <summary>Camera-side location. Required by SapFeature for GenICam metadata reads.</summary>
    public SapLocation? CameraLocation { get { lock (_stateLock) return _cameraLocation; } }

    public event EventHandler<CameraConnectionState>? StateChanged;

    public void RegisterLifecycleHook(IConnectionLifecycleHook hook)
    {
        if (hook == null) throw new ArgumentNullException(nameof(hook));
        lock (_stateLock)
        {
            if (!_hooks.Contains(hook)) _hooks.Add(hook);
        }
    }

    private void TransitionTo(CameraConnectionState newState)
    {
        bool changed;
        lock (_stateLock)
        {
            changed = _state != newState;
            _state = newState;
        }
        if (changed)
        {
            _log.Info(Cat, $"State -> {newState}");
            StateChanged?.Invoke(this, newState);
        }
    }

    public async Task<CameraSnapshot> ConnectAsync(string ccfPath, CancellationToken ct = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(CameraService));
        if (string.IsNullOrWhiteSpace(ccfPath)) throw new ArgumentException("CCF path is required", nameof(ccfPath));
        if (!File.Exists(ccfPath)) throw new FileNotFoundException("CCF not found", ccfPath);

        lock (_stateLock)
        {
            if (_state == CameraConnectionState.Connecting || _state == CameraConnectionState.Connected)
                throw new InvalidOperationException($"Cannot connect while in state {_state}");
        }

        TransitionTo(CameraConnectionState.Connecting);

        try
        {
            var snapshot = await Task.Run(() => ConnectCore(ccfPath, ct), ct).ConfigureAwait(false);
            lock (_stateLock) _snapshot = snapshot;
            TransitionTo(CameraConnectionState.Connected);
            return snapshot;
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "Connect failed; rolling back resources", ex);
            TryRollback();
            TransitionTo(CameraConnectionState.Error);
            throw;
        }
    }

    private CameraSnapshot ConnectCore(string ccfPath, CancellationToken ct)
    {
        _log.Info(Cat, $"Connect requested: ccf={ccfPath}");

        // 1) Enumerate servers (verbose log so user can sanity-check the topology).
        var servers = SaperaHelper.EnumerateServers();
        _log.Info(Cat, $"Server enumeration: {servers.Count} server(s) total (incl. System).");
        foreach (var s in servers)
        {
            _log.Info(Cat, $"  [{s.ServerIndex}] '{s.Name}' type={s.ServerType} Acq={s.AcqCount} AcqDevice={s.AcqDeviceCount}");
        }
        ct.ThrowIfCancellationRequested();

        // 2) Pick servers: grabber (Acq) and camera (AcqDevice) — usually DIFFERENT servers on Camera Link.
        var grabber = SaperaHelper.PickAcquisitionServer(servers);
        if (grabber == null)
            throw new InvalidOperationException("No frame-grabber server found (no server with Acq resources). Is the Xtium2 driver loaded?");
        _log.Info(Cat, $"Grabber server: '{grabber.Name}' (index {grabber.ServerIndex}, type {grabber.ServerType}, Acq={grabber.AcqCount})");

        var cameraSrv = SaperaHelper.PickAcqDeviceServer(servers);
        if (cameraSrv == null)
            _log.Warn(Cat, "No camera server with AcqDevice resources — this camera does not expose GenICam features. Gain/Offset will need a fallback path in Phase 4.");
        else
            _log.Info(Cat, $"Camera server:  '{cameraSrv.Name}' (index {cameraSrv.ServerIndex}, type {cameraSrv.ServerType}, AcqDevice={cameraSrv.AcqDeviceCount})");

        // 3) Open the grabber side: SapLocation + SapAcquisition with CCF.
        var grabberLoc = new SapLocation(grabber.Name, 0);
        _log.Info(Cat, $"SapLocation (grabber) created: server='{grabberLoc.ServerName}' resourceIndex={grabberLoc.ResourceIndex}");
        ct.ThrowIfCancellationRequested();

        SapAcquisition acq;
        try
        {
            acq = new SapAcquisition(grabberLoc, ccfPath);
            _log.Info(Cat, $"SapAcquisition ctor OK; ConfigFileName='{acq.ConfigFileName}'");
        }
        catch (Exception ex)
        {
            grabberLoc.Dispose();
            throw new SaperaException("SapAcquisition ctor", ex.Message, ex);
        }

        bool flatField = false, bayer = false, timeStamp = false;
        int numLuts = 0;
        string acqLabel = string.Empty;
        try
        {
            SaperaHelper.Check("SapAcquisition.Create", acq.Create());
            acqLabel = acq.Label ?? string.Empty;
            flatField = acq.FlatFieldAvailable;
            bayer = acq.BayerAvailable;
            timeStamp = acq.TimeStampAvailable;
            numLuts = acq.NumLuts;
            _log.Info(Cat, $"SapAcquisition.Create OK. Label='{acqLabel}' SerialPort='{acq.SerialPortName}'");
            _log.Info(Cat, $"  FlatFieldAvailable={flatField} TimeStampAvailable={timeStamp} BayerAvailable={bayer} NumLuts={numLuts}");
        }
        catch
        {
            try { acq.Destroy(); } catch { }
            acq.Dispose();
            grabberLoc.Dispose();
            throw;
        }
        ct.ThrowIfCancellationRequested();

        // 4) Open the camera side: SapLocation + SapAcqDevice (no CCF) — only if a camera server exists.
        SapLocation? cameraLoc = null;
        SapAcqDevice? device = null;
        bool deviceOpened = false;
        if (cameraSrv != null)
        {
            try
            {
                cameraLoc = new SapLocation(cameraSrv.Name, 0);
                _log.Info(Cat, $"SapLocation (camera) created: server='{cameraLoc.ServerName}' resourceIndex={cameraLoc.ResourceIndex}");
                device = new SapAcqDevice(cameraLoc, readOnly: false);
                _log.Info(Cat, $"SapAcqDevice ctor OK (readOnly=false)");
                SaperaHelper.Check("SapAcqDevice.Create", device.Create());
                _log.Info(Cat, $"SapAcqDevice.Create OK. FeatureCount={device.FeatureCount} EventCount={device.EventCount} FileCount={device.FileCount} FileAccessAvailable={device.FileAccessAvailable}");
                deviceOpened = true;
            }
            catch (Exception ex)
            {
                _log.Warn(Cat, $"SapAcqDevice open failed; continuing without GenICam features. {ex.Message}");
                if (device != null)
                {
                    try { device.Destroy(); } catch { }
                    try { device.Dispose(); } catch { }
                    device = null;
                }
                if (cameraLoc != null)
                {
                    try { cameraLoc.Dispose(); } catch { }
                    cameraLoc = null;
                }
            }
        }

        // 5) Quick camera metadata probe.
        var sampleNames = new List<string>();
        string model = "(n/a)", serial = "(n/a)", userId = "(n/a)";
        if (deviceOpened && device != null)
        {
            try
            {
                if (device.IsFeatureAvailable("DeviceModelName"))
                    device.GetFeatureValue("DeviceModelName", out model);
                if (device.IsFeatureAvailable("DeviceSerialNumber"))
                    device.GetFeatureValue("DeviceSerialNumber", out serial);
                if (device.IsFeatureAvailable("DeviceUserID"))
                    device.GetFeatureValue("DeviceUserID", out userId);

                _log.Info(Cat, $"Camera: Model='{model}' Serial='{serial}' UserID='{userId}'");

                var names = device.FeatureNames ?? Array.Empty<string>();
                int take = Math.Min(20, names.Length);
                for (int i = 0; i < take; i++) sampleNames.Add(names[i]);
                _log.Info(Cat, $"Feature sample ({take}/{names.Length}): {string.Join(", ", sampleNames)}");

                // Log key features needed for Phase 4 (Gain/Offset).
                LogFeaturePresence(device, "Gain");
                LogFeaturePresence(device, "GainRaw");
                LogFeaturePresence(device, "BlackLevel");
                LogFeaturePresence(device, "BlackLevelRaw");
                LogFeaturePresence(device, "ExposureTime");

                // Dump every camera feature whose name contains 'flatfield' (case-insensitive).
                // Ground truth for what CalibrationService can talk to: at minimum we expect
                //   flatfieldCorrectionMode, flatfieldCalibrationTarget,
                //   flatfieldCalibrationFPN, flatfieldCalibrationPRNU,
                //   flatfieldCalibrationPRNUStatus
                // but firmware revisions also expose Algorithm / SampleSize / ROI variants.
                var ffFeatures = (names ?? Array.Empty<string>())
                    .Where(n => n != null && n.IndexOf("flatfield", StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToArray();
                if (ffFeatures.Length == 0)
                {
                    _log.Warn(Cat, "No 'flatfield*' camera features found — on-camera FFC not supported by this firmware.");
                }
                else
                {
                    _log.Info(Cat, $"Camera flat-field features ({ffFeatures.Length}): {string.Join(", ", ffFeatures)}");
                }

                // Phase 1 (Resolution): probe the camera's GenICam ROI + pixel-format features
                // at connect time so we know exactly what the firmware exposes (and what
                // ranges/increments) before building the Resolution UI in Phases 2-4.
                // Read-only — no writes here.
                _log.Info(Cat, "Camera resolution / pixel-format probe:");
                using (var probe = new SapFeature(device.Location))
                {
                    try
                    {
                        probe.Create();
                        LogNumericFeature(device, probe, "Width");
                        LogNumericFeature(device, probe, "OffsetX");
                        LogNumericFeature(device, probe, "Height");
                        LogNumericFeature(device, probe, "OffsetY");
                        LogNumericFeature(device, probe, "SensorWidth");
                        LogNumericFeature(device, probe, "SensorHeight");
                        LogNumericFeature(device, probe, "WidthMax");
                        LogNumericFeature(device, probe, "HeightMax");
                        LogEnumFeature(device, probe, "PixelFormat");
                    }
                    catch (Exception ex) { _log.Warn(Cat, $"Resolution probe failed: {ex.Message}"); }
                    finally { try { probe.Destroy(); } catch { } }
                }
            }
            catch (Exception ex)
            {
                _log.Warn(Cat, $"Feature probe partial failure: {ex.Message}");
            }
        }

        // 6) Commit to instance state.
        lock (_stateLock)
        {
            _grabberLocation = grabberLoc;
            _cameraLocation = cameraLoc;
            _acquisition = acq;
            _acqDevice = device;
        }

        return new CameraSnapshot(
            GrabberServerName: grabber.Name,
            GrabberResourceIndex: 0,
            ConfigFilePath: ccfPath,
            AcquisitionOpened: true,
            AcquisitionLabel: acqLabel,
            FlatFieldAvailable: flatField,
            BayerAvailable: bayer,
            NumLuts: numLuts,

            CameraServerName: cameraSrv?.Name ?? string.Empty,
            CameraResourceIndex: cameraSrv == null ? -1 : 0,
            AcqDeviceOpened: deviceOpened,

            FeatureCount: deviceOpened && device != null ? device.FeatureCount : 0,
            EventCount: deviceOpened && device != null ? device.EventCount : 0,
            FileCount: deviceOpened && device != null ? device.FileCount : 0,
            DeviceModelName: model,
            DeviceSerialNumber: serial,
            DeviceUserId: userId,
            SampleFeatureNames: sampleNames);
    }

    private void LogFeaturePresence(SapAcqDevice device, string featureName)
    {
        try
        {
            bool present = device.IsFeatureAvailable(featureName);
            _log.Info(Cat, $"  Feature '{featureName}': {(present ? "AVAILABLE" : "not present")}");
        }
        catch (Exception ex)
        {
            _log.Warn(Cat, $"  Feature '{featureName}': probe failed ({ex.Message})");
        }
    }

    /// <summary>
    /// Probe one numeric GenICam feature and log its DataType, current value, min, max, increment.
    /// Used by the connect-time resolution diagnostic (Phase 1).
    /// </summary>
    private void LogNumericFeature(SapAcqDevice device, SapFeature probe, string name)
    {
        try
        {
            if (!device.IsFeatureAvailable(name)) { _log.Info(Cat, $"  {name}: not present"); return; }
            if (!device.GetFeatureInfo(name, probe)) { _log.Info(Cat, $"  {name}: GetFeatureInfo failed"); return; }

            var dataType = probe.DataType;
            string current = "?", min = "?", max = "?", incr = "?";

            switch (dataType)
            {
                case SapFeature.Type.Int32:
                    if (device.GetFeatureValue(name, out int iCur)) current = iCur.ToString();
                    if (probe.GetValueMin(out int iMin)) min = iMin.ToString();
                    if (probe.GetValueMax(out int iMax)) max = iMax.ToString();
                    if (probe.GetValueIncrement(out int iInc)) incr = iInc.ToString();
                    break;
                case SapFeature.Type.Int64:
                    if (device.GetFeatureValue(name, out long lCur)) current = lCur.ToString();
                    if (probe.GetValueMin(out long lMin)) min = lMin.ToString();
                    if (probe.GetValueMax(out long lMax)) max = lMax.ToString();
                    if (probe.GetValueIncrement(out long lInc)) incr = lInc.ToString();
                    break;
                case SapFeature.Type.Float:
                case SapFeature.Type.Double:
                    if (device.GetFeatureValue(name, out double dCur)) current = dCur.ToString("F3");
                    if (probe.GetValueMin(out double dMin)) min = dMin.ToString("F3");
                    if (probe.GetValueMax(out double dMax)) max = dMax.ToString("F3");
                    if (probe.GetValueIncrement(out double dInc)) incr = dInc.ToString("F3");
                    break;
                default:
                    _log.Info(Cat, $"  {name} (type={dataType}): unexpected non-numeric type");
                    return;
            }

            _log.Info(Cat, $"  {name} ({dataType}): current={current} range=[{min}..{max}] incr={incr}");
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"  {name}: probe threw {ex.Message}");
        }
    }

    /// <summary>
    /// Probe one enum GenICam feature and log current value + the full set of valid entry names.
    /// </summary>
    private void LogEnumFeature(SapAcqDevice device, SapFeature probe, string name)
    {
        try
        {
            if (!device.IsFeatureAvailable(name)) { _log.Info(Cat, $"  {name}: not present"); return; }
            if (!device.GetFeatureInfo(name, probe)) { _log.Info(Cat, $"  {name}: GetFeatureInfo failed"); return; }

            string current = "?";
            if (device.GetFeatureValue(name, out string? s) && !string.IsNullOrEmpty(s))
                current = s;

            string[]? entries = probe.EnumText;
            string entryList = entries != null && entries.Length > 0
                ? string.Join(", ", entries)
                : "(none)";

            _log.Info(Cat, $"  {name} (Enum): current='{current}' entries=[{entryList}]");
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"  {name}: probe threw {ex.Message}");
        }
    }

    /// <summary>
    /// Reverse-dependency disposal. Order: AcqDevice → CameraLocation → Acquisition → GrabberLocation.
    /// Phase 2+ will extend this with Xfer → Buffers → View at the front.
    /// </summary>
    private void TryRollback()
    {
        SapAcqDevice? d; SapAcquisition? a; SapLocation? camLoc; SapLocation? grabLoc;
        lock (_stateLock)
        {
            d = _acqDevice; _acqDevice = null;
            a = _acquisition; _acquisition = null;
            camLoc = _cameraLocation; _cameraLocation = null;
            grabLoc = _grabberLocation; _grabberLocation = null;
        }

        var e1 = SaperaHelper.SafeDestroy("SapAcqDevice", d);
        if (e1 != null) _log.Error(Cat, e1.Message, e1);

        if (camLoc != null)
        {
            try { camLoc.Dispose(); _log.Debug(Cat, "Camera SapLocation disposed"); }
            catch (Exception ex) { _log.Error(Cat, "Camera SapLocation.Dispose failed", ex); }
        }

        var e2 = SaperaHelper.SafeDestroy("SapAcquisition", a);
        if (e2 != null) _log.Error(Cat, e2.Message, e2);

        if (grabLoc != null)
        {
            try { grabLoc.Dispose(); _log.Debug(Cat, "Grabber SapLocation disposed"); }
            catch (Exception ex) { _log.Error(Cat, "Grabber SapLocation.Dispose failed", ex); }
        }
    }

    public async Task DisconnectAsync()
    {
        if (_disposed) return;

        lock (_stateLock)
        {
            if (_state == CameraConnectionState.Disconnected || _state == CameraConnectionState.Disconnecting)
                return;
        }

        TransitionTo(CameraConnectionState.Disconnecting);
        try
        {
            // Fire lifecycle hooks (ViewerService, future CalibrationService, etc.) so dependent
            // Sapera objects (Xfer, Buffers, View, FlatField) are gone before we destroy Acquisition.
            IConnectionLifecycleHook[] hooks;
            lock (_stateLock) hooks = _hooks.ToArray();
            foreach (var h in hooks)
            {
                try
                {
                    _log.Debug(Cat, $"Lifecycle hook teardown: {h.GetType().Name}");
                    await h.TearDownBeforeDisconnectAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Error(Cat, $"Lifecycle hook {h.GetType().Name} TearDown failed; continuing", ex);
                }
            }

            await Task.Run(() =>
            {
                _log.Info(Cat, "Disconnect requested; tearing down Sapera objects in reverse-dependency order");
                TryRollback();
                _log.Info(Cat, "Disconnect: rollback complete");
            }).ConfigureAwait(false);

            lock (_stateLock) _snapshot = null;
            TransitionTo(CameraConnectionState.Disconnected);
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "Disconnect failed", ex);
            TransitionTo(CameraConnectionState.Error);
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            TryRollback();
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "Dispose teardown error", ex);
        }
    }
}
