using DALSA.SaperaLT.SapClassBasic;

namespace SapCameraApp.Models;

public sealed record SaperaServerInfo(
    int ServerIndex,
    string Name,
    SapManager.Server ServerType,
    int AcqCount,
    int AcqDeviceCount);
