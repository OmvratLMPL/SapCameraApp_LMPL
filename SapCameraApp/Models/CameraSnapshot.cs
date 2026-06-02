using System.Collections.Generic;

namespace SapCameraApp.Models;

/// <summary>
/// Immutable snapshot of the camera/grabber discovery + connection result.
/// Populated by CameraService.Connect, consumed by ViewModels for display.
///
/// For Camera Link with GenICam-aware cameras (Xtium2 + GenCP), the grabber and the
/// camera are exposed as TWO separate Sapera servers — hence the split fields.
/// </summary>
public sealed record CameraSnapshot(
    string GrabberServerName,
    int GrabberResourceIndex,
    string ConfigFilePath,
    bool AcquisitionOpened,
    string AcquisitionLabel,
    bool FlatFieldAvailable,
    bool BayerAvailable,
    int NumLuts,

    string CameraServerName,
    int CameraResourceIndex,
    bool AcqDeviceOpened,

    int FeatureCount,
    int EventCount,
    int FileCount,
    string DeviceModelName,
    string DeviceSerialNumber,
    string DeviceUserId,
    IReadOnlyList<string> SampleFeatureNames);
