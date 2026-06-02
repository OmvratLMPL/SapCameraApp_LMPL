using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DALSA.SaperaLT.SapClassBasic;
using SapCameraApp.Helpers;
using SapCameraApp.Models;

namespace SapCameraApp.Services;

/// <summary>
/// Owns the live-image Sapera object chain:
///   SapBufferWithTrash  ←  SapAcqToBuf  ←  SapView (attached to a WinForms Panel HWND)
///
/// Lifecycle:
///   1. AttachHost(panel) called once by LiveImagePanel when its HWND is real.
///   2. CameraService.StateChanged → Connected: build the viewer chain (Buffers + Xfer + View).
///   3. GrabAsync/FreezeAsync/SnapAsync drive Xfer.
///   4. CameraService.DisconnectAsync calls IConnectionLifecycleHook.TearDownBeforeDisconnectAsync,
///      which freezes, then destroys View → Xfer → Buffers BEFORE SapAcquisition is destroyed.
///
/// Threading:
///   - Xfer.XferNotify fires on the Sapera DMA thread. We call view.Show() directly there
///     (no Dispatcher marshaling) — this is the whole point of using SapView attached to an HWND.
///   - Telemetry counters are Interlocked / volatile reads, safe for cross-thread use.
///   - Grab/Freeze/Snap run on a Task so the UI thread isn't blocked.
///   - Sapera teardown runs synchronously on a Task.Run from TearDownBeforeDisconnectAsync.
/// </summary>
public sealed class ViewerService : IViewerService
{
    private const string Cat = "ViewerService";

    private readonly ILoggingService _log;
    private readonly ICameraService _camera;
    private readonly object _lock = new();

    private Panel? _hostPanel;
    private SapBufferWithTrash? _buffers;
    private SapTransfer? _xfer;
    private SapView? _view;

    private long _frameCount;
    private long _trashCount;
    private float _currentFps;
    private float _hostFrameRate;
    private bool _isGrabbing;
    private bool _disposed;

    // Captured the first time BuildViewerChain succeeds with a fresh acquisition.
    // The Resolution card's "Reset to CCF default" reads these back. Note that
    // _initialBufferOffsetX may legitimately be 0 at the CCF default, so we use a
    // separate "_initialCaptured" sentinel to distinguish "not yet captured" from "= 0".
    private int _initialBufferWidth;
    private int _initialBufferHeight;
    private int _initialBufferOffsetX;
    private bool _initialCaptured;

    // Live CROP_LEFT value. SapBuffer doesn't track CROP_LEFT (only Width/Height), so
    // we cache the last applied value and read it from the acq parameter on each build.
    private int _currentOffsetX;

    // Overrides for the next BuildViewerChain. 0 = "no override" for Width/Height
    // (zero is invalid for those anyway). For OffsetX we use -1 since 0 is a valid value.
    // Set by RebuildBuffersAsync, consumed and cleared inside the build.
    private int _widthOverride;
    private int _heightOverride;
    private int _offsetXOverride = -1;
    private int _cursorX = -1;
    private int _cursorY = -1;

    public ViewerService(ILoggingService log, ICameraService camera)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _camera.StateChanged += OnCameraStateChanged;
        _camera.RegisterLifecycleHook(this);

        Zoom = new ZoomController();
        Zoom.Changed += (_, _) => ApplyZoomToView();
    }

    public ZoomController Zoom { get; }

    public bool IsAttached { get { lock (_lock) return _hostPanel != null; } }
    public bool IsReady { get { lock (_lock) return _view != null; } }
    public bool IsGrabbing { get { lock (_lock) return _isGrabbing; } }
    public long FrameCount => Interlocked.Read(ref _frameCount);
    public long TrashCount => Interlocked.Read(ref _trashCount);
    public float CurrentFps { get { lock (_lock) return _currentFps; } }
    public float HostFrameRate { get { lock (_lock) return _hostFrameRate; } }

    public int BufferWidth { get { lock (_lock) return _buffers?.Width ?? 0; } }
    public int BufferHeight { get { lock (_lock) return _buffers?.Height ?? 0; } }
    public int BufferPixelDepth { get { lock (_lock) return _buffers?.PixelDepth ?? 0; } }
    public string BufferFormat { get { lock (_lock) return _buffers?.Format.ToString() ?? string.Empty; } }
    public int InitialBufferWidth { get { lock (_lock) return _initialBufferWidth; } }
    public int InitialBufferHeight { get { lock (_lock) return _initialBufferHeight; } }
    public int InitialBufferOffsetX { get { lock (_lock) return _initialBufferOffsetX; } }
    public int BufferOffsetX { get { lock (_lock) return _currentOffsetX; } }

    public event EventHandler? StateChanged;

    public event EventHandler<FrameReadyEventArgs>? FrameReady;

    public SapBuffer? LiveBuffer { get { lock (_lock) return _buffers; } }
    public int LiveBufferIndex { get { lock (_lock) return _buffers?.Index ?? 0; } }

    public void AttachHost(Panel hostPanel)
    {
        if (hostPanel == null) throw new ArgumentNullException(nameof(hostPanel));
        lock (_lock)
        {
            if (_hostPanel == hostPanel) return;
            _hostPanel = hostPanel;
        }
        _log.Info(Cat, $"Host panel attached. HWND={hostPanel.Handle.ToInt64():X} client={hostPanel.ClientSize.Width}x{hostPanel.ClientSize.Height}");
        Zoom.SetViewSize(hostPanel.ClientSize.Width, hostPanel.ClientSize.Height);

        if (_camera.State == CameraConnectionState.Connected)
            BuildViewerChain();

        RaiseChanged();
    }

    public void NotifyHostResized()
    {
        Panel? p;
        lock (_lock) p = _hostPanel;
        if (p == null) return;
        Zoom.SetViewSize(p.ClientSize.Width, p.ClientSize.Height);
        try { _view?.OnSize(); } catch (Exception ex) { _log.Warn(Cat, $"SapView.OnSize threw: {ex.Message}"); }
    }

    public void SetCursor(int x, int y)
    {
        Interlocked.Exchange(ref _cursorX, x);
        Interlocked.Exchange(ref _cursorY, y);
    }

    public (int x, int y) GetCursorImagePixel()
    {
        int x = _cursorX, y = _cursorY;
        if (x < 0 || y < 0) return (-1, -1);
        return Zoom.ViewToImage(x, y);
    }

    private void OnCameraStateChanged(object? sender, CameraConnectionState s)
    {
        if (s == CameraConnectionState.Connected)
        {
            if (IsAttached) BuildViewerChain();
        }
        else if (s == CameraConnectionState.Disconnected || s == CameraConnectionState.Error)
        {
            // TearDownBeforeDisconnectAsync should already have run for Disconnected; this is a safety net.
            TryTeardownSync();
            // Reset CCF-default capture so the next Connect (potentially with a different
            // CCF) re-captures the new defaults. We deliberately don't reset these inside
            // TryTeardownSync — buffer rebuild also calls TryTeardownSync and must keep the
            // original CCF defaults for Reset-to-default to work.
            lock (_lock)
            {
                _initialBufferWidth = 0;
                _initialBufferHeight = 0;
                _initialBufferOffsetX = 0;
                _initialCaptured = false;
                _widthOverride = 0;
                _heightOverride = 0;
                _offsetXOverride = -1;
                _currentOffsetX = 0;
            }
        }
    }

    private void BuildViewerChain()
    {
        Panel? panel; SapAcquisition? acq; int widthOverride; int heightOverride; int offsetXOverride;
        lock (_lock)
        {
            panel = _hostPanel;
            acq = _camera.Acquisition;
            widthOverride = _widthOverride;
            heightOverride = _heightOverride;
            offsetXOverride = _offsetXOverride;
            _widthOverride = 0;         // consume — next build uses CCF default unless RebuildBuffersAsync sets again
            _heightOverride = 0;
            _offsetXOverride = -1;
            if (panel == null || acq == null || _view != null) return;
        }

        try
        {
            string overrideStr = "";
            if (widthOverride > 0 || heightOverride > 0 || offsetXOverride >= 0)
                overrideStr = $", override w={(widthOverride > 0 ? widthOverride.ToString() : "—")} h={(heightOverride > 0 ? heightOverride.ToString() : "—")} offsetX={(offsetXOverride >= 0 ? offsetXOverride.ToString() : "—")}";
            _log.Info(Cat, $"Building viewer chain (Buffers + Xfer + View){overrideStr}");

            // 16 buffers with trash. ScatterGather for Xtium2.
            // Larger pool than the sample's 2 because Phase 6 continuous save needs
            // headroom: at 20 FPS, even a slow PNG save (~200 ms) can hold one buffer
            // for ~4 frames. 16 slots gives ~800 ms of breathing room before any
            // frame is dropped to the trash.
            //
            // CRITICAL: to change buffer width/height we must FIRST tell the grabber
            // (SapAcquisition) to emit frames at the new dimensions — otherwise SapAcqToBuf
            // refuses to connect a buffer that doesn't match the acquisition's frame size
            // with "INCOMPATIBLE_SIZE". Sapera knobs are CROP_LEFT / CROP_WIDTH / CROP_HEIGHT
            // (CORACQ_PRM_CROP_LEFT / _WIDTH / _HEIGHT).
            //
            // ORDER OF OPERATIONS for LEFT + WIDTH (subtle — caused real bug):
            //   The grabber validates each SetParameter against the OTHER's current value
            //   (constraint: LEFT + WIDTH ≤ 8192). So if you go LEFT-first when LEFT is
            //   increasing, you can hit "Parameter out of range (Crop Width)" because the
            //   OLD WIDTH is still huge. The fix is a 3-step dance:
            //     1. Zero CROP_LEFT (always safe: 0 + old_WIDTH was already valid)
            //     2. Set CROP_WIDTH to target (with LEFT=0 the only check is W ≤ 8192)
            //     3. Set CROP_LEFT to target (with new W the check LEFT + new_W ≤ 8192 holds
            //        because the VM pre-flight already guaranteed the combo is valid)
            //   This handles every direction — narrowing, widening, shifting — uniformly.
            //
            //   When neither LEFT nor WIDTH is being changed we skip the whole thing.
            //   CROP_HEIGHT is independent and runs separately afterwards.
            bool changingWidthOrOffset = (widthOverride > 0) || (offsetXOverride >= 0);
            if (changingWidthOrOffset)
            {
                // Step 1: park CROP_LEFT at 0 to free CROP_WIDTH's valid range.
                _log.Info(Cat, "Step 1/3: parking CROP_LEFT at 0 to free the CROP_WIDTH range");
                try
                {
                    if (!acq.SetParameter(SapAcquisition.Prm.CROP_LEFT, 0, true))
                        _log.Warn(Cat, $"Parking CROP_LEFT=0 returned false: {SapManager.LastStatusMessage} — proceeding anyway");
                }
                catch (Exception ex) { _log.Warn(Cat, $"Parking CROP_LEFT=0 threw: {ex.Message} — proceeding anyway"); }
            }

            if (widthOverride > 0)
            {
                _log.Info(Cat, $"Step 2/3: Setting SapAcquisition.Prm.CROP_WIDTH = {widthOverride}");
                bool setOk;
                try { setOk = acq.SetParameter(SapAcquisition.Prm.CROP_WIDTH, widthOverride, true); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"SetParameter(CROP_WIDTH, {widthOverride}) threw: {ex.Message}", ex);
                }
                if (!setOk)
                {
                    throw new InvalidOperationException(
                        $"Grabber rejected CROP_WIDTH={widthOverride}: {SapManager.LastStatusMessage}. " +
                        $"The Xtium2 may require a multiple of N pixels — try 64/128/256/512/1024/2048/4096/8192.");
                }
                if (acq.GetParameter(SapAcquisition.Prm.CROP_WIDTH, out int actualCropW))
                    _log.Info(Cat, $"CROP_WIDTH now reports {actualCropW} (requested {widthOverride})");
            }

            if (offsetXOverride >= 0)
            {
                _log.Info(Cat, $"Step 3/3: Setting SapAcquisition.Prm.CROP_LEFT = {offsetXOverride}");
                bool setOk;
                try { setOk = acq.SetParameter(SapAcquisition.Prm.CROP_LEFT, offsetXOverride, true); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"SetParameter(CROP_LEFT, {offsetXOverride}) threw: {ex.Message}", ex);
                }
                if (!setOk)
                {
                    throw new InvalidOperationException(
                        $"Grabber rejected CROP_LEFT={offsetXOverride}: {SapManager.LastStatusMessage}. " +
                        $"Check that OffsetX + Width ≤ 8192 and that OffsetX is on the grabber's increment step.");
                }
                if (acq.GetParameter(SapAcquisition.Prm.CROP_LEFT, out int actualCropL))
                    _log.Info(Cat, $"CROP_LEFT now reports {actualCropL} (requested {offsetXOverride})");
            }

            if (heightOverride > 0)
            {
                _log.Info(Cat, $"Setting SapAcquisition.Prm.CROP_HEIGHT = {heightOverride}");
                bool setOk;
                try { setOk = acq.SetParameter(SapAcquisition.Prm.CROP_HEIGHT, heightOverride, true); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"SetParameter(CROP_HEIGHT, {heightOverride}) threw: {ex.Message}", ex);
                }
                if (!setOk)
                {
                    throw new InvalidOperationException(
                        $"Grabber rejected CROP_HEIGHT={heightOverride}: {SapManager.LastStatusMessage}. " +
                        $"The Xtium2 may require a multiple of N lines — try 64/128/256/512/1024/2048.");
                }
                if (acq.GetParameter(SapAcquisition.Prm.CROP_HEIGHT, out int actualCropH))
                    _log.Info(Cat, $"CROP_HEIGHT now reports {actualCropH} (requested {heightOverride})");
            }

            // Now the acq-derived constructor pulls width/format/depth/height in lockstep
            // with whatever CROP_WIDTH / CROP_HEIGHT we just programmed.
            var buffers = new SapBufferWithTrash(16, acq, SapBuffer.MemoryType.ScatterGather);
            SaperaHelper.Check("SapBufferWithTrash.Create", buffers.Create());
            _log.Info(Cat, $"Buffers OK. Count={buffers.Count} Width={buffers.Width} Height={buffers.Height} Format={buffers.Format} PixelDepth={buffers.PixelDepth} Pitch={buffers.Pitch}");

            // Cache the live CROP_LEFT value (SapBuffer doesn't track it, only Width/Height).
            // We need it for the Resolution card's "Current OffsetX" display.
            int liveOffsetX = 0;
            try { acq.GetParameter(SapAcquisition.Prm.CROP_LEFT, out liveOffsetX); } catch { }
            lock (_lock) _currentOffsetX = liveOffsetX;

            // Capture CCF defaults the first time we build a chain with no overrides at all.
            // After that the values are sticky until Disconnect.
            if (!_initialCaptured && widthOverride == 0 && heightOverride == 0 && offsetXOverride < 0)
            {
                _initialBufferWidth = buffers.Width;
                _initialBufferHeight = buffers.Height;
                _initialBufferOffsetX = liveOffsetX;
                _initialCaptured = true;
                _log.Info(Cat, $"Captured CCF defaults: {_initialBufferWidth} × {_initialBufferHeight}  OffsetX={_initialBufferOffsetX}");
            }

            var xfer = new SapAcqToBuf(acq, buffers);
            // Hook events BEFORE Create so the first frame is observed.
            xfer.Pairs[0].EventType = SapXferPair.XferEventType.EndOfFrame;
            xfer.XferNotify += OnXferNotify;
            xfer.XferTrashNotify += OnXferTrashNotify;
            SaperaHelper.Check("SapAcqToBuf.Create", xfer.Create());
            _log.Info(Cat, $"Xfer OK. Connected={xfer.Connected} StartMode={xfer.StartMode}");

            var view = new SapView(buffers, panel);
            SaperaHelper.Check("SapView.Create", view.Create());
            _log.Info(Cat, "SapView.Create OK");

            // 12-bit-aware display.
            // Two cases Sapera supports for sub-container depth:
            //   - LSB-aligned: 12-bit samples live in low 12 bits of Mono16 (range 0..4095).
            //   - MSB-aligned: 12-bit samples live in high 12 bits of Mono16 (range 0..65520, step 16).
            // We try the LSB value first per the spec's recommendation; if SapView rejects it
            // (Sapera 9.12 with Xtium2 + this CCF uses MSB-aligned), we fall back to RangeMax.
            ConfigureDisplayRange(view, buffers);

            // Smooth zoom quality — INTERPOLATION (bilinear) instead of SIMPLE (nearest neighbor).
            // SIMPLE gives blocky/pixelated zoom that looks bad during continuous interaction.
            // INTERPOLATION is what CamExpert uses by default.
            try
            {
                view.SetParameter(SapView.Prm.ZOOM_HORZ_METHOD, SapView.Val.ZOOM_METHOD_INTERPOLATION);
                view.SetParameter(SapView.Prm.ZOOM_VERT_METHOD, SapView.Val.ZOOM_METHOD_INTERPOLATION);
                _log.Info(Cat, "View zoom method = INTERPOLATION (smooth scaling)");
            }
            catch (Exception ex)
            {
                _log.Warn(Cat, $"Could not set ZOOM_METHOD to INTERPOLATION: {ex.Message}");
            }

            lock (_lock)
            {
                _buffers = buffers;
                _xfer = xfer;
                _view = view;
            }

            // Initial zoom: CamExpert-style ~45% fit (image visible with margin around it).
            // FitToWindow() now resolves to that initial-fit zoom, not edge-to-edge.
            Zoom.SetImageSize(buffers.Width, buffers.Height);
            Zoom.SetViewSize(panel.ClientSize.Width, panel.ClientSize.Height);
            Zoom.FitToWindow();
            ApplyZoomToView();

            // First paint so the user sees the empty buffer immediately.
            try { view.Show(); } catch { }

            _log.Info(Cat, "Viewer chain ready");
            RaiseChanged();
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "Failed to build viewer chain", ex);
            TryTeardownSync();
        }
    }

    private void ConfigureDisplayRange(SapView view, SapBufferWithTrash buffers)
    {
        int depth = buffers.PixelDepth > 0 ? buffers.PixelDepth : 8;
        int lsbAligned = (1 << depth) - 1;
        int rangeMin = 0, rangeMax = 0;
        try { rangeMin = view.RangeMin; rangeMax = view.RangeMax; } catch { }

        // Attempt 1: LSB-aligned value (spec default).
        if (lsbAligned >= rangeMin && (rangeMax == 0 || lsbAligned <= rangeMax))
        {
            if (TrySetRange(view, lsbAligned, "LSB-aligned")) return;
        }

        // Attempt 2: container max (MSB-aligned 12-in-16 case).
        if (rangeMax > 0 && TrySetRange(view, rangeMax, "container max (MSB-aligned)"))
            return;

        _log.Warn(Cat, $"RANGE could not be configured (depth={depth} desired={lsbAligned} RangeMin={rangeMin} RangeMax={rangeMax}); using SapView default.");
    }

    private bool TrySetRange(SapView view, int value, string label)
    {
        try
        {
            bool ok = view.SetParameter(SapView.Prm.RANGE, value);
            if (!ok)
            {
                _log.Debug(Cat, $"SapView.SetParameter(RANGE, {value}) [{label}] returned false: {SapManager.LastStatusMessage}");
                return false;
            }
            _log.Info(Cat, $"View RANGE set to {value} ({label})");
            return true;
        }
        catch (Exception ex)
        {
            _log.Debug(Cat, $"SapView.SetParameter(RANGE, {value}) [{label}] threw: {ex.Message}");
            return false;
        }
    }

    private void OnXferNotify(object sender, SapXferNotifyEventArgs args)
    {
        // DMA thread — keep this lean.
        long frame = Interlocked.Increment(ref _frameCount);

        // HOLD the lock while we touch SapView. This serialises with ApplyZoomToView
        // and TryTeardownSync so a wheel-driven SetScalingMode can never race a teardown
        // (which was a source of "crash while zooming during live grab").
        // Flat-field correction now lives ENTIRELY inside the camera (LA-CM-08K08A's
        // GenICam-driven on-board FFC — see CalibrationService). Pixels arriving here are
        // already corrected, so we just show them.
        SapBufferWithTrash? bufForEvent;
        int idxForEvent;
        lock (_lock)
        {
            if (_view != null)
            {
                try { _view.Show(); } catch { /* never let an exception cross back into Sapera */ }
            }
            bufForEvent = _buffers;
            idxForEvent = bufForEvent?.Index ?? 0;
        }

        // Notify subscribers (e.g. ImageSaveService) AFTER releasing the lock so a slow
        // subscriber can't stall the DMA thread waiting for us.
        var fr = FrameReady;
        if (fr != null && bufForEvent != null)
        {
            try { fr.Invoke(this, new FrameReadyEventArgs(bufForEvent, idxForEvent, frame)); }
            catch { /* swallow — never propagate into Sapera */ }
        }

        // Cheap FPS sample — both live (instantaneous) and host-buffer (averaged) rates.
        try
        {
            var x = sender as SapTransfer;
            if (x != null && x.UpdateFrameRateStatistics())
            {
                var stats = x.FrameRateStatistics;
                if (stats != null)
                {
                    float live = stats.IsLiveFrameRateAvailable ? stats.LiveFrameRate : 0f;
                    float host = stats.IsBufferFrameRateAvailable ? stats.BufferFrameRate : 0f;
                    lock (_lock)
                    {
                        _currentFps = live;
                        _hostFrameRate = host;
                    }
                }
            }
        }
        catch { }
    }

    private void OnXferTrashNotify(object sender, SapXferNotifyEventArgs args)
    {
        Interlocked.Increment(ref _trashCount);
    }

    private void ApplyZoomToView()
    {
        // Compute mapping OUTSIDE the lock (pure math, no Sapera).
        var (src, dest) = Zoom.ComputeMapping();
        if (src.Width <= 0 || dest.Width <= 0) return;

        // HOLD the lock during the SapView call. This serialises with both OnXferNotify
        // (which calls Show on the DMA thread) and TryTeardownSync (which nulls out and
        // destroys the SapView). Without this lock, a Disconnect mid-zoom or a wheel
        // event mid-paint could call into a destroyed native object → AccessViolation.
        lock (_lock)
        {
            var v = _view;
            if (v == null) return;
            try { v.SetScalingMode(src, dest); }
            catch (Exception ex) { _log.Warn(Cat, $"ApplyZoomToView failed: {ex.Message}"); }
        }
    }

    public async Task GrabAsync()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ViewerService));
        SapTransfer? xfer;
        lock (_lock) { xfer = _xfer; if (xfer == null || _isGrabbing) return; }

        await Task.Run(() =>
        {
            try
            {
                _log.Info(Cat, "Xfer.Grab()");
                SaperaHelper.Check("SapTransfer.Grab", xfer.Grab());
                lock (_lock) _isGrabbing = true;
            }
            catch (Exception ex) { _log.Error(Cat, "Grab failed", ex); throw; }
        }).ConfigureAwait(false);

        RaiseChanged();
    }

    public async Task FreezeAsync()
    {
        if (_disposed) return;
        SapTransfer? xfer;
        lock (_lock) { xfer = _xfer; if (xfer == null || !_isGrabbing) return; }

        await Task.Run(() =>
        {
            try
            {
                _log.Info(Cat, "Xfer.Freeze() then Wait(2000)");
                xfer.Freeze();
                xfer.Wait(2000);
                lock (_lock) { _isGrabbing = false; _currentFps = 0; _hostFrameRate = 0; }
            }
            catch (Exception ex) { _log.Error(Cat, "Freeze failed", ex); throw; }
        }).ConfigureAwait(false);

        RaiseChanged();
    }

    public async Task SnapAsync()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ViewerService));
        SapTransfer? xfer;
        lock (_lock) { xfer = _xfer; if (xfer == null || _isGrabbing) return; }

        await Task.Run(() =>
        {
            try
            {
                _log.Info(Cat, "Xfer.Snap(1)");
                SaperaHelper.Check("SapTransfer.Snap(1)", xfer.Snap(1));
                xfer.Wait(5000);
                lock (_lock) { _currentFps = 0; _hostFrameRate = 0; }
            }
            catch (Exception ex) { _log.Error(Cat, "Snap failed", ex); throw; }
        }).ConfigureAwait(false);

        RaiseChanged();
    }

    public int? ReadPixelValue(int imageX, int imageY)
    {
        if (imageX < 0 || imageY < 0) return null;
        SapBufferWithTrash? buf;
        lock (_lock) buf = _buffers;
        if (buf == null) return null;
        if (imageX >= buf.Width || imageY >= buf.Height) return null;

        int bytesPerPixel = buf.BytesPerPixel;
        if (bytesPerPixel < 1 || bytesPerPixel > 8) return null;

        // Use a stack-allocated byte buffer pinned via GCHandle. SapBuffer.ReadElement
        // copies one pixel into the supplied IntPtr. We do this on every mouse-move,
        // so allocation overhead matters — bytesPerPixel is small (1 or 2 for our cameras).
        byte[] bytes = new byte[bytesPerPixel];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(
            bytes, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            IntPtr addr = handle.AddrOfPinnedObject();
            bool ok = false;
            try { ok = buf.ReadElement(imageX, imageY, addr); }
            catch { return null; }
            if (!ok) return null;

            return bytesPerPixel switch
            {
                1 => bytes[0],
                2 => BitConverter.ToUInt16(bytes, 0),
                4 => (int)BitConverter.ToUInt32(bytes, 0),
                _ => null,
            };
        }
        finally
        {
            handle.Free();
        }
    }

    public async Task RebuildBuffersAsync(int newWidth, int newHeight, int newOffsetX)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ViewerService));
        if (newWidth < 64 || newWidth > 8192)
            throw new ArgumentOutOfRangeException(nameof(newWidth), $"Width {newWidth} outside allowed range [64..8192]");
        if (newHeight < 64 || newHeight > 8192)
            throw new ArgumentOutOfRangeException(nameof(newHeight), $"Height {newHeight} outside allowed range [64..8192]");
        if (newOffsetX < 0 || newOffsetX > 8168)
            throw new ArgumentOutOfRangeException(nameof(newOffsetX), $"OffsetX {newOffsetX} outside allowed range [0..8168]");

        Panel? panel; SapAcquisition? acq;
        bool wasGrabbing;
        lock (_lock)
        {
            panel = _hostPanel;
            acq = _camera.Acquisition;
            wasGrabbing = _isGrabbing;
        }
        if (panel == null) throw new InvalidOperationException("Viewer host not attached");
        if (acq == null) throw new InvalidOperationException("No active acquisition");

        _log.Info(Cat, $"RebuildBuffers: requested {newWidth} × {newHeight}  OffsetX={newOffsetX} (wasGrabbing={wasGrabbing})");

        // Auto-Freeze if grabbing. Same pattern as FFC writes.
        if (wasGrabbing)
        {
            try { await FreezeAsync().ConfigureAwait(false); }
            catch (Exception ex) { _log.Warn(Cat, $"RebuildBuffers: Freeze threw: {ex.Message} — continuing"); }
        }

        // Tear down the live chain (View → Xfer → Buffers), then rebuild with the
        // height override. TryTeardownSync also clears the FPS counters automatically.
        //
        // Recovery: if the grabber rejects the requested height (e.g. wrong multiple),
        // the chain is in a torn-down state. Rebuild once more with the CCF default so
        // the user retains a working live view + can retry from the Resolution card.
        Exception? primaryError = null;
        await Task.Run(() =>
        {
            try
            {
                TryTeardownSync();
                lock (_lock)
                {
                    _widthOverride = newWidth;
                    _heightOverride = newHeight;
                    _offsetXOverride = newOffsetX;
                }
                BuildViewerChain();
            }
            catch (Exception ex)
            {
                primaryError = ex;
                _log.Error(Cat, $"RebuildBuffers({newWidth} × {newHeight} @ X={newOffsetX}) failed", ex);
            }

            // Did the rebuild leave us with no chain? (BuildViewerChain's own catch
            // calls TryTeardownSync, so _view stays null on failure.)
            bool chainBuilt;
            lock (_lock) chainBuilt = _view != null;

            if (!chainBuilt)
            {
                int recoveryW = _initialBufferWidth   > 0 ? _initialBufferWidth   : 0;
                int recoveryH = _initialBufferHeight  > 0 ? _initialBufferHeight  : 0;
                int recoveryX = _initialBufferOffsetX;       // 0 is fine (CCF default for this camera)
                _log.Warn(Cat, $"Rebuild left chain torn down — attempting recovery with override w={recoveryW} h={recoveryH} offsetX={recoveryX} (0 = CCF default)");
                try
                {
                    lock (_lock) { _widthOverride = recoveryW; _heightOverride = recoveryH; _offsetXOverride = recoveryX; }
                    BuildViewerChain();
                    lock (_lock) chainBuilt = _view != null;
                    if (chainBuilt)
                        _log.Info(Cat, $"Recovery succeeded — chain rebuilt at {BufferWidth} × {BufferHeight}  OffsetX={BufferOffsetX}");
                }
                catch (Exception rex)
                {
                    _log.Error(Cat, "Recovery rebuild also failed", rex);
                }
            }
        }).ConfigureAwait(false);

        // Resume Grab AFTER recovery — if the primary attempt failed but recovery
        // rebuilt the chain at the previous size, we still want live frames back.
        // The primary error is rethrown at the very end so the caller can surface it.
        if (wasGrabbing)
        {
            try { await GrabAsync().ConfigureAwait(false); }
            catch (Exception ex) { _log.Error(Cat, $"RebuildBuffers: Grab resume failed: {ex.Message}"); }
        }

        _log.Info(Cat, $"RebuildBuffers done. Active buffer = {BufferWidth} × {BufferHeight}  OffsetX={BufferOffsetX}");

        if (primaryError != null) throw primaryError;
    }

    public async Task TearDownBeforeDisconnectAsync()
    {
        if (_disposed) return;
        // Forget the CCF default — the next Connect (possibly with a different CCF) re-captures
        // from its first BuildViewerChain. Rebuilds (RebuildBuffersAsync) do NOT clear it, so
        // Reset-to-default continues to return to the original CCF value during a session.
        lock (_lock) _initialBufferHeight = 0;
        await Task.Run(TryTeardownSync).ConfigureAwait(false);
    }

    private void TryTeardownSync()
    {
        SapView? v; SapTransfer? x; SapBufferWithTrash? b;
        lock (_lock)
        {
            v = _view; _view = null;
            x = _xfer; _xfer = null;
            b = _buffers; _buffers = null;
            _isGrabbing = false;
            _currentFps = 0;
            _hostFrameRate = 0;
        }

        if (v == null && x == null && b == null) return;

        _log.Info(Cat, "Viewer teardown: Xfer.Abort → destroy View → Xfer → Buffers");

        // Freeze/abort first if still grabbing.
        if (x != null)
        {
            try
            {
                if (x.Grabbing) { x.Abort(); x.Wait(2000); }
            }
            catch (Exception ex) { _log.Warn(Cat, $"Xfer.Abort threw: {ex.Message}"); }
        }

        // Reverse-dependency: View depends on Buffer; Xfer depends on Acq + Buffer.
        // Destroy View first so its callbacks stop touching the buffer.
        var e1 = SaperaHelper.SafeDestroy("SapView", v);
        if (e1 != null) _log.Error(Cat, e1.Message, e1);

        var e2 = SaperaHelper.SafeDestroy("SapTransfer", x);
        if (e2 != null) _log.Error(Cat, e2.Message, e2);

        var e3 = SaperaHelper.SafeDestroy("SapBufferWithTrash", b);
        if (e3 != null) _log.Error(Cat, e3.Message, e3);

        RaiseChanged();
    }

    private void RaiseChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _camera.StateChanged -= OnCameraStateChanged; } catch { }
        TryTeardownSync();
    }
}
