using System;
using System.Threading;
using System.Threading.Tasks;
using DALSA.SaperaLT.SapClassBasic;
using SapCameraApp.Models;

namespace SapCameraApp.Services;

public interface ICameraService : IDisposable
{
    CameraConnectionState State { get; }
    CameraSnapshot? LastSnapshot { get; }

    /// <summary>Live SapAcquisition (frame grabber). Null when disconnected.</summary>
    SapAcquisition? Acquisition { get; }

    /// <summary>Live SapAcqDevice (camera, GenICam features). Null if camera doesn't expose AcqDevice.</summary>
    SapAcqDevice? AcqDevice { get; }

    /// <summary>Frame-grabber location (Xtium2 server). Used by SapBuffer / SapAcqToBuf.</summary>
    SapLocation? Location { get; }

    /// <summary>Camera-side location (CameraLink_N server). Used by SapFeature for GenICam access.</summary>
    SapLocation? CameraLocation { get; }

    event EventHandler<CameraConnectionState>? StateChanged;

    Task<CameraSnapshot> ConnectAsync(string ccfPath, CancellationToken ct = default);
    Task DisconnectAsync();

    /// <summary>
    /// Register a hook to be torn down before SapAcquisition / SapAcqDevice are destroyed.
    /// Hooks fire in registration order during DisconnectAsync.
    /// </summary>
    void RegisterLifecycleHook(IConnectionLifecycleHook hook);
}
