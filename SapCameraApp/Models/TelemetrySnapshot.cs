namespace SapCameraApp.Models;

/// <summary>
/// Bottom-status-bar telemetry. Published by <see cref="Services.ITelemetryService"/> on a
/// 500 ms thread-pool timer so the UI thread is never blocked on Sapera driver calls.
/// All members are read-only — this is an immutable per-tick snapshot.
/// </summary>
public sealed record TelemetrySnapshot(
    // Acquisition state
    bool IsGrabbing,

    // Frame-rate counters
    float Fps,                  // live frame rate (Xfer.FrameRateStatistics.LiveFrameRate)
    float HostFrameRate,        // host-side buffer arrival rate (BufferFrameRate)
    long FrameCount,
    long TrashCount,

    // Viewer state
    int ZoomPercent,
    int CursorX,                // image-pixel coord under the cursor; -1 when off-image
    int CursorY,

    // Buffer info
    string FrameFormat,
    int BufferWidth,
    int BufferHeight,
    int PixelDepth,

    // Phase 3 additions
    long EncoderCount,          // SapAcquisition.Prm.SHAFT_ENCODER_COUNT; 0 when not available
    bool EncoderAvailable,      // true if the grabber exposes the encoder param
    string SignalStatus,        // compact list of active signal-lock flags ("Pix HLock VLock"); "(no lock)" if none
    bool SignalGood             // all critical locks present (line lock + frame lock + pixel clk)
)
{
    public static TelemetrySnapshot Empty { get; } = new(
        IsGrabbing: false,
        Fps: 0f,
        HostFrameRate: 0f,
        FrameCount: 0,
        TrashCount: 0,
        ZoomPercent: 100,
        CursorX: -1,
        CursorY: -1,
        FrameFormat: "",
        BufferWidth: 0,
        BufferHeight: 0,
        PixelDepth: 0,
        EncoderCount: 0,
        EncoderAvailable: false,
        SignalStatus: "(no signal)",
        SignalGood: false);
}
