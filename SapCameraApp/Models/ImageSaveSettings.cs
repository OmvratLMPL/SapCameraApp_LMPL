namespace SapCameraApp.Models;

public sealed record ImageSaveSettings(
    string Folder,
    ImageFileFormat Format)
{
    public static ImageSaveSettings Default(string baseDirectory) =>
        // JPEG (q=95) gives ~1.5 MB per 8192×2048 frame — ~10× smaller than TIFF/LZW,
        // ~100× smaller than BMP. Slight lossy compression, but high enough quality
        // for general inspection use. User can switch to TIFF(LZW) in the dropdown for
        // archival captures.
        new(System.IO.Path.Combine(baseDirectory, "Records"), ImageFileFormat.JpegHigh);
}
