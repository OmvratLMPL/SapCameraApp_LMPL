using System;
using System.Threading.Tasks;
using SapCameraApp.Models;

namespace SapCameraApp.Services;

public interface IImageSaveService : IConnectionLifecycleHook, IDisposable
{
    ImageSaveSettings Settings { get; }
    ImageSaveStats Stats { get; }
    bool IsContinuousActive { get; }

    event EventHandler? StateChanged;
    event EventHandler<ImageSaveStats>? StatsChanged;

    void UpdateSettings(ImageSaveSettings settings);

    /// <summary>Save the latest delivered frame on demand.</summary>
    Task<bool> SaveCurrentFrameAsync();

    void StartContinuous();
    void StopContinuous();
}
