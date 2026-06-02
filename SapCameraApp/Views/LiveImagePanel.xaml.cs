using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using WfPanel = System.Windows.Forms.Panel;
using WfDock = System.Windows.Forms.DockStyle;
using WfMouseEventArgs = System.Windows.Forms.MouseEventArgs;
using WfMouseButtons = System.Windows.Forms.MouseButtons;
using WfControl = System.Windows.Forms.Control;
using WfKeys = System.Windows.Forms.Keys;
using DrawingColor = System.Drawing.Color;
using SapCameraApp.Services;

namespace SapCameraApp.Views;

/// <summary>
/// CamExpert-style image display:
///   - Sub-header bar with cursor pixel coords, pixel value, frame rate, resolution
///   - Image area (WindowsFormsHost → WinForms Panel → SapView paints into HWND)
///   - WPF ScrollBars on right and bottom, shown only when zoomed above fit
///   - Light grey (#ECECEC) viewport background
///   - Image anchored TOP-LEFT (handled by ZoomController.ComputeMapping)
///
/// Mouse contract (CamExpert-style):
///   - Wheel up/down                : zoom around cursor (1.25× per click)
///   - Ctrl + Wheel up/down         : fine zoom (1.05× per click)
///   - Left-drag / Middle-drag      : pan (only when zoomed above fit)
///   - Double-click                 : reset to initial ~45% fit
///   - Move (no button)             : updates sub-header (Position + Value)
///
/// Pixel-value sampling is throttled to ~20 Hz so heavy mouse movement doesn't
/// hammer SapBuffer.ReadElement on the live buffer.
/// </summary>
public partial class LiveImagePanel : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty ViewerServiceProperty =
        DependencyProperty.Register(
            nameof(ViewerService),
            typeof(IViewerService),
            typeof(LiveImagePanel),
            new PropertyMetadata(null, OnViewerServiceChanged));

    public static readonly DependencyProperty PositionTextProperty =
        DependencyProperty.Register(nameof(PositionText), typeof(string), typeof(LiveImagePanel),
            new PropertyMetadata("Pixel data not available"));

    public static readonly DependencyProperty ValueTextProperty =
        DependencyProperty.Register(nameof(ValueText), typeof(string), typeof(LiveImagePanel),
            new PropertyMetadata(""));

    public static readonly DependencyProperty FrameRateTextProperty =
        DependencyProperty.Register(nameof(FrameRateText), typeof(string), typeof(LiveImagePanel),
            new PropertyMetadata("Frame/sec: N/A"));

    public static readonly DependencyProperty ResolutionTextProperty =
        DependencyProperty.Register(nameof(ResolutionText), typeof(string), typeof(LiveImagePanel),
            new PropertyMetadata("Resolution: --"));

    private WfPanel? _winPanel;
    private bool _dragging;
    private int _lastMouseX;
    private int _lastMouseY;
    private int _cursorViewX = -1;
    private int _cursorViewY = -1;

    // Suppress scrollbar ValueChanged when we're applying programmatic updates from ZoomController.
    private bool _suppressScrollEvents;

    // 100 ms refresh of the sub-header (pixel value sampling + FPS + position).
    private readonly DispatcherTimer _headerTimer;

    public LiveImagePanel()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => ViewerService?.NotifyHostResized();

        _headerTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _headerTimer.Tick += (_, _) => RefreshHeader();
        _headerTimer.Start();
    }

    public IViewerService? ViewerService
    {
        get => (IViewerService?)GetValue(ViewerServiceProperty);
        set => SetValue(ViewerServiceProperty, value);
    }

    public string PositionText
    {
        get => (string)GetValue(PositionTextProperty);
        set => SetValue(PositionTextProperty, value);
    }

    public string ValueText
    {
        get => (string)GetValue(ValueTextProperty);
        set => SetValue(ValueTextProperty, value);
    }

    public string FrameRateText
    {
        get => (string)GetValue(FrameRateTextProperty);
        set => SetValue(FrameRateTextProperty, value);
    }

    public string ResolutionText
    {
        get => (string)GetValue(ResolutionTextProperty);
        set => SetValue(ResolutionTextProperty, value);
    }

    private static void OnViewerServiceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctl = (LiveImagePanel)d;
        if (e.OldValue is IViewerService oldSvc)
        {
            oldSvc.Zoom.Changed -= ctl.OnZoomChanged;
            oldSvc.StateChanged -= ctl.OnViewerStateChanged;
        }
        if (e.NewValue is IViewerService newSvc)
        {
            newSvc.Zoom.Changed += ctl.OnZoomChanged;
            newSvc.StateChanged += ctl.OnViewerStateChanged;
            if (ctl._winPanel != null) newSvc.AttachHost(ctl._winPanel);
            ctl.OnZoomChanged(null, EventArgs.Empty);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_winPanel != null) return;

        _winPanel = new WfPanel
        {
            Dock = WfDock.Fill,
            // CamExpert-style light grey viewport background (Windows control colour).
            BackColor = DrawingColor.FromArgb(0xEC, 0xEC, 0xEC),
            TabStop = true
        };

        var _ = _winPanel.Handle;   // force HWND creation so SapView can attach
        Host.Child = _winPanel;

        _winPanel.MouseEnter += (_, _) => _winPanel?.Focus();
        _winPanel.MouseWheel += WinPanel_MouseWheel;
        _winPanel.MouseDown += WinPanel_MouseDown;
        _winPanel.MouseMove += WinPanel_MouseMove;
        _winPanel.MouseUp += WinPanel_MouseUp;
        _winPanel.MouseLeave += WinPanel_MouseLeave;
        _winPanel.MouseDoubleClick += WinPanel_MouseDoubleClick;
        _winPanel.Resize += WinPanel_Resize;

        if (ViewerService != null)
            ViewerService.AttachHost(_winPanel);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _headerTimer.Stop();

        if (_winPanel != null)
        {
            _winPanel.MouseWheel -= WinPanel_MouseWheel;
            _winPanel.MouseDown -= WinPanel_MouseDown;
            _winPanel.MouseMove -= WinPanel_MouseMove;
            _winPanel.MouseUp -= WinPanel_MouseUp;
            _winPanel.MouseLeave -= WinPanel_MouseLeave;
            _winPanel.MouseDoubleClick -= WinPanel_MouseDoubleClick;
            _winPanel.Resize -= WinPanel_Resize;
        }

        if (ViewerService is { } svc)
        {
            svc.Zoom.Changed -= OnZoomChanged;
            svc.StateChanged -= OnViewerStateChanged;
        }
    }

    private void WinPanel_Resize(object? sender, EventArgs e)
        => ViewerService?.NotifyHostResized();

    private void WinPanel_MouseWheel(object? sender, WfMouseEventArgs e)
    {
        bool fine = (WfControl.ModifierKeys & WfKeys.Control) == WfKeys.Control;
        ViewerService?.Zoom.HandleWheel(e.Delta, e.X, e.Y, fine);
    }

    private void WinPanel_MouseDown(object? sender, WfMouseEventArgs e)
    {
        if (e.Button != WfMouseButtons.Left && e.Button != WfMouseButtons.Middle) return;
        _dragging = true;
        _lastMouseX = e.X;
        _lastMouseY = e.Y;
        if (_winPanel != null) _winPanel.Capture = true;
    }

    private void WinPanel_MouseMove(object? sender, WfMouseEventArgs e)
    {
        _cursorViewX = e.X;
        _cursorViewY = e.Y;
        ViewerService?.SetCursor(e.X, e.Y);

        if (!_dragging) return;
        int dx = e.X - _lastMouseX;
        int dy = e.Y - _lastMouseY;
        _lastMouseX = e.X;
        _lastMouseY = e.Y;
        ViewerService?.Zoom.HandleDrag(dx, dy);
    }

    private void WinPanel_MouseUp(object? sender, WfMouseEventArgs e)
    {
        if (e.Button != WfMouseButtons.Left && e.Button != WfMouseButtons.Middle) return;
        _dragging = false;
        if (_winPanel != null) _winPanel.Capture = false;
    }

    private void WinPanel_MouseLeave(object? sender, EventArgs e)
    {
        _dragging = false;
        _cursorViewX = _cursorViewY = -1;
        ViewerService?.SetCursor(-1, -1);
    }

    private void WinPanel_MouseDoubleClick(object? sender, WfMouseEventArgs e)
    {
        if (e.Button != WfMouseButtons.Left) return;
        ViewerService?.Zoom.FitToWindow();
    }

    // ---- Scrollbars driven by ZoomController ----

    private void OnZoomChanged(object? sender, EventArgs e)
    {
        // ZoomController.Changed CAN fire from the Sapera background thread (during the
        // connection BuildViewerChain path). Touching the ViewerService DP from a non-UI
        // thread throws "The calling thread cannot access this object because a different
        // thread owns it" — so the Dispatcher check MUST come BEFORE any DP access.
        if (!Dispatcher.CheckAccess())
        {
            try { Dispatcher.BeginInvoke(new Action(() => OnZoomChanged(sender, e))); }
            catch { /* shutting down */ }
            return;
        }
        if (ViewerService == null) return;

        var zoom = ViewerService.Zoom;
        bool above = zoom.Zoom > zoom.FitZoom + 1e-6f
                     && zoom.ImageW > 0 && zoom.ImageH > 0
                     && zoom.ViewW > 0 && zoom.ViewH > 0;

        if (!above)
        {
            HScroll.Visibility = Visibility.Collapsed;
            VScroll.Visibility = Visibility.Collapsed;
            return;
        }

        // Compute scrollbar ranges in image-pixel units.
        double viewWInImage = zoom.ViewW / zoom.Zoom;
        double viewHInImage = zoom.ViewH / zoom.Zoom;
        double maxH = Math.Max(0, zoom.ImageW - viewWInImage);
        double maxV = Math.Max(0, zoom.ImageH - viewHInImage);

        _suppressScrollEvents = true;
        try
        {
            HScroll.Minimum = 0;
            HScroll.Maximum = maxH;
            HScroll.ViewportSize = viewWInImage;
            HScroll.LargeChange = viewWInImage;
            HScroll.SmallChange = Math.Max(1, viewWInImage / 10);
            HScroll.Value = Math.Clamp((double)zoom.HScroll, 0, maxH);
            HScroll.Visibility = maxH > 0 ? Visibility.Visible : Visibility.Collapsed;

            VScroll.Minimum = 0;
            VScroll.Maximum = maxV;
            VScroll.ViewportSize = viewHInImage;
            VScroll.LargeChange = viewHInImage;
            VScroll.SmallChange = Math.Max(1, viewHInImage / 10);
            VScroll.Value = Math.Clamp((double)zoom.VScroll, 0, maxV);
            VScroll.Visibility = maxV > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _suppressScrollEvents = false; }
    }

    private void HScroll_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressScrollEvents || ViewerService == null) return;
        ViewerService.Zoom.SetScroll((float)HScroll.Value, ViewerService.Zoom.VScroll);
    }

    private void VScroll_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressScrollEvents || ViewerService == null) return;
        ViewerService.Zoom.SetScroll(ViewerService.Zoom.HScroll, (float)VScroll.Value);
    }

    private void OnViewerStateChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnViewerStateChanged(sender, e)));
            return;
        }
        OnZoomChanged(null, EventArgs.Empty);
        RefreshHeader();
    }

    // ---- Sub-header text refresh (100 ms timer) ----

    private void RefreshHeader()
    {
        var svc = ViewerService;
        if (svc == null)
        {
            PositionText = "Pixel data not available";
            ValueText = "";
            FrameRateText = "Frame/sec: N/A";
            ResolutionText = "Resolution: --";
            return;
        }

        // Frame rate
        float fps = svc.CurrentFps;
        FrameRateText = (fps > 0.01f && svc.IsGrabbing)
            ? $"Frame/sec: {fps:F1}"
            : "Frame/sec: N/A";

        // Resolution
        int w = svc.BufferWidth;
        int h = svc.BufferHeight;
        int depth = svc.BufferPixelDepth;
        string fmt = svc.BufferFormat;
        ResolutionText = (w > 0 && h > 0)
            ? $"Resolution: {w} Pixels x {h} Lines  {fmt}{(depth > 0 ? $" {depth}-bit" : "")}"
            : "Resolution: --";

        // Position + Value
        int cx = _cursorViewX;
        int cy = _cursorViewY;
        if (cx < 0 || cy < 0 || w == 0 || h == 0)
        {
            PositionText = "Pixel data not available";
            ValueText = "";
            return;
        }

        var (ix, iy) = svc.Zoom.ViewToImage(cx, cy);
        // Off-image: cursor is over the viewport but past the image rect (zoom-out letterbox).
        if (ix < 0 || iy < 0 || ix >= w || iy >= h)
        {
            PositionText = "Pixel data not available";
            ValueText = "";
            return;
        }

        PositionText = $"Position x:{ix} y:{iy}";

        int? val = svc.ReadPixelValue(ix, iy);
        if (val.HasValue)
        {
            // Display in CamExpert style: an 8-bit (0..255) grayscale level.
            //   - 8-bit buffer: raw byte IS the gray level → show as-is.
            //   - 10/12/16-bit buffer: rescale the raw sample down to the 0..255 range
            //     so the user always sees the same numeric scale regardless of camera bit depth.
            //   - For deeper-than-8 buffers we also append the raw value so engineers
            //     can still see how close they are to native saturation.
            int pixDepth = svc.BufferPixelDepth > 0 ? svc.BufferPixelDepth : 8;
            int raw = val.Value;
            int gray;
            if (pixDepth <= 8)
            {
                gray = raw & 0xFF;
                ValueText = $"Value: {gray}";
            }
            else
            {
                long maxRaw = (1L << pixDepth) - 1;
                gray = (int)((long)raw * 255L / maxRaw);
                if (gray < 0) gray = 0; else if (gray > 255) gray = 255;
                ValueText = $"Value: {gray}  (raw {raw}, {pixDepth}-bit)";
            }
        }
        else
        {
            ValueText = "";
        }
    }
}
