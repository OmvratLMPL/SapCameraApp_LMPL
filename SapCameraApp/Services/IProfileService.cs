using System;

namespace SapCameraApp.Services;

/// <summary>
/// Computes a column-average gray-value line profile from incoming frames and pushes
/// it to subscribers. Used by the pop-out Profile window for live calibration verification
/// (after a successful PRNU calibration the profile should be a flat line at Target).
///
/// Lifecycle:
///   - The service is always alive but does no work unless <see cref="Start"/> has been called.
///   - The Profile window calls <see cref="Start"/> on Show and <see cref="Stop"/> on Close
///     so we never burn CPU averaging 16 MB per frame while nobody is looking at the plot.
/// </summary>
public interface IProfileService : IDisposable
{
    /// <summary>True while a subscriber (the Profile window) is active.</summary>
    bool IsActive { get; }

    /// <summary>
    /// Average gray value per column, indexed 0..BufferWidth-1. Computed by averaging all
    /// rows of the most recent sampled frame. Always normalised to the buffer's value range
    /// (e.g. 0..255 for Uint8) — no rescaling.
    /// </summary>
    event EventHandler<double[]>? ProfileUpdated;

    /// <summary>Begin sampling. Idempotent.</summary>
    void Start();

    /// <summary>Stop sampling. Idempotent.</summary>
    void Stop();
}
