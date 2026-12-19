namespace TagShelf.Core.Models;

public enum MediaKind
{
    Photo = 0,
    Video = 1
}

public enum MetadataWriteMode
{
    Embedded = 0,
    Sidecar = 1,
    Both = 2
}

public enum MediaFileIssue
{
    None = 0,
    FragmentedMp4 = 1,
    WrongExtension = 2,
    MalformedJpegXmp = 3
}

public readonly record struct FileIssueRecord(string FilePath, bool IsCloudOnly, MediaFileIssue Issue, string? Detail);

public sealed class MediaItem
{
    public long Id { get; set; }
    public long RootFolderId { get; set; }
    public required string FilePath { get; set; }
    public required string FileName { get; set; }
    public required string Extension { get; set; }
    public MediaKind Kind { get; set; }
    public long FileSizeBytes { get; set; }
    public DateTime CreationTimeUtc { get; set; }
    public DateTime LastWriteTimeUtc { get; set; }
    public DateTime? DateTakenUtc { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double DurationSeconds { get; set; }
    public bool IsCloudOnly { get; set; }
    public int Rating { get; set; } // 0 = Unrated, 1..5 = Stars
    public List<string> Tags { get; set; } = [];
    public MediaFileIssue FileIssue { get; set; }
    public string? FileIssueDetail { get; set; }
    public ulong FileFrn { get; set; }
    public long SidecarSizeBytes { get; set; }
    public long SidecarLastWriteTicks { get; set; }

    public string FolderPath => Path.GetDirectoryName(FilePath) ?? string.Empty;
}

public sealed record TagSummary(string Name, int FileCount);

public sealed record RatingSummary(int Rating, string Label, int FileCount);

public sealed class RootFolder
{
    public long Id { get; set; }
    public required string FolderPath { get; set; }
    public string DisplayName => Path.GetFileName(FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } name
        ? name
        : FolderPath;
    public DateTime? LastScannedUtc { get; set; }
    public int FileCount { get; set; }
}

public sealed class AppSettings
{
    public bool PreserveDateModified { get; set; } = true;
    public MetadataWriteMode MetadataWriteMode { get; set; } = MetadataWriteMode.Embedded;
    public bool WatchFoldersForChanges { get; set; } = true;
    public bool IncludeSubfoldersInFolderView { get; set; } = false;
    public bool OpenInAppViewerOnDoubleClick { get; set; } = true;
    public bool RememberLastSession { get; set; } = true;
    public int AppTheme { get; set; } = 0; // 0=System, 1=Light, 2=Dark
    public int BackdropMode { get; set; } = 0; // 0=Mica, 1=MicaAlt, 2=Acrylic
    public int LayoutStyle { get; set; } = 0; // 0=Card, 1=Tile, 2=Justified, 3=Masonry
    public int ThumbnailScaling { get; set; } = 1; // 0=Fit entire photo, 1=Crop to fill
    public int CardPrimaryLabel { get; set; } = 1; // 0=Empty, 1=Name, 2=Tags, 3=Size, 4=Dimension, 6=Folder, 7=Format, 8=Created, 9=Modified
    public int CardSecondaryLabel { get; set; } = 2; // 0=Empty, 1=Name, 2=Tags, 3=Size, 4=Dimension, 6=Folder, 7=Format, 8=Created, 9=Modified
    public int HoverLabel { get; set; } = 1; // Non-card views only; same field IDs as CardPrimaryLabel
    public bool GroupByPath { get; set; } = false;
    public int GroupByMode { get; set; } = 0; // 0=None, 1=Dimension, 2=Format, 3=Orientation, 4=Path, 5=Stars, 6=Tag
    public double ThumbnailSize { get; set; } = 172; // 112..320 px
    public int SortOrderIndex { get; set; } = 0; // 0=Name, 1=Created, 2=Modified, 3=Dimension, 4=Duration, 5=Size
    public bool SortDescending { get; set; } = false;
    public int TagSortOrderIndex { get; set; } = 0; // 0 = Count desc, 1 = Name A–Z
    public double TagsPanelHeight { get; set; } = 260;
    public bool TagsPanelAutoFit { get; set; } = true;
    public bool TagsSectionExpanded { get; set; } = true;
    public double FoldersPanelHeight { get; set; } = 220;
    public bool FoldersPanelAutoFit { get; set; } = true;
    public bool FoldersSectionExpanded { get; set; } = true;
    public bool RatingsSectionExpanded { get; set; } = true;
    public double LeftSidebarWidth { get; set; } = 270;
    public double RightInspectorWidth { get; set; } = 400;
    public int LightboxControlsPosition { get; set; } = 4; // 0=TopCenter, 1=TopRight, 2=BottomLeft, 3=BottomCenter, 4=BottomRight
    public int LightboxViewerLayout { get; set; } = 0; // 0=Compact, 1=Expanded
    public bool LightboxFitToWindow { get; set; } = true;
    public bool LightboxFitSmallImages { get; set; } = false;
    public double VideoPlaybackRate { get; set; } = 1.0;
    public int LastViewMode { get; set; } = 0; // 0=AllMedia, 1=Untagged, 2=Tags, 3=Folder, 4=Rating
    public string LastSelectedTags { get; set; } = string.Empty; // Unit-separator (\u001F) delimited
    public string LastExcludedTags { get; set; } = string.Empty; // Unit-separator (\u001F) delimited
    public string LastCollapsedGroups { get; set; } = string.Empty; // Unit-separator (\u001F) delimited
    public string LastCollapsedRootFolders { get; set; } = string.Empty; // Unit-separator (\u001F) delimited
    public string? LastSelectedFolderPath { get; set; }
    public string LastSelectedFolderPaths { get; set; } = string.Empty; // Unit-separator (\u001F) delimited
    public string LastExcludedFolderPaths { get; set; } = string.Empty; // Unit-separator (\u001F) delimited
    public int? LastSelectedRating { get; set; }
    public int KindFilterIndex { get; set; } = 0; // 0=All types, 1=Photos, 2=Videos
    public string? CustomExifToolPath { get; set; }
    public bool VerboseLogging { get; set; } = false;
    public string CompareFolderHistory { get; set; } = string.Empty;
    public bool CheckForUpdatesAutomatically { get; set; } = true;
    public string? LastUpdateCheckUtc { get; set; }
    public string? SkippedUpdateVersion { get; set; }
    public string? LastUpdateCheckETag { get; set; }
}

public sealed record CompareFolderPair(string SourceFolder, string DestinationFolder);

public readonly record struct CachedPhotoHash(
    string FilePath,
    long FileSizeBytes,
    long LastWriteTimeUtcTicks,
    int Width,
    int Height,
    ulong ImageHash);

public sealed record CachedCompareMetadata(
    string FilePath,
    long FileSizeBytes,
    long LastWriteTimeUtcTicks,
    bool IsCloudOnly,
    int Width,
    int Height,
    int Rating,
    IReadOnlyList<string> Tags);

public sealed record DiagnosticLibraryStats(
    int RootFolderCount,
    int MediaFileCount,
    int UntaggedCount,
    int TagCount,
    long DatabaseSizeBytes);

public sealed record ScanProgress(
    int FilesProcessed,
    int TotalFilesDiscovered,
    int AddedOrUpdated,
    int Removed,
    string CurrentFolder);

public sealed record FileTagSnapshot(
    string FilePath,
    IReadOnlyList<string> PreviousTags,
    IReadOnlyList<string> NewTags);

public sealed record FileRatingSnapshot(
    string FilePath,
    int PreviousRating,
    int NewRating);

public sealed record MetadataEditAction(
    string Description,
    IReadOnlyList<FileTagSnapshot>? TagChanges = null,
    IReadOnlyList<FileRatingSnapshot>? RatingChanges = null);
