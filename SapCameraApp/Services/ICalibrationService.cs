using System;
using System.Threading.Tasks;
using SapCameraApp.Models;

namespace SapCameraApp.Services;

/// <summary>
/// Camera-side (on-board) Flat Field Correction control surface.
///
/// Talks to the LA-CM-08K08A's GenICam features on <see cref="DALSA.SaperaLT.SapClassBasic.SapAcqDevice"/>:
///   • <c>flatfieldCorrectionMode</c>    — Mode = Off / Active
///   • <c>flatfieldCalibrationTarget</c> — target gray value (0..255 for 8-bit)
///   • <c>flatfieldCalibrationFPN</c>    — command: capture dark reference
///   • <c>flatfieldCalibrationPRNU</c>   — command: capture bright reference
///   • <c>flatfieldCalibrationPRNUStatus</c> — enum: "Good" / "BadInput" / etc. (read-only)
///
/// The actual correction tables live inside the camera firmware; we just toggle Mode
/// and issue the two Calibrate commands. This matches the workflow Teledyne CamExpert uses.
/// </summary>
public interface ICalibrationService : IConnectionLifecycleHook, IDisposable
{
    /// <summary>True once all the required GenICam features were detected on the camera.</summary>
    bool IsAvailable { get; }

    /// <summary>Current Mode reading from the camera. True = correction Active.</summary>
    bool IsModeOn { get; }

    /// <summary>Current target value reading from the camera.</summary>
    int CalibrationTarget { get; }

    /// <summary>Min/Max read from the GenICam feature info at connect time.</summary>
    int CalibrationTargetMin { get; }
    int CalibrationTargetMax { get; }

    /// <summary>True between issuing a Calibrate command and seeing it complete.</summary>
    bool IsBusy { get; }

    /// <summary>Coarse state machine used to drive UI affordances.</summary>
    CalibrationPhase Phase { get; }

    /// <summary>One-line user-facing status, e.g. "PRNU captured — status: Good".</summary>
    string LastStatusMessage { get; }

    /// <summary>Result of the most recent PRNU capture: "Good", "BadInput", etc. — empty if unknown.</summary>
    string LastPrnuStatus { get; }

    /// <summary>Cached UI inputs. Authoritative values are re-read from the camera after every write.</summary>
    CalibrationSettings Settings { get; }

    event EventHandler? StateChanged;

    /// <summary>Turn the camera's correction Mode on or off. Live stream reflects the change immediately.</summary>
    Task SetModeAsync(bool on);

    /// <summary>
    /// Write a new target gray value (clamped to feature range). Does NOT itself re-run PRNU —
    /// the user has to press CalibratePrnu again for the new target to take effect.
    /// </summary>
    Task SetCalibrationTargetAsync(int target);

    /// <summary>Trigger an FPN capture (lens must be covered). Requires Mode = On.</summary>
    Task CalibrateFpnAsync();

    /// <summary>Trigger a PRNU capture (uniform white reference). Requires Mode = On.</summary>
    Task CalibratePrnuAsync();

    /// <summary>
    /// Read the camera's current <c>flatfieldCalibrationPRNUStatus</c> WITHOUT triggering any
    /// calibration. Returns the camera's enum string ("Good" / "BadInput" / "Uninitialized"
    /// / etc.), or empty if the feature is unavailable / read fails. Used by ResolutionViewModel
    /// to snapshot-and-verify around buffer-rebuild operations so a width change that
    /// invalidates the on-camera table can be rolled back automatically.
    /// </summary>
    Task<string> ReadCurrentPrnuStatusAsync();
}
