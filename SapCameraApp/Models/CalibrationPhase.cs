namespace SapCameraApp.Models;

/// <summary>
/// Lifecycle state of the calibration pipeline. Drives UI affordances
/// (buttons disabled / status text / progress indicator).
/// </summary>
public enum CalibrationPhase
{
    Uninitialized,
    Idle,
    CapturingFpn,
    CapturingPrnu,
    Saving,
    Loading,
    Resetting,
    Error
}
