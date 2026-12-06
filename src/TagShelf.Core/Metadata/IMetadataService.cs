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
    string? Comments = null);

public interface IMetadataService
{
    MediaMetadata ReadMetadata(string filePath, bool isCloudOnly);
    void WriteTags(string filePath, IReadOnlyList<string> tags, bool preserveDateModified);
    void WriteRating(string filePath, int rating, bool preserveDateModified);
}
