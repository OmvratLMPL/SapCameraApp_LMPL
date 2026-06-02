using System;
using System.Threading.Tasks;
using System.Windows.Forms;
using DALSA.SaperaLT.SapClassBasic;
using SapCameraApp.Helpers;

namespace SapCameraApp.Services;

public sealed class FrameReadyEventArgs : EventArgs
{
    public SapBuffer Buffer { get; }
    public int BufferIndex { get; }
    public long FrameNumber { get; }

    public FrameReadyEventArgs(SapBuffer buffer, int bufferIndex, long frameNumber)
    {
        Buffer = buffer;
        BufferIndex = bufferIndex;
        FrameNumber = frameNumber;
    }
}

public interface IViewerService : IConnectionLifecycleHook, IDisposable
{
    bool IsGrabbing { get; }
    bool IsAttached { get; }
    bool IsReady { get; }   // host + acquisition both present and viewer chain built

    long FrameCount { get; }
    long TrashCount { get; }
    float CurrentFps { get; }      // SapXferFrameRateInfo.LiveFrameRate
    float HostFrameRate { get; }   // SapXferFrameRateInfo.BufferFrameRate

    int BufferWidth { get; }
    int BufferHeight { get; }
    int BufferPixelDepth { get; }
    string BufferFormat { get; }

    ZoomController Zoom { get; }

    /// <summary>The live SapBuffer (or null if not connected/grabbing).</summary>
    SapBuffer? LiveBuffer { get; }

    /// <summary>Index of the most recently filled buffer slot.</summary>
    int LiveBufferIndex { get; }

    event EventHandler? StateChanged;

    /// <summary>
    /// Fires on the Sapera DMA thread after every successful frame transfer.
    /// Subscribers MUST be non-blocking — push to a queue, return immediately.
    /// </summary>
    event EventHandler<FrameReadyEventArgs>? FrameReady;

    /// <summary>Attach the WinForms Panel that hosts SapView. Called once when the panel HWND is real.</summary>
    void AttachHost(Panel hostPanel);

    /// <summary>Called by the host when the panel resizes so the viewer can update scaling.</summary>
    void NotifyHostResized();

    Task GrabAsync();
    Task FreezeAsync();
    Task SnapAsync();

    /// <summary>
    /// Buffer width / height / left-offset that the CCF originally produced
    /// (captured at first Connect). Used by the Resolution UI's "Reset to CCF default" button.
    /// Zero if no connection has happened yet.
    /// </summary>
    int InitialBufferWidth { get; }
    int InitialBufferHeight { get; }
    int InitialBufferOffsetX { get; }

    /// <summary>
    /// Current grabber <c>CROP_LEFT</c> value (image left offset). Updated whenever
    /// <see cref="RebuildBuffersAsync"/> applies a new value. Zero at the CCF default.
    /// </summary>
    int BufferOffsetX { get; }

    /// <summary>
    /// Tear down View → Xfer → Buffer and rebuild with new width, height AND left-offset,
    /// keeping format / pixel depth from the existing chain. Auto-pauses acquisition
    /// if it was grabbing and resumes it afterwards.
    ///
    /// Internally sets <c>SapAcquisition.Prm.CROP_LEFT</c>, <c>CROP_WIDTH</c>, and
    /// <c>CROP_HEIGHT</c> on the grabber (left-offset first so width/height ranges
    /// are computed against the new offset), then rebuilds the SapBufferWithTrash chain
    /// which reads the new dimensions automatically.
    ///
    /// Ranges:
    ///   64 ≤ newWidth   ≤ 8192
    ///   64 ≤ newHeight  ≤ 8192
    ///    0 ≤ newOffsetX ≤ 8168
    /// Also requires <c>newOffsetX + newWidth ≤ 8192</c> — the grabber will reject and the
    /// chain will be auto-rolled back via the existing CCF-default recovery path.
    /// Throws if no acquisition is active or any individual value is out of range.
    /// </summary>
    Task RebuildBuffersAsync(int newWidth, int newHeight, int newOffsetX);

    /// <summary>Update the cursor location for telemetry (in panel pixel coords). Pass (-1,-1) when off.</summary>
    void SetCursor(int x, int y);

    /// <summary>
    /// Read a single pixel value from the live buffer at the given image-space coordinate.
    /// Returns null if not connected, coords out of range, or read failed. Used by the
    /// CamExpert-style sub-header to show "Value 0xNN" under the cursor.
    /// </summary>
    int? ReadPixelValue(int imageX, int imageY);
}
