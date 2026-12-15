namespace TagShelf.Core.Services;

public enum AppDistributionVariant
{
    Unknown = 0,
    Msix = 1,
    Setup = 2,
    Portable = 3,
    Lite = 4
}

public enum UpdateCheckStatus
{
    UpToDate = 0,
    UpdateAvailable = 1,
    NoMatchingAsset = 2,
    Error = 3
}

public sealed record UpdateReleaseInfo(
    Version Version,
    string VersionText,
    string TagName,
    string ReleaseNotes,
    string HtmlUrl,
    string? AssetName,
    string? AssetDownloadUrl,
    long AssetSizeBytes,
    string? AssetSha256);

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    UpdateReleaseInfo? Release = null,
    string? ETag = null,
    bool NotModified = false,
    string? ErrorMessage = null);

public readonly record struct UpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes)
{
    public double? Fraction => TotalBytes is > 0
        ? Math.Clamp((double)BytesReceived / TotalBytes.Value, 0.0, 1.0)
        : null;
}
