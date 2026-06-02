namespace SapCameraApp.Models;

/// <summary>
/// Image file formats supported by <see cref="DALSA.SaperaLT.SapClassBasic.SapBuffer.Save(string, string)"/>.
/// Each value maps to a single Sapera options string and a file extension.
///
/// Selection rationale for the LA-CM-08K08A (8-bit mono, 8192×2048):
///   - <see cref="Bmp"/>      — universal, lossless, ~16 MB per frame.
///   - <see cref="TiffLzw"/>  — DEFAULT. Lossless + ~7 MB. Industrial archive standard.
///   - <see cref="JpegHigh"/> — Lossy q=95, ~1.5 MB. Quick review / sharing.
///
/// Formats we deliberately do NOT expose:
///   - PNG / JPEG 2000 → codec not installed on this Sapera build (returned false in tests).
///   - CRC             → DALSA-proprietary, only useful with CamExpert round-trip.
///   - AVI             → video sequence, needs separate continuous-buffer pipeline.
///   - STL / PLY / PCD → 3D point cloud, not applicable to a line-scan mono camera.
/// </summary>
public enum ImageFileFormat
{
    Bmp,
    TiffLzw,
    JpegHigh
}

public static class ImageFileFormatExtensions
{
    /// <summary>Lowercase file extension WITHOUT the leading dot.</summary>
    public static string ToExtension(this ImageFileFormat f) => f switch
    {
        ImageFileFormat.Bmp      => "bmp",
        ImageFileFormat.TiffLzw  => "tif",
        ImageFileFormat.JpegHigh => "jpg",
        _ => "bmp"
    };

    /// <summary>
    /// Options string passed to <see cref="DALSA.SaperaLT.SapClassBasic.SapBuffer.Save(string, string)"/>.
    /// Format token + any format-specific switches (compression, quality).
    /// </summary>
    public static string ToSaperaOptions(this ImageFileFormat f) => f switch
    {
        ImageFileFormat.Bmp      => "-format bmp",
        ImageFileFormat.TiffLzw  => "-format tiff -compression lzw",
        ImageFileFormat.JpegHigh => "-format jpeg -quality 95",
        _ => ""
    };

    /// <summary>Human-readable label for the dropdown. Pairs with the enum via FormatChoice.</summary>
    public static string ToDisplayName(this ImageFileFormat f) => f switch
    {
        ImageFileFormat.Bmp      => "BMP",
        ImageFileFormat.TiffLzw  => "TIFF (LZW)",
        ImageFileFormat.JpegHigh => "JPEG (high, q=95)",
        _ => f.ToString()
    };
}

/// <summary>
/// Pair of (enum value, display label) for ComboBox binding.
/// Used with <c>DisplayMemberPath="Display" SelectedValuePath="Format"</c>.
/// </summary>
public sealed record FormatChoice(ImageFileFormat Format, string Display);
