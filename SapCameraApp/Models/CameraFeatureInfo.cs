using DALSA.SaperaLT.SapClassBasic;

namespace SapCameraApp.Models;

/// <summary>
/// Immutable per-feature snapshot. Populated by <see cref="Services.IFeatureService"/>
/// from a GenICam <see cref="SapFeature"/> + a current <c>GetFeatureValue</c> read.
///
/// Phase 4 uses this for Gain / BlackLevel / ExposureTime. The shape generalises so we
/// can add more features in Phase 7's Feature Browser without changing the record.
/// </summary>
public sealed record CameraFeatureInfo(
    string Name,
    bool IsAvailable,
    SapFeature.AccessMode AccessMode,
    SapFeature.Type DataType,
    double Min,
    double Max,
    double Current,
    double Increment,
    string Unit,
    string Description)
{
    public bool IsWritable =>
        IsAvailable &&
        (AccessMode == SapFeature.AccessMode.RW || AccessMode == SapFeature.AccessMode.WO);

    public bool IsReadable =>
        IsAvailable &&
        (AccessMode == SapFeature.AccessMode.RW || AccessMode == SapFeature.AccessMode.RO);

    public bool IsInteger =>
        DataType == SapFeature.Type.Int32 || DataType == SapFeature.Type.Int64;

    public static CameraFeatureInfo NotAvailable(string name) =>
        new(name, false, SapFeature.AccessMode.NP, SapFeature.Type.Undefined, 0, 0, 0, 0, "", "");
}
