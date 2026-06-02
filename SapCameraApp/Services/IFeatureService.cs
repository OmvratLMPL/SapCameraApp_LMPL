using System;
using System.Threading.Tasks;
using SapCameraApp.Models;

namespace SapCameraApp.Services;

public sealed class FeatureChangedEventArgs : EventArgs
{
    public string FeatureName { get; }
    public CameraFeatureInfo Info { get; }
    public FeatureChangedEventArgs(string name, CameraFeatureInfo info)
    {
        FeatureName = name;
        Info = info;
    }
}

/// <summary>
/// Camera GenICam feature accessor. Phase 4 covers Gain, BlackLevel, ExposureTime.
/// All Sapera calls are serialised through a SemaphoreSlim so writes and the periodic
/// 1-second re-read never overlap.
/// </summary>
public interface IFeatureService : IConnectionLifecycleHook, IDisposable
{
    bool IsLoaded { get; }

    CameraFeatureInfo Gain { get; }
    CameraFeatureInfo BlackLevel { get; }
    CameraFeatureInfo ExposureTime { get; }

    /// <summary>Raised after any feature value changes (own write or external poll).</summary>
    event EventHandler<FeatureChangedEventArgs>? FeatureChanged;

    /// <summary>Raised after LoadAsync completes (initial read on Connect).</summary>
    event EventHandler? Loaded;

    /// <summary>Read all known features + ranges from the camera. Called once on Connect.</summary>
    Task LoadAsync();

    /// <summary>Re-read all current values from the camera (e.g. after external change in CamExpert).</summary>
    Task ReloadAsync();

    /// <summary>Write the initial-captured values back to the camera.</summary>
    Task ResetToInitialAsync();

    /// <summary>Live write. Clamps to feature's Min/Max. Re-reads to confirm actual value.</summary>
    Task SetGainAsync(double value);
    Task SetBlackLevelAsync(double value);
    Task SetExposureTimeAsync(double value);

    /// <summary>Start periodic background re-read (every <paramref name="intervalMs"/>).</summary>
    void StartPeriodicReload(int intervalMs = 1000);
    void StopPeriodicReload();

    /// <summary>
    /// Suspend the periodic poll timer until the returned <see cref="IDisposable"/> is disposed.
    /// Calls stack (N suspends require N disposes to fully resume).
    ///
    /// Use this around long-running camera commands like FPN/PRNU calibration. The camera
    /// and the host share a single Camera Link serial line; if our 1-second poll cuts in
    /// while the camera is mid-averaging a calibration frame, the camera's GenCP read
    /// to the host fails ("GenCP Host E") and the calibration aborts.
    /// </summary>
    IDisposable SuspendPolling();

    /// <summary>
    /// Save all GenICam camera feature values to an XML file via SapAcqDevice.SaveFeatures.
    /// This persists Gain/BlackLevel/ExposureTime and every other camera feature.
    /// Does NOT touch the CCF (which is frame-grabber config, not camera config).
    /// </summary>
    Task SaveCameraSettingsAsync(string path);

    /// <summary>
    /// Load all GenICam camera feature values from an XML file via SapAcqDevice.LoadFeatures,
    /// then refresh our feature cache so the UI reflects the new values.
    /// </summary>
    Task LoadCameraSettingsAsync(string path);
}
