namespace TagShelf.Core.Metadata;

public static class SupportedMediaFormats
{
    public static readonly HashSet<string> PhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".tiff", ".tif", ".webp", ".heic", ".heif", ".avif", ".bmp"
    };

    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".webm", ".mkv"
    };

    public static bool IsSupported(string extension) =>
        PhotoExtensions.Contains(extension) || VideoExtensions.Contains(extension);

    public static Models.MediaKind GetKind(string extension) =>
        VideoExtensions.Contains(extension) ? Models.MediaKind.Video : Models.MediaKind.Photo;
}

public static class OneDriveHelper
{
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    /// <summary>
    /// Returns true if the file is a cloud-only OneDrive Files On-Demand placeholder.
    /// Opening such files with normal file streams would trigger an automatic cloud download.
    /// </summary>
    public static bool IsCloudOnlyPlaceholder(FileAttributes attributes) =>
        (attributes & (RecallOnDataAccess | RecallOnOpen | FileAttributes.Offline)) != 0;

    public static bool IsCloudOnlyPlaceholder(string filePath)
    {
        try
        {
            var attributes = File.GetAttributes(filePath);
            return IsCloudOnlyPlaceholder(attributes);
        }
        catch
        {
            return false;
        }
    }
}
