using System;
using DrawingRect = System.Drawing.Rectangle;

namespace SapCameraApp.Helpers;

/// <summary>
/// Pure-logic zoom + pan controller for the live image. No Sapera or WinForms dependency —
/// emits an explicit (source-image-rect, destination-viewer-rect) mapping that ViewerService
/// feeds to <c>SapView.SetScalingMode(Rectangle, Rectangle)</c>.
///
/// CamExpert-style behavior contract:
///   - INITIAL view on first frame: image is fit-to-window then scaled to <see cref="InitialFitFraction"/>
///     (45%) of that — so the image uses ~45% of the viewer dimensions, centered, with margin all around.
///   - MIN zoom = 5% (you can zoom out further, image stays centered with black margin).
///   - MAX zoom = 20× (per spec).
///   - WHEEL UP zooms in around the cursor; the image pixel under the cursor stays under the cursor.
///   - WHEEL DOWN zooms out the same way.
///   - CTRL + WHEEL uses a finer step (1.05× vs 1.25×) for precision adjustment.
///   - LEFT-DRAG and MIDDLE-DRAG pan, but only above fit-zoom (image larger than viewer);
///     at or below fit, drag is a no-op and scrolls are pinned to (0,0).
///   - DOUBLE-CLICK / Fit button restores the initial 45% fit.
///
/// The (src, dest) Rectangle pair sent to SapView lets Sapera's FPGA-accelerated display
/// engine do all the rendering — zero copy, no per-frame WriteableBitmap creation, no
/// managed-side pixel work. Sapera's scaling quality is controlled by
/// SapView.Prm.ZOOM_HORZ_METHOD / VERT_METHOD (set to INTERPOLATION in ViewerService).
/// </summary>
public sealed class ZoomController
{
    /// <summary>Lower zoom limit. CamExpert allows ~5%.</summary>
    public const float HardMinZoom = 0.05f;

    /// <summary>Upper zoom limit per spec. 20× = 2000%.</summary>
    public const float HardMaxZoom = 20.0f;

    /// <summary>
    /// Multiplier applied to the natural fit-to-window zoom for the INITIAL view.
    /// 0.90 = the image uses 90% of the viewport in its limiting axis, leaving a small
    /// margin all around so the user can see where the image actually starts and ends.
    /// MinZoom moves with this constant, so wheel-down stops at this same level.
    /// </summary>
    public const float InitialFitFraction = 0.90f;

    /// <summary>Normal wheel step. 1.25× per click is the same ratio CamExpert uses.</summary>
    private const float WheelZoomStep = 1.25f;

    /// <summary>Fine wheel step when Ctrl is held — for precise adjustment.</summary>
    private const float FineWheelZoomStep = 1.05f;

    private const float Eps = 1e-6f;

    private int _imageW;
    private int _imageH;
    private int _viewW;
    private int _viewH;
    private float _zoom = 1.0f;
    private float _hScroll;
    private float _vScroll;
    private bool _fitMode = true;

    public event EventHandler? Changed;

    public float Zoom => _zoom;
    public int HScroll => Math.Max(0, (int)Math.Round(_hScroll));
    public int VScroll => Math.Max(0, (int)Math.Round(_vScroll));
    public bool FitMode => _fitMode;
    public int ImageW => _imageW;
    public int ImageH => _imageH;
    public int ViewW => _viewW;
    public int ViewH => _viewH;

    /// <summary>
    /// Effective lower zoom bound: the initial 45%-of-fit "Normal" view.
    /// Below this, an 8192-pixel-wide line-scan image downsamples so aggressively that
    /// neighbouring source columns alias together into visible moiré/overlap bands.
    /// User feedback (and CamExpert behavior): don't allow it. Wheel-down stops at Normal.
    /// </summary>
    public float MinZoom => Math.Max(HardMinZoom, InitialFitZoom);

    public float MaxZoom => HardMaxZoom;

    /// <summary>Natural fit-to-window zoom — image fills the limiting axis exactly.</summary>
    public float FitZoom
    {
        get
        {
            if (_imageW <= 0 || _imageH <= 0 || _viewW <= 0 || _viewH <= 0) return 1.0f;
            float zx = (float)_viewW / _imageW;
            float zy = (float)_viewH / _imageH;
            return Math.Min(zx, zy);
        }
    }

    /// <summary>The actual "initial view" zoom: <see cref="FitZoom"/> × <see cref="InitialFitFraction"/>.</summary>
    public float InitialFitZoom =>
        Math.Clamp(FitZoom * InitialFitFraction, HardMinZoom, HardMaxZoom);

    // ---------- size updates ----------

    public void SetImageSize(int w, int h)
    {
        w = Math.Max(1, w);
        h = Math.Max(1, h);
        if (w == _imageW && h == _imageH) return;
        _imageW = w;
        _imageH = h;
        EnforceZoomBounds();
        OnChanged();
    }

    public void SetViewSize(int w, int h)
    {
        w = Math.Max(1, w);
        h = Math.Max(1, h);
        if (w == _viewW && h == _viewH) return;
        _viewW = w;
        _viewH = h;
        EnforceZoomBounds();
        OnChanged();
    }

    // ---------- input handlers ----------

    /// <summary>
    /// Mouse-wheel zoom. <paramref name="delta"/> is WinForms <c>MouseEventArgs.Delta</c>
    /// (positive = zoom in). <paramref name="fineMode"/> = true when Ctrl is held.
    /// The image pixel under the cursor stays anchored across the zoom change — including
    /// across the fit-zoom boundary (zoom-out-letterbox ↔ zoom-in-full).
    /// </summary>
    public void HandleWheel(int delta, int cursorX, int cursorY, bool fineMode = false)
    {
        if (delta == 0) return;
        float step = fineMode ? FineWheelZoomStep : WheelZoomStep;
        float factor = delta > 0 ? step : (1.0f / step);
        ZoomAt(_zoom * factor, cursorX, cursorY);
    }

    /// <summary>Zoom to an explicit factor centered on a view-space pixel.</summary>
    public void ZoomAt(float newZoom, int cursorX, int cursorY)
    {
        // Clamp to the EFFECTIVE bounds (MinZoom = InitialFitZoom, not HardMinZoom)
        // so wheel-down stops cleanly at the "Normal" view.
        newZoom = Math.Clamp(newZoom, MinZoom, MaxZoom);
        if (Math.Abs(newZoom - _zoom) < Eps) return;

        // Image-space point currently under the cursor — derived from the actual mapping
        // (handles both letterboxed-out and full-viewer-in modes correctly).
        var (ix, iy) = ImagePointUnderCursor(cursorX, cursorY);

        _zoom = newZoom;
        _fitMode = false;

        if (_zoom <= FitZoom + Eps)
        {
            // At or below fit-zoom the image fits inside the viewer in at least one axis;
            // panning has no meaning so we re-center.
            _hScroll = 0;
            _vScroll = 0;
        }
        else
        {
            // Zoom-in mode: src ROI starts at (hScroll, vScroll); dest = full viewer.
            // To keep image point (ix, iy) at viewer (cursorX, cursorY) we want:
            //   ix = hScroll + cursorX / zoom   ⇒   hScroll = ix - cursorX / zoom
            _hScroll = ix - cursorX / _zoom;
            _vScroll = iy - cursorY / _zoom;
            ClampScroll();
        }
        OnChanged();
    }

    /// <summary>
    /// Click-drag pan. (<paramref name="dx"/>, <paramref name="dy"/>) is the cursor delta
    /// in view pixels since the previous call. Only active when zoomed above fit; otherwise
    /// the image already fits and pan is meaningless.
    /// </summary>
    public void HandleDrag(int dx, int dy)
    {
        if (_zoom <= FitZoom + Eps) return;     // pan disabled at/below fit
        if (dx == 0 && dy == 0) return;
        _hScroll -= dx / _zoom;
        _vScroll -= dy / _zoom;
        ClampScroll();
        OnChanged();
    }

    /// <summary>
    /// Externally set the scroll position (used by the WPF ScrollBars next to the viewport).
    /// Values are in image-pixel coordinates. No-op at or below fit-zoom.
    /// </summary>
    public void SetScroll(float h, float v)
    {
        if (_zoom <= FitZoom + Eps) return;
        _hScroll = h;
        _vScroll = v;
        ClampScroll();
        OnChanged();
    }

    /// <summary>Restore the initial 45% fit view (double-click or Fit button).</summary>
    public void FitToWindow()
    {
        _fitMode = true;
        RecomputeInitialFit();
        OnChanged();
    }

    public void SetZoomPercent(float pct)
    {
        ZoomAt(pct / 100f, _viewW / 2, _viewH / 2);
    }

    // ---------- mapping ----------

    /// <summary>
    /// Compute the (source-image-rect, destination-viewer-rect) mapping for
    /// <c>SapView.SetScalingMode(Rectangle, Rectangle)</c>. Two branches:
    /// <list type="bullet">
    /// <item>At-or-below fit-zoom → src = full image, dest = centered scaled rect inside viewer
    ///       (image visibly shrinks with black margin around it).</item>
    /// <item>Above fit-zoom → src = ROI of image (size = viewer/zoom), dest = full viewer
    ///       (image fills viewer; pan moves the ROI).</item>
    /// </list>
    /// </summary>
    public (DrawingRect src, DrawingRect dest) ComputeMapping()
    {
        if (_imageW <= 0 || _imageH <= 0 || _viewW <= 0 || _viewH <= 0)
            return (DrawingRect.Empty, DrawingRect.Empty);

        if (_zoom <= FitZoom + Eps)
        {
            int destW = Math.Max(1, (int)Math.Round(_imageW * _zoom));
            int destH = Math.Max(1, (int)Math.Round(_imageH * _zoom));
            // Center the image inside the viewport so there's visible margin on every
            // side — user can see where the image's left/right/top/bottom edges actually
            // are instead of them merging into the viewport border.
            int destX = Math.Max(0, (_viewW - destW) / 2);
            int destY = Math.Max(0, (_viewH - destH) / 2);
            return (new DrawingRect(0, 0, _imageW, _imageH),
                    new DrawingRect(destX, destY, destW, destH));
        }
        else
        {
            int srcW = Math.Max(1, (int)Math.Round(_viewW / _zoom));
            int srcH = Math.Max(1, (int)Math.Round(_viewH / _zoom));
            srcW = Math.Min(srcW, _imageW);
            srcH = Math.Min(srcH, _imageH);

            int srcX = (int)Math.Round(_hScroll);
            int srcY = (int)Math.Round(_vScroll);
            srcX = Math.Max(0, Math.Min(_imageW - srcW, srcX));
            srcY = Math.Max(0, Math.Min(_imageH - srcH, srcY));

            return (new DrawingRect(srcX, srcY, srcW, srcH),
                    new DrawingRect(0, 0, _viewW, _viewH));
        }
    }

    /// <summary>Convert a view-space pixel to its image-space pixel (for cursor telemetry).</summary>
    public (int x, int y) ViewToImage(int cursorX, int cursorY)
    {
        var (fx, fy) = ImagePointUnderCursor(cursorX, cursorY);
        if (_imageW <= 0 || _imageH <= 0) return (0, 0);
        return (Math.Clamp((int)fx, 0, _imageW - 1),
                Math.Clamp((int)fy, 0, _imageH - 1));
    }

    // ---------- internals ----------

    /// <summary>
    /// Re-clamp on image/view size change. Keeps user's intent where possible:
    ///   - If in fit mode, snap to the (new) initial fit.
    ///   - If below the NEW effective MinZoom (e.g. viewer grew, fit grew), clamp up to fit.
    ///   - If above MaxZoom, clamp down.
    ///   - Otherwise re-clamp scrolls only.
    /// </summary>
    private void EnforceZoomBounds()
    {
        if (_fitMode)
        {
            RecomputeInitialFit();
            return;
        }
        float min = MinZoom;
        if (_zoom < min) { _zoom = min; _hScroll = 0; _vScroll = 0; }
        else if (_zoom > HardMaxZoom) { _zoom = HardMaxZoom; ClampScroll(); }
        else ClampScroll();
    }

    private void RecomputeInitialFit()
    {
        if (_imageW <= 0 || _imageH <= 0 || _viewW <= 0 || _viewH <= 0) return;
        _zoom = InitialFitZoom;
        _hScroll = 0;
        _vScroll = 0;
    }

    private void ClampScroll()
    {
        if (_imageW <= 0 || _imageH <= 0 || _viewW <= 0 || _viewH <= 0) return;
        if (_zoom <= 0) return;
        float maxH = Math.Max(0, _imageW - _viewW / _zoom);
        float maxV = Math.Max(0, _imageH - _viewH / _zoom);
        _hScroll = Math.Clamp(_hScroll, 0, maxH);
        _vScroll = Math.Clamp(_vScroll, 0, maxV);
    }

    /// <summary>
    /// Image-space point under a view-space cursor, computed from the current mapping.
    /// Correct in BOTH zoom-out-letterbox mode (cursor inside or outside the image rect)
    /// and zoom-in-full mode. Used as the anchor for cursor-centered zoom.
    /// </summary>
    private (float ix, float iy) ImagePointUnderCursor(int cursorX, int cursorY)
    {
        var (src, dest) = ComputeMapping();
        if (dest.Width <= 0 || dest.Height <= 0) return (0, 0);
        float fx = (cursorX - dest.X) / (float)dest.Width;
        float fy = (cursorY - dest.Y) / (float)dest.Height;
        fx = Math.Clamp(fx, 0f, 1f);
        fy = Math.Clamp(fy, 0f, 1f);
        return (src.X + fx * src.Width, src.Y + fy * src.Height);
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
