using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using DALSA.SaperaLT.SapClassBasic;
using SapCameraApp.Models;

namespace SapCameraApp.Services;

/// <summary>
/// Centralised periodic poll of acquisition state. Reads:
///   - <see cref="IViewerService"/> for frame counts, FPS, viewer/buffer state, cursor.
///   - <see cref="SapAcquisition.GetParameter(SapAcquisition.Prm, out int)"/> for SHAFT_ENCODER_COUNT.
///   - <see cref="SapAcquisition.IsSignalStatusActive"/> for signal-lock flags.
///
/// Runs on a <see cref="System.Timers.Timer"/> (thread-pool dispatch) so the UI thread is
/// never blocked on a Sapera driver round-trip. Consumers subscribe to <see cref="Updated"/>
/// and marshal back to the UI thread themselves.
///
/// Threading guarantees:
///   - <see cref="Current"/> is always a fully-built snapshot (no torn reads).
///   - Poll is non-reentrant — overlapping ticks are dropped.
///   - All Sapera calls are wrapped in try/catch so a transient failure (e.g. during
///     Disconnect) never throws across the timer boundary.
/// </summary>
public sealed class TelemetryService : ITelemetryService
{
    private const string Cat = "Telemetry";
    private const double IntervalMs = 500.0;

    // Signal-lock flags relevant to Camera Link line-scan acquisition.
    // We probe all of these; "SignalGood" requires the critical subset to all be active.
    private static readonly SapAcquisition.AcqSignalStatus[] ProbeSignals = new[]
    {
        SapAcquisition.AcqSignalStatus.PixelClkPresent,
        SapAcquisition.AcqSignalStatus.HSyncLock,
        SapAcquisition.AcqSignalStatus.VSyncLock,
        SapAcquisition.AcqSignalStatus.PixelLinkLock,
        SapAcquisition.AcqSignalStatus.PoCLActive,
    };

    // Critical subset: all three must be active for the link to be considered "good".
    private static readonly SapAcquisition.AcqSignalStatus[] CriticalSignals = new[]
    {
        SapAcquisition.AcqSignalStatus.PixelClkPresent,
        SapAcquisition.AcqSignalStatus.HSyncLock,
        SapAcquisition.AcqSignalStatus.VSyncLock,
    };

    // Short display names so the status bar stays compact.
    private static readonly Dictionary<SapAcquisition.AcqSignalStatus, string> SignalShortNames =
        new()
        {
            { SapAcquisition.AcqSignalStatus.PixelClkPresent, "PixClk" },
            { SapAcquisition.AcqSignalStatus.HSyncLock,       "HLock" },
            { SapAcquisition.AcqSignalStatus.VSyncLock,       "VLock" },
            { SapAcquisition.AcqSignalStatus.PixelLinkLock,   "LinkLk" },
            { SapAcquisition.AcqSignalStatus.PoCLActive,      "PoCL" },
        };

    private readonly ILoggingService _log;
    private readonly ICameraService _camera;
    private readonly IViewerService _viewer;
    private readonly System.Timers.Timer _timer;
    private readonly object _currentLock = new();

    private TelemetrySnapshot _current = TelemetrySnapshot.Empty;
    private int _pollGuard;     // 0 = idle, 1 = polling (Interlocked)
    private bool _disposed;

    // Cached availability probes — these don't change at runtime, no need to re-check every tick.
    private bool _encoderAvailable;
    private bool _availabilityProbedForAcq;
    private SapAcquisition? _probedAcq;

    public TelemetryService(ILoggingService log, ICameraService camera, IViewerService viewer)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _viewer = viewer ?? throw new ArgumentNullException(nameof(viewer));

        _timer = new System.Timers.Timer(IntervalMs) { AutoReset = true };
        _timer.Elapsed += (_, _) => Poll();

        _camera.StateChanged += OnCameraStateChanged;
    }

    public TelemetrySnapshot Current
    {
        get { lock (_currentLock) return _current; }
    }

    public event EventHandler<TelemetrySnapshot>? Updated;

    public void Start()
    {
        if (_disposed) return;
        if (!_timer.Enabled)
        {
            _log.Info(Cat, $"Telemetry timer starting ({IntervalMs} ms)");
            _timer.Start();
        }
    }

    public void Stop()
    {
        if (_timer.Enabled)
        {
            _log.Info(Cat, "Telemetry timer stopped");
            _timer.Stop();
        }
    }

    private void OnCameraStateChanged(object? sender, CameraConnectionState s)
    {
        // Re-probe availability when a new Acquisition shows up.
        if (s == CameraConnectionState.Connected)
        {
            _availabilityProbedForAcq = false;
        }
        else if (s == CameraConnectionState.Disconnected || s == CameraConnectionState.Error)
        {
            _availabilityProbedForAcq = false;
            _encoderAvailable = false;
            // Push an "empty" snapshot so the UI stops showing stale numbers.
            var snap = TelemetrySnapshot.Empty with
            {
                ZoomPercent = (int)Math.Round(_viewer.Zoom.Zoom * 100f)
            };
            PublishSnapshot(snap);
        }
    }

    private void Poll()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _pollGuard, 1) != 0) return;   // skip overlapping ticks
        try
        {
            var snap = BuildSnapshot();
            PublishSnapshot(snap);
        }
        catch (Exception ex)
        {
            _log.Warn(Cat, $"Poll threw: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _pollGuard, 0);
        }
    }

    private void PublishSnapshot(TelemetrySnapshot snap)
    {
        lock (_currentLock) _current = snap;
        try { Updated?.Invoke(this, snap); }
        catch (Exception ex) { _log.Warn(Cat, $"Updated handler threw: {ex.Message}"); }
    }

    private TelemetrySnapshot BuildSnapshot()
    {
        var acq = _camera.Acquisition;

        // Probe availability once per acquisition object.
        if (acq != null && (!_availabilityProbedForAcq || !ReferenceEquals(acq, _probedAcq)))
        {
            ProbeAcquisitionCapabilities(acq);
            _probedAcq = acq;
            _availabilityProbedForAcq = true;
        }

        // ---- Viewer ----
        int zoomPct = (int)Math.Round(_viewer.Zoom.Zoom * 100f);
        int cx = -1, cy = -1;
        if (_viewer is ViewerService vs)
            (cx, cy) = vs.GetCursorImagePixel();

        // ---- Encoder ----
        long encoderCount = 0;
        if (_encoderAvailable && acq != null)
        {
            try
            {
                if (acq.GetParameter(SapAcquisition.Prm.SHAFT_ENCODER_COUNT, out int e))
                    encoderCount = e;
            }
            catch { /* swallow — encoder read failures are non-fatal */ }
        }

        // ---- Signal status ----
        var (signalStatus, signalGood) = ReadSignalStatus(acq);

        return new TelemetrySnapshot(
            IsGrabbing: _viewer.IsGrabbing,
            Fps: _viewer.CurrentFps,
            HostFrameRate: _viewer.HostFrameRate,
            FrameCount: _viewer.FrameCount,
            TrashCount: _viewer.TrashCount,
            ZoomPercent: zoomPct,
            CursorX: cx,
            CursorY: cy,
            FrameFormat: _viewer.BufferFormat,
            BufferWidth: _viewer.BufferWidth,
            BufferHeight: _viewer.BufferHeight,
            PixelDepth: _viewer.BufferPixelDepth,
            EncoderCount: encoderCount,
            EncoderAvailable: _encoderAvailable,
            SignalStatus: signalStatus,
            SignalGood: signalGood);
    }

    private void ProbeAcquisitionCapabilities(SapAcquisition acq)
    {
        try
        {
            _encoderAvailable = acq.IsParameterAvailable(SapAcquisition.Prm.SHAFT_ENCODER_COUNT);
            _log.Info(Cat, $"Encoder (SHAFT_ENCODER_COUNT) {(_encoderAvailable ? "AVAILABLE" : "not available")}");

            // Log the available signals once so the user knows what to expect.
            var available = new List<string>();
            foreach (var s in ProbeSignals)
            {
                try { if (acq.IsSignalStatusAvailable(s)) available.Add(s.ToString()); }
                catch { }
            }
            _log.Info(Cat, $"Signals available: {(available.Count == 0 ? "(none)" : string.Join(", ", available))}");
        }
        catch (Exception ex)
        {
            _log.Warn(Cat, $"Capability probe failed: {ex.Message}");
            _encoderAvailable = false;
        }
    }

    private (string label, bool good) ReadSignalStatus(SapAcquisition? acq)
    {
        if (acq == null) return ("(no signal)", false);

        var active = new List<string>();

        // "good" = every AVAILABLE critical signal is active, and at least one is available.
        // We can't require all named critical signals because hardware varies (e.g. some
        // Xtium2 + Camera Link configurations expose only PixelClkPresent and don't even
        // make HSyncLock/VSyncLock queryable). Reporting "no lock" on perfectly fine links
        // because the camera doesn't expose those flags would be misleading.
        int criticalAvailable = 0;
        int criticalInactive = 0;

        try
        {
            foreach (var s in ProbeSignals)
            {
                bool avail;
                try { avail = acq.IsSignalStatusAvailable(s); } catch { continue; }
                if (!avail) continue;

                bool isActive;
                try { isActive = acq.IsSignalStatusActive(s); } catch { continue; }

                if (isActive && SignalShortNames.TryGetValue(s, out var name))
                    active.Add(name);
            }

            foreach (var s in CriticalSignals)
            {
                bool avail;
                try { avail = acq.IsSignalStatusAvailable(s); } catch { continue; }
                if (!avail) continue;

                criticalAvailable++;
                try
                {
                    if (!acq.IsSignalStatusActive(s)) criticalInactive++;
                }
                catch { criticalInactive++; }
            }
        }
        catch
        {
            return ("(query failed)", false);
        }

        bool good = criticalAvailable > 0 && criticalInactive == 0;
        return (active.Count == 0 ? "(no lock)" : string.Join(" ", active), good);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _camera.StateChanged -= OnCameraStateChanged; } catch { }
        try { _timer.Stop(); _timer.Dispose(); } catch { }
    }
}
