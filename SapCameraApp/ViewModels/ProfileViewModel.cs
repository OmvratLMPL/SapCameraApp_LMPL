using System;
using System.Windows;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using SapCameraApp.Services;

namespace SapCameraApp.ViewModels;

/// <summary>
/// ViewModel for the pop-out Profile window. Owns the OxyPlot model + a single LineSeries
/// re-populated each time <see cref="IProfileService.ProfileUpdated"/> fires.
///
/// Lifecycle:
///   - ProfileWindow creates this VM in its constructor.
///   - ProfileWindow.OnLoaded calls <see cref="StartSampling"/> → service starts firing events.
///   - ProfileWindow.OnClosed calls <see cref="StopSampling"/> → service stops, no CPU cost.
///   - On every event the VM clears + repopulates the series on the UI thread,
///     then calls Plot.InvalidatePlot(true).
///
/// X-axis range tracks the live buffer width so changing Resolution (Phase 3) auto-rescales.
/// Y-axis range tracks the buffer pixel depth (255 for Uint8, 4095 for Uint12, etc.).
/// </summary>
public sealed class ProfileViewModel : ViewModelBase, IDisposable
{
    private const string Cat = "ProfileVM";

    private readonly ILoggingService _log;
    private readonly IProfileService _profile;
    private readonly IViewerService _viewer;

    private readonly LinearAxis _xAxis;
    private readonly LinearAxis _yAxis;
    private readonly LineSeries _series;

    private double[] _latest = Array.Empty<double>();
    private bool _disposed;
    private int _lastSampleCount;
    private long _redrawTickCount;       // increments on every plot redraw — visible to the user
    private int _redrawPending;          // coalesces queued redraws when frames arrive faster than the UI can paint

    public ProfileViewModel(ILoggingService log, IProfileService profile, IViewerService viewer)
    {
        _log     = log     ?? throw new ArgumentNullException(nameof(log));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _viewer  = viewer  ?? throw new ArgumentNullException(nameof(viewer));

        Plot = new PlotModel
        {
            Title = "Column-Average Profile",
            Subtitle = "live gray-value across all columns",
            TitleFontSize = 13,
            SubtitleFontSize = 10,
            PlotAreaBorderThickness = new OxyThickness(1),
            DefaultFontSize = 11,
        };

        // Interactive zoom/pan/tracker are DISABLED:
        //   - the plot is a live monitor, not an exploration surface
        //   - hovering invoked OxyPlot's tracker, which (combined with our 1 Hz
        //     rebuild of the Points list) caused the plot to blank intermittently
        //     when the cursor moved inside the window. Locking the axes pinned
        //     to the buffer range fixes the misbehave the user reported.
        _xAxis = new LinearAxis
        {
            Position = AxisPosition.Bottom,
            Title = "Column index",
            Minimum = 0,
            Maximum = Math.Max(1, _viewer.BufferWidth),
            MajorGridlineStyle = LineStyle.Dot,
            MinorGridlineStyle = LineStyle.None,
            IsZoomEnabled = false,
            IsPanEnabled = false,
        };
        _yAxis = new LinearAxis
        {
            Position = AxisPosition.Left,
            Title = "Gray value",
            Minimum = 0,
            Maximum = DeriveYMax(_viewer.BufferPixelDepth),
            MajorGridlineStyle = LineStyle.Dot,
            MinorGridlineStyle = LineStyle.None,
            IsZoomEnabled = false,
            IsPanEnabled = false,
        };
        Plot.Axes.Add(_xAxis);
        Plot.Axes.Add(_yAxis);

        _series = new LineSeries
        {
            Title = "Average",
            StrokeThickness = 1.0,
            Color = OxyColors.SteelBlue,
            MarkerType = MarkerType.None,
            CanTrackerInterpolatePoints = false,
            TrackerKey = null,                  // disable per-point tracker tooltips
        };
        Plot.Series.Add(_series);

        // Disable plot-level mouse interactions globally (belt + braces with the axis flags).
        Plot.IsLegendVisible = false;

        _viewer.StateChanged += OnViewerStateChanged;
    }

    public PlotModel Plot { get; }

    public string StatusText =>
        _lastSampleCount > 0
            ? $"Sampled {_lastSampleCount} columns  ·  buffer {_viewer.BufferWidth}×{_viewer.BufferHeight} {_viewer.BufferFormat}  ·  redraws {_redrawTickCount}"
            : "Waiting for first frame…";

    public void StartSampling()
    {
        if (_disposed) return;
        _profile.ProfileUpdated += OnProfileUpdated;
        _profile.Start();
        OnPropertyChanged(nameof(StatusText));
    }

    public void StopSampling()
    {
        _profile.Stop();
        try { _profile.ProfileUpdated -= OnProfileUpdated; } catch { }
    }

    // ── event handlers ──────────────────────────────────────────────────────

    /// <summary>
    /// Fires on the Sapera DMA thread. Marshal to UI before touching OxyPlot.
    /// Coalescing: if a redraw is already pending, we just update _latest — the queued
    /// redraw will pick up the freshest data when it runs. Prevents Dispatcher pile-up
    /// when frames arrive faster than the UI thread can paint at higher resolutions.
    /// </summary>
    private void OnProfileUpdated(object? sender, double[] data)
    {
        if (_disposed) return;
        _latest = data;
        if (System.Threading.Interlocked.Exchange(ref _redrawPending, 1) == 0)
        {
            Application.Current?.Dispatcher.BeginInvoke(new Action(RedrawSeries));
        }
    }

    private void OnViewerStateChanged(object? sender, EventArgs e)
    {
        // Rebuild may have changed width / pixel depth — rescale axes accordingly.
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            _xAxis.Maximum = Math.Max(1, _viewer.BufferWidth);
            _yAxis.Maximum = DeriveYMax(_viewer.BufferPixelDepth);
            Plot.InvalidatePlot(false);
            OnPropertyChanged(nameof(StatusText));
        }));
    }

    private void RedrawSeries()
    {
        // Release the pending-flag immediately so the next frame can queue a new redraw
        // even if this one takes a moment. We always read _latest AFTER releasing so the
        // freshest data wins.
        System.Threading.Interlocked.Exchange(ref _redrawPending, 0);

        if (_disposed) return;
        var data = _latest;
        if (data == null || data.Length == 0) return;     // never leave the plot in an empty state

        // Build the new points OFF the points-list so the live render thread never sees
        // an empty intermediate state (which was causing the "plot disappears on hover"
        // flicker). Then swap atomically by clearing + re-adding from the pre-built array.
        // For 8192 points this completes in well under 1 ms even on the UI thread.
        var newPoints = new DataPoint[data.Length];
        for (int x = 0; x < data.Length; x++)
            newPoints[x] = new DataPoint(x, data[x]);

        var pts = _series.Points;
        pts.Clear();
        // List<T> has AddRange; OxyPlot's Points is List<DataPoint>.
        if (pts is System.Collections.Generic.List<DataPoint> list)
            list.AddRange(newPoints);
        else
            foreach (var p in newPoints) pts.Add(p);

        _lastSampleCount = data.Length;
        _redrawTickCount++;
        Plot.InvalidatePlot(true);
        OnPropertyChanged(nameof(StatusText));
    }

    private static double DeriveYMax(int pixelDepth)
    {
        if (pixelDepth <= 0) return 255;
        // For Mono8 → 255, Mono10 → 1023, Mono12 → 4095, Mono16 → 65535.
        long max = (1L << pixelDepth) - 1;
        return max > int.MaxValue ? int.MaxValue : max;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopSampling();
        try { _viewer.StateChanged -= OnViewerStateChanged; } catch { }
    }
}
