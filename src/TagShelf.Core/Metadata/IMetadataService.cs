namespace TagShelf.Core.Metadata;

public sealed record MediaMetadata(
    IReadOnlyList<string> Tags,
    DateTime? DateTakenUtc,
    int Width,
    int Height,
    double DurationSeconds,
    int Rating = 0,
    string? Title = null,
    string? Subject = null,
    string? Comments = null)
{
    public bool IsReadable { get; init; } = true;
}

/// <summary>
/// The file can't be read right now because another process has it open (a sync client, antivirus, an export that is
/// still writing). Callers should leave the file out of the index for now and look at it again later, rather than
/// recording it as a file without tags or dimensions.
/// </summary>
public sealed class FileInUseException : IOException
{
    public FileInUseException(string filePath, int hresult)
        : base($"'{Path.GetFileName(filePath)}' is in use by another process.", hresult)
    {
    }
}

public interface IMetadataService
{
    MediaMetadata ReadMetadata(string filePath, bool isCloudOnly);
    void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified);
    void WriteRating(string filePath, int rating, bool preserveDateModified);
}
