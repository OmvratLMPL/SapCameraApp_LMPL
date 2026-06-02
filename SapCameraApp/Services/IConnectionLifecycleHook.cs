using System.Threading.Tasks;

namespace SapCameraApp.Services;

/// <summary>
/// Implemented by services that own Sapera objects DEPENDENT on SapAcquisition / SapAcqDevice.
/// CameraService calls TearDownBeforeDisconnectAsync on every registered hook in registration
/// order before destroying its own objects, so dependent objects (Xfer, Buffers, View, FlatField)
/// are gone before the resource they reference is.
/// </summary>
public interface IConnectionLifecycleHook
{
    Task TearDownBeforeDisconnectAsync();
}
