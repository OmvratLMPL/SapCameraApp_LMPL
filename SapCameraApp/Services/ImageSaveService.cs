using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using DALSA.SaperaLT.SapClassBasic;
using SapCameraApp.Models;

namespace SapCameraApp.Services;

/// <summary>
/// Background-channel image saver.
///
/// Pipeline:
///   Sapera DMA thread (XferNotify)
///       → IViewerService.FrameReady fires (Buffer, BufferIndex, FrameNumber)
///       → ImageSaveService.OnFrameReady captures (BufferIndex, generatedFilename)
///       → TryWrite to bounded Channel (32 deep, drop-oldest on overflow)
///   Worker thread
///       → ReadAllAsync from channel
///       → SapBuffer.Save(path, options, bufferIndex, 1)
///       → increment Saved or Failed counter, set LastFile / LastError
///
/// Why this is safe:
///   - The DMA thread never blocks — TryWrite is non-blocking; drop on overflow.
///   - The worker thread holds a reference to the live SapBuffer captured at the
///     XferNotify moment. Sapera's buffer lifecycle protects the buffer slot from
///     being overwritten while a save is in progress.
///   - The Save itself runs off the DMA thread, so slow PNG/JPG compression
///     never stalls acquisition.
/// </summary>
public sealed class ImageSaveService : IImageSaveService
{
    private const string Cat = "ImageSaveService";
    private const int ChannelCapacity = 32;

    private readonly ILoggingService _log;
    private readonly ICameraService _camera;
    private readonly IViewerService _viewer;

    private readonly Channel<SaveRequest> _queue;
    private readonly object _settingsLock = new();
    private CancellationTokenSource? _workerCts;
    private Task? _worker;
    private bool _continuousActive;
    private bool _disposed;

    private ImageSaveSettings _settings;
    private long _savedCount;
    private long _failedCount;
    private long _droppedCount;
    private string _lastFile = "";
    private string _lastError = "";

    public ImageSaveService(ILoggingService log, ICameraService camera, IViewerService viewer)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _viewer = viewer ?? throw new ArgumentNullException(nameof(viewer));

        _settings = ImageSaveSettings.Default(AppContext.BaseDirectory);

        _queue = Channel.CreateBounded<SaveRequest>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        _viewer.FrameReady += OnFrameReady;
        _camera.StateChanged += OnCameraStateChanged;
        _camera.RegisterLifecycleHook(this);
    }

    public ImageSaveSettings Settings { get { lock (_settingsLock) return _settings; } }

    public ImageSaveStats Stats =>
        new(
            SavedCount: Interlocked.Read(ref _savedCount),
            FailedCount: Interlocked.Read(ref _failedCount),
            DroppedCount: Interlocked.Read(ref _droppedCount),
            QueueDepth: _queue.Reader.Count,
            LastFile: _lastFile,
            LastError: _lastError);

    public bool IsContinuousActive => Volatile.Read(ref _continuousActive);

    public event EventHandler? StateChanged;
    public event EventHandler<ImageSaveStats>? StatsChanged;

    public void UpdateSettings(ImageSaveSettings settings)
    {
        lock (_settingsLock)
        {
            _settings = settings ?? ImageSaveSettings.Default(AppContext.BaseDirectory);
        }
        TryEnsureDirectory(_settings.Folder);
        RaiseChanged();
    }

    public void StartContinuous()
    {
        if (_disposed) return;
        if (Volatile.Read(ref _continuousActive)) return;

        TryEnsureDirectory(_settings.Folder);

        Volatile.Write(ref _continuousActive, true);
        EnsureWorkerRunning();
        _log.Info(Cat, "Continuous saving started");
        RaiseChanged();
    }

    public void StopContinuous()
    {
        if (!Volatile.Read(ref _continuousActive)) return;
        Volatile.Write(ref _continuousActive, false);
        _log.Info(Cat, "Continuous saving stopped");
        RaiseChanged();
    }

    public async Task<bool> SaveCurrentFrameAsync()
    {
        if (_disposed) return false;

        SapBuffer? buf = _viewer.LiveBuffer;
        int idx = _viewer.LiveBufferIndex;
        if (buf == null)
        {
            _log.Warn(Cat, "SaveCurrentFrame: no live buffer (not connected/grabbing)");
            return false;
        }

        TryEnsureDirectory(_settings.Folder);
        var req = new SaveRequest(idx, GenerateFilename(_settings), _settings.Format);
        return await Task.Run(() => SaveOne(buf, req)).ConfigureAwait(false);
    }

    private void OnFrameReady(object? sender, FrameReadyEventArgs e)
    {
        if (_disposed) return;
        if (!Volatile.Read(ref _continuousActive)) return;

        ImageSaveSettings snap;
        lock (_settingsLock) snap = _settings;

        var req = new SaveRequest(e.BufferIndex, GenerateFilename(snap), snap.Format);
        if (!_queue.Writer.TryWrite(req))
        {
            Interlocked.Increment(ref _droppedCount);
        }
    }

    private void OnCameraStateChanged(object? sender, CameraConnectionState s)
    {
        if (s == CameraConnectionState.Disconnected || s == CameraConnectionState.Error)
        {
            if (Volatile.Read(ref _continuousActive))
            {
                _log.Info(Cat, "Camera disconnected — stopping continuous save");
                StopContinuous();
            }
        }
    }

    private void EnsureWorkerRunning()
    {
        if (_worker != null && !_worker.IsCompleted) return;
        _workerCts = new CancellationTokenSource();
        var ct = _workerCts.Token;
        _worker = Task.Run(() => WorkerLoop(ct), ct);
    }

    private async Task WorkerLoop(CancellationToken ct)
    {
        _log.Debug(Cat, "Worker loop started");
        try
        {
            await foreach (var req in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested) break;
                var buf = _viewer.LiveBuffer;
                if (buf == null)
                {
                    Interlocked.Increment(ref _failedCount);
                    _lastError = "No live buffer";
                    continue;
                }
                SaveOne(buf, req);
                StatsChanged?.Invoke(this, Stats);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Error(Cat, "Worker loop crashed", ex);
        }
        finally
        {
            _log.Debug(Cat, "Worker loop ended");
        }
    }

    private bool SaveOne(SapBuffer buf, SaveRequest req)
    {
        try
        {
            bool ok = buf.Save(req.FullPath, req.Format.ToSaperaOptions(), req.BufferIndex, 1);
            if (!ok)
            {
                Interlocked.Increment(ref _failedCount);
                _lastError = $"SapBuffer.Save returned false: {SapManager.LastStatusMessage}";
                _log.Error(Cat, $"Save failed: {_lastError} (file={req.FullPath})");
                return false;
            }
            Interlocked.Increment(ref _savedCount);
            _lastFile = req.FullPath;
            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failedCount);
            _lastError = ex.Message;
            _log.Error(Cat, $"Save threw ({req.FullPath}): {ex.Message}", ex);
            return false;
        }
    }

    private static string GenerateFilename(ImageSaveSettings s)
    {
        var now = DateTime.Now;
        string ext = s.Format.ToExtension();
        string name = $"Frame_{now:yyyyMMdd_HHmmss}_{now:fff}.{ext}";
        return Path.Combine(s.Folder, name);
    }

    private void TryEnsureDirectory(string folder)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(folder) && !Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
                _log.Info(Cat, $"Created save folder: {folder}");
            }
        }
        catch (Exception ex)
        {
            _log.Warn(Cat, $"CreateDirectory({folder}) failed: {ex.Message}");
        }
    }

    private void RaiseChanged()
    {
        try { StateChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { _log.Warn(Cat, $"StateChanged handler threw: {ex.Message}"); }
    }

    public async Task TearDownBeforeDisconnectAsync()
    {
        Volatile.Write(ref _continuousActive, false);
        _workerCts?.Cancel();
        if (_worker != null)
        {
            try { await _worker.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            _worker = null;
        }
        _workerCts?.Dispose();
        _workerCts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Volatile.Write(ref _continuousActive, false);
        try { _viewer.FrameReady -= OnFrameReady; } catch { }
        try { _camera.StateChanged -= OnCameraStateChanged; } catch { }
        _workerCts?.Cancel();
        _queue.Writer.TryComplete();
        try { _worker?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _workerCts?.Dispose();
    }

    private sealed record SaveRequest(int BufferIndex, string FullPath, ImageFileFormat Format);
}
