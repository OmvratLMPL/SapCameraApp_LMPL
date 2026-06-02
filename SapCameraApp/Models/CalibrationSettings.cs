namespace SapCameraApp.Models;

/// <summary>
/// UI state for the calibration card. The real calibration TABLES live inside the
/// LA-CM-08K08A camera's firmware (onboard FFC) — this record only holds the values
/// the user has typed/selected in the UI.
///
/// Authoritative values come from the camera via GenICam features on SapAcqDevice:
///   <c>flatfieldCorrectionMode</c>    → <see cref="ModeOn"/>
///   <c>flatfieldCalibrationTarget</c> → <see cref="CalibrationTarget"/>
///
/// We re-read both on every Connect and after every write, so this record is just a
/// cache for binding — never a source of truth.
/// </summary>
public sealed record CalibrationSettings(
    /// <summary>True = correction Mode = "Active" (camera applies FFC to the live stream).</summary>
    bool ModeOn = false,

    /// <summary>Target gray value the camera normalises the PRNU to. 8-bit camera → 0..255.
    /// CamExpert default is 150. Higher target = brighter corrected output; expect saturation
    /// if target × column-gain exceeds 255.</summary>
    int CalibrationTarget = 150)
{
    public static CalibrationSettings Default => new();
}
