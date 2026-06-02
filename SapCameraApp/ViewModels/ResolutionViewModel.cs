using System;
using System.Threading.Tasks;
using System.Windows;
using SapCameraApp.Helpers;
using SapCameraApp.Models;
using SapCameraApp.Services;

namespace SapCameraApp.ViewModels;

/// <summary>
/// ViewModel for the RESOLUTION card.
///
/// Phases:
///   2 — Buffer Height (done)
///   3 — Width ROI (this revision)        — single Apply commits both Width AND Height
///   4 — Pixel Format (future, may add a dropdown)
///
/// Workflow:
///   1. User edits Width and/or Height (numeric inputs)
///   2. <see cref="HasPendingChange"/> flips true → Apply enables
///   3. User clicks Apply:
///      a. snapshot the camera's <c>flatfieldCalibrationPRNUStatus</c>
///      b. <see cref="IViewerService.RebuildBuffersAsync"/> auto-Freezes (if grabbing),
///         tears down View → Xfer → Buffers, programs CROP_WIDTH + CROP_HEIGHT on the
///         grabber, rebuilds the buffer chain, auto-Grabs again
///      c. re-snapshot PRNU status
///      d. if status was 'Good' before and is no longer 'Good' after → rollback automatically
///         (rebuild at the previous dims) so the user never ends up with broken calibration
///   4. Reset restores BOTH width and height to the CCF defaults captured at first Connect.
/// </summary>
public sealed class ResolutionViewModel : ViewModelBase, IDisposable
{
    private const string Cat = "ResolutionVM";

    private const int MinDim = 64;
    private const int MaxDim = 8192;
    // Per Phase 3.5 spec: OffsetX may go 0..8168 (gives at least 24 pixels of remaining
    // width). Combined `OffsetX + Width ≤ 8192` constraint is enforced by the grabber
    // and surfaced via auto-rollback.
    private const int MinOffsetXValue = 0;
    private const int MaxOffsetXValue = 8168;

    private readonly ILoggingService _log;
    private readonly IViewerService _viewer;
    private readonly ICameraService _camera;
    private readonly ICalibrationService _calibration;

    private int _pendingWidth;
    private int _pendingHeight;
    private int _pendingOffsetX;
    private bool _busy;
    private string _status = string.Empty;

    public ResolutionViewModel(ILoggingService log, IViewerService viewer,
                               ICameraService camera, ICalibrationService calibration)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _viewer = viewer ?? throw new ArgumentNullException(nameof(viewer));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _calibration = calibration ?? throw new ArgumentNullException(nameof(calibration));

        _camera.StateChanged += OnCameraStateChanged;
        _viewer.StateChanged += OnViewerStateChanged;

        ApplyCommand = new RelayCommand(async _ => await ApplyAsync(), _ => CanApply);
        ResetCommand = new RelayCommand(async _ => await ResetAsync(), _ => CanReset);

        _pendingWidth   = _viewer.BufferWidth  > 0 ? _viewer.BufferWidth  : 8192;
        _pendingHeight  = _viewer.BufferHeight > 0 ? _viewer.BufferHeight : 2048;
        _pendingOffsetX = _viewer.BufferOffsetX;
    }

    public RelayCommand ApplyCommand { get; }
    public RelayCommand ResetCommand { get; }

    // ── read-only constants for XAML hints ────────────────────────
    public int MinWidth   => MinDim;
    public int MaxWidth   => MaxDim;
    public int MinHeight  => MinDim;
    public int MaxHeight  => MaxDim;
    public int MinOffsetX => MinOffsetXValue;
    public int MaxOffsetX => MaxOffsetXValue;
    public int SensorMaxWidth => MaxDim;

    // ── live state mirrored from the services ─────────────────────
    public int CurrentWidth    => _viewer.BufferWidth;
    public int CurrentHeight   => _viewer.BufferHeight;
    public int CurrentOffsetX  => _viewer.BufferOffsetX;
    public string CurrentFormat => _viewer.BufferFormat;
    public int CcfDefaultWidth   => _viewer.InitialBufferWidth;
    public int CcfDefaultHeight  => _viewer.InitialBufferHeight;
    public int CcfDefaultOffsetX => _viewer.InitialBufferOffsetX;

    public string CurrentBufferLine =>
        _viewer.BufferWidth > 0
            ? $"Current buffer: {_viewer.BufferWidth} × {_viewer.BufferHeight}  @ X={_viewer.BufferOffsetX}  ({_viewer.BufferFormat})"
            : "Current buffer: (not connected)";

    public string PendingLine =>
        HasPendingChange
            ? $"Pending change: Yes — {_viewer.BufferWidth} × {_viewer.BufferHeight} @ X={_viewer.BufferOffsetX} → {_pendingWidth} × {_pendingHeight} @ X={_pendingOffsetX}"
            : "Pending change: No";

    // ── pending inputs ────────────────────────────────────────────
    public int PendingWidth
    {
        get => _pendingWidth;
        set
        {
            int clamped = Math.Max(MinDim, Math.Min(MaxDim, value));
            if (SetProperty(ref _pendingWidth, clamped))
            {
                OnPropertyChanged(nameof(HasPendingChange));
                OnPropertyChanged(nameof(PendingLine));
                RefreshCommands();
            }
        }
    }

    public int PendingHeight
    {
        get => _pendingHeight;
        set
        {
            int clamped = Math.Max(MinDim, Math.Min(MaxDim, value));
            if (SetProperty(ref _pendingHeight, clamped))
            {
                OnPropertyChanged(nameof(HasPendingChange));
                OnPropertyChanged(nameof(PendingLine));
                RefreshCommands();
            }
        }
    }

    public int PendingOffsetX
    {
        get => _pendingOffsetX;
        set
        {
            int clamped = Math.Max(MinOffsetXValue, Math.Min(MaxOffsetXValue, value));
            if (SetProperty(ref _pendingOffsetX, clamped))
            {
                OnPropertyChanged(nameof(HasPendingChange));
                OnPropertyChanged(nameof(PendingLine));
                RefreshCommands();
            }
        }
    }

    public bool HasPendingChange =>
        _viewer.IsReady
        && (_pendingWidth   != _viewer.BufferWidth
         || _pendingHeight  != _viewer.BufferHeight
         || _pendingOffsetX != _viewer.BufferOffsetX);

    public bool Busy
    {
        get => _busy;
        private set { if (SetProperty(ref _busy, value)) RefreshCommands(); }
    }

    public string StatusMessage
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    private bool Connected => _camera.State == CameraConnectionState.Connected;

    public bool IsCardEnabled => Connected && _viewer.IsReady;

    public bool CanApply => Connected && _viewer.IsReady && HasPendingChange && !Busy;

    public bool CanReset =>
        Connected
        && _viewer.IsReady
        && !Busy
        && _viewer.InitialBufferWidth  > 0
        && _viewer.InitialBufferHeight > 0
        && (_pendingWidth   != _viewer.InitialBufferWidth
         || _pendingHeight  != _viewer.InitialBufferHeight
         || _pendingOffsetX != _viewer.InitialBufferOffsetX);

    // ── commands ──────────────────────────────────────────────────

    private async Task ApplyAsync()
    {
        if (!CanApply) return;
        Busy = true;
        int targetW = _pendingWidth;
        int targetH = _pendingHeight;
        int targetX = _pendingOffsetX;
        int prevW   = _viewer.BufferWidth;
        int prevH   = _viewer.BufferHeight;
        int prevX   = _viewer.BufferOffsetX;

        try
        {
            // Defensive client-side check (the grabber will also enforce this):
            // OffsetX + Width must not exceed sensor max.
            if (targetX + targetW > MaxDim)
            {
                StatusMessage = $"Invalid combo: OffsetX ({targetX}) + Width ({targetW}) = {targetX + targetW} > {MaxDim}. Reduce one.";
                _log.Warn(Cat, $"Apply rejected pre-flight: {targetX} + {targetW} = {targetX + targetW} > {MaxDim}");
                return;
            }

            // Snapshot calibration BEFORE the rebuild so we can detect invalidation.
            // ReadCurrentPrnuStatusAsync returns empty if the feature is absent.
            string prnuBefore = await _calibration.ReadCurrentPrnuStatusAsync().ConfigureAwait(true);
            _log.Info(Cat, $"Apply: pre-rebuild PRNU status = '{prnuBefore}'  ({prevW} × {prevH} @ X={prevX} → {targetW} × {targetH} @ X={targetX})");

            StatusMessage = $"Rebuilding buffers at {targetW} × {targetH}  OffsetX={targetX}…";
            await _viewer.RebuildBuffersAsync(targetW, targetH, targetX).ConfigureAwait(true);

            // Snapshot AFTER and compare.
            string prnuAfter = await _calibration.ReadCurrentPrnuStatusAsync().ConfigureAwait(true);
            _log.Info(Cat, $"Apply: post-rebuild PRNU status = '{prnuAfter}'");

            // Rollback rule (per user requirement #5 — resolution change must never
            // invalidate calibration): if PRNU was 'Good' before and is anything else now,
            // restore the previous dimensions so the FFC table the user already calibrated
            // stays valid.
            bool wasGood    = !string.IsNullOrEmpty(prnuBefore) && prnuBefore.Equals("Good", StringComparison.OrdinalIgnoreCase);
            bool stillGood  = !string.IsNullOrEmpty(prnuAfter)  && prnuAfter.Equals("Good",  StringComparison.OrdinalIgnoreCase);
            if (wasGood && !stillGood)
            {
                _log.Warn(Cat, $"Calibration invalidated by resolution change (PRNU '{prnuBefore}' → '{prnuAfter}'). Rolling back to {prevW} × {prevH} @ X={prevX}.");
                StatusMessage = $"Rolled back — resolution change would have invalidated calibration ('{prnuBefore}' → '{prnuAfter}')";
                await _viewer.RebuildBuffersAsync(prevW, prevH, prevX).ConfigureAwait(true);
                _pendingWidth   = _viewer.BufferWidth;
                _pendingHeight  = _viewer.BufferHeight;
                _pendingOffsetX = _viewer.BufferOffsetX;
                return;
            }

            StatusMessage = $"Buffer = {_viewer.BufferWidth} × {_viewer.BufferHeight} @ X={_viewer.BufferOffsetX}";
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "Apply failed", ex);
            StatusMessage = $"Apply failed: {ex.Message}";
        }
        finally
        {
            Busy = false;
            RefreshAll();
        }
    }

    private async Task ResetAsync()
    {
        if (!CanReset) return;
        int targetW = _viewer.InitialBufferWidth;
        int targetH = _viewer.InitialBufferHeight;
        int targetX = _viewer.InitialBufferOffsetX;
        Busy = true;
        try
        {
            StatusMessage = $"Resetting to CCF default ({targetW} × {targetH} @ X={targetX})…";
            _log.Info(Cat, $"User Reset: → CCF default {targetW} × {targetH} @ X={targetX}");
            await _viewer.RebuildBuffersAsync(targetW, targetH, targetX).ConfigureAwait(true);
            _pendingWidth   = _viewer.BufferWidth;
            _pendingHeight  = _viewer.BufferHeight;
            _pendingOffsetX = _viewer.BufferOffsetX;
            StatusMessage = $"Buffer reset to {_viewer.BufferWidth} × {_viewer.BufferHeight} @ X={_viewer.BufferOffsetX}";
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "Reset failed", ex);
            StatusMessage = $"Reset failed: {ex.Message}";
        }
        finally
        {
            Busy = false;
            RefreshAll();
        }
    }

    // ── event plumbing ────────────────────────────────────────────

    private void OnCameraStateChanged(object? sender, CameraConnectionState state)
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (state == CameraConnectionState.Connected && _viewer.IsReady && _viewer.BufferHeight > 0)
            {
                _pendingWidth   = _viewer.BufferWidth;
                _pendingHeight  = _viewer.BufferHeight;
                _pendingOffsetX = _viewer.BufferOffsetX;
            }
            RefreshAll();
        }));
    }

    private void OnViewerStateChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_viewer.IsReady && _viewer.BufferHeight > 0 && !Busy)
            {
                _pendingWidth   = _viewer.BufferWidth;
                _pendingHeight  = _viewer.BufferHeight;
                _pendingOffsetX = _viewer.BufferOffsetX;
            }
            RefreshAll();
        }));
    }

    private void RefreshAll()
    {
        OnPropertyChanged(nameof(IsCardEnabled));
        OnPropertyChanged(nameof(CurrentWidth));
        OnPropertyChanged(nameof(CurrentHeight));
        OnPropertyChanged(nameof(CurrentOffsetX));
        OnPropertyChanged(nameof(CurrentFormat));
        OnPropertyChanged(nameof(CcfDefaultWidth));
        OnPropertyChanged(nameof(CcfDefaultHeight));
        OnPropertyChanged(nameof(CcfDefaultOffsetX));
        OnPropertyChanged(nameof(CurrentBufferLine));
        OnPropertyChanged(nameof(PendingLine));
        OnPropertyChanged(nameof(HasPendingChange));
        OnPropertyChanged(nameof(PendingWidth));
        OnPropertyChanged(nameof(PendingHeight));
        OnPropertyChanged(nameof(PendingOffsetX));
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        ApplyCommand.RaiseCanExecuteChanged();
        ResetCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        try { _camera.StateChanged -= OnCameraStateChanged; } catch { }
        try { _viewer.StateChanged -= OnViewerStateChanged; } catch { }
    }
}
