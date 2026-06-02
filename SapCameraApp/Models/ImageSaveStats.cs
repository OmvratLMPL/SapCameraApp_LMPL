namespace SapCameraApp.Models;

public sealed record ImageSaveStats(
    long SavedCount,
    long FailedCount,
    long DroppedCount,
    int QueueDepth,
    string LastFile,
    string LastError)
{
    public static ImageSaveStats Empty { get; } = new(0, 0, 0, 0, "", "");
}
