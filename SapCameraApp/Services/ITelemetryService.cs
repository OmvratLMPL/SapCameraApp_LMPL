using System;
using SapCameraApp.Models;

namespace SapCameraApp.Services;

public interface ITelemetryService : IDisposable
{
    /// <summary>Most recent snapshot; immutable, atomically replaced each poll tick.</summary>
    TelemetrySnapshot Current { get; }

    /// <summary>Fires on the timer's thread-pool thread after each poll completes.</summary>
    event EventHandler<TelemetrySnapshot>? Updated;

    void Start();
    void Stop();
}
