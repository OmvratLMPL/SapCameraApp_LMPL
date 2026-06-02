using System;
using System.Threading;
using DALSA.SaperaLT.SapClassBasic;

namespace SapCameraApp.Services;

/// <summary>
/// Phase 7 — Column-average line profile sampler.
///
/// Subscribes to <see cref="IViewerService.FrameReady"/>. On every Nth frame (default = 4
/// for ~1 Hz at 4.9 fps) it:
///   1. Pins the SapBuffer with GetAddress (unsafe pointer access)
///   2. Walks all rows × all columns, accumulating per-column sums
///   3. Divides to produce a column-average gray array
///   4. Releases the address
///   5. Fires <see cref="ProfileUpdated"/> on the DMA thread — subscribers must marshal
///      to the UI thread themselves if they touch UI
///
/// Throughput: 8192 × 2048 byte-reads ≈ 16 MB sequential = a few ms on a modern CPU.
/// Negligible at sampling intervals of 1 Hz.
///
/// Supports Uint8 (Mono8) buffers today. Uint16 (Mono12 packed in 16-bit) added later if needed.
/// </summary>
public sealed class ProfileService : IProfileService
{
    private const string Cat = "ProfileService";

    // Sample EVERY frame so the plot tracks live changes (calibration toggling, gain
    // changes, scene movement). At 4.9 fps × 16 MB read + per-column sum = a few ms of
    // CPU per frame — trivial. UI thread comfortably handles the resulting redraws.
    // Bump higher (4 or 8) only if profiling shows we're eating real CPU on a slow box.
    private const int FrameSampleStride = 1;

    private readonly ILoggingService _log;
    private readonly IViewerService _viewer;
    private readonly object _gate = new();

    private bool _isActive;
    private long _frameCounter;
    private bool _disposed;

    public ProfileService(ILoggingService log, IViewerService viewer)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _viewer = viewer ?? throw new ArgumentNullException(nameof(viewer));
    }

    public bool IsActive { get { lock (_gate) return _isActive; } }

    public event EventHandler<double[]>? ProfileUpdated;

    public void Start()
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_isActive) return;
            _isActive = true;
            _viewer.FrameReady += OnFrameReady;
            _frameCounter = 0;
            _log.Info(Cat, "Line profile sampling started");
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_isActive) return;
            _isActive = false;
            try { _viewer.FrameReady -= OnFrameReady; } catch { }
            _log.Info(Cat, "Line profile sampling stopped");
        }
    }

    private void OnFrameReady(object? sender, FrameReadyEventArgs e)
    {
        // Skip most frames — only sample every FrameSampleStride'th.
        long n = Interlocked.Increment(ref _frameCounter);
        if ((n % FrameSampleStride) != 0) return;
        if (_disposed) return;

        try
        {
            ComputeAndPublish(e.Buffer);
        }
        catch (Exception ex)
        {
            // Never let an exception cross back into Sapera's DMA notification path.
            _log.Warn(Cat, $"OnFrameReady threw: {ex.Message}");
        }
    }

    private void ComputeAndPublish(SapBuffer buffer)
    {
        int width = buffer.Width;
        int height = buffer.Height;
        int bytesPerPixel = buffer.BytesPerPixel;
        if (width <= 0 || height <= 0 || bytesPerPixel < 1) return;

        // Pin the buffer once for the whole computation.
        IntPtr addr = IntPtr.Zero;
        bool gotAddr = false;
        try { gotAddr = buffer.GetAddress(out addr); }
        catch (Exception ex) { _log.Debug(Cat, $"GetAddress threw: {ex.Message}"); return; }
        if (!gotAddr || addr == IntPtr.Zero) return;

        var averages = new double[width];
        try
        {
            int pitch = buffer.Pitch;     // bytes per row
            if (bytesPerPixel == 1)
            {
                ColumnAverageMono8(addr, width, height, pitch, averages);
            }
            else if (bytesPerPixel == 2)
            {
                ColumnAverageMono16(addr, width, height, pitch, averages);
            }
            else
            {
                // Unsupported bit depth for now (e.g. RGB or 32-bit) — bail quietly.
                return;
            }
        }
        finally
        {
            try { buffer.ReleaseAddress(addr); } catch { }
        }

        // Fire on this (DMA) thread. Subscribers responsible for marshalling to UI thread.
        var handler = ProfileUpdated;
        if (handler != null)
        {
            try { handler(this, averages); }
            catch (Exception ex) { _log.Warn(Cat, $"ProfileUpdated subscriber threw: {ex.Message}"); }
        }
    }

    // ── unsafe inner loops ──────────────────────────────────────────────────

    private static unsafe void ColumnAverageMono8(IntPtr basePtr, int width, int height, int pitch, double[] averages)
    {
        // Sum into a long[] (avoids per-row double accumulation overhead), divide at end.
        long[] sums = new long[width];
        byte* baseB = (byte*)basePtr.ToPointer();
        for (int y = 0; y < height; y++)
        {
            byte* row = baseB + (long)y * pitch;
            for (int x = 0; x < width; x++)
                sums[x] += row[x];
        }
        double invH = 1.0 / height;
        for (int x = 0; x < width; x++)
            averages[x] = sums[x] * invH;
    }

    private static unsafe void ColumnAverageMono16(IntPtr basePtr, int width, int height, int pitch, double[] averages)
    {
        long[] sums = new long[width];
        byte* baseB = (byte*)basePtr.ToPointer();
        for (int y = 0; y < height; y++)
        {
            ushort* row = (ushort*)(baseB + (long)y * pitch);
            for (int x = 0; x < width; x++)
                sums[x] += row[x];
        }
        double invH = 1.0 / height;
        for (int x = 0; x < width; x++)
            averages[x] = sums[x] * invH;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
