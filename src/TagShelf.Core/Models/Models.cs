namespace TagShelf.Core.Models;

public enum MediaKind
{
    Photo = 0,
    Video = 1
}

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
    public bool WatchFoldersForChanges { get; set; } = true;
    public bool IncludeSubfoldersInFolderView { get; set; } = false;
    public bool OpenInAppViewerOnDoubleClick { get; set; } = true;
    public bool GroupByPath { get; set; } = false;
    public int GroupByMode { get; set; } = 0; // 0=None, 1=Path, 2=Orientation, 3=Dimension
    public double ThumbnailSize { get; set; } = 172; // 112..320 px
    public int SortOrderIndex { get; set; } = 0; // 0=Name, 1=DateTaken, 2=Created, 3=Modified, 4=Size, 5=Dimension, 6=Duration
    public bool SortDescending { get; set; } = false;
    public int TagSortOrderIndex { get; set; } = 0; // 0 = Count desc, 1 = Name A–Z
    public double TagsPanelHeight { get; set; } = 260;
    public bool TagsPanelAutoFit { get; set; } = false;
    public double FoldersPanelHeight { get; set; } = 220;
    public bool FoldersPanelAutoFit { get; set; } = false;
    public double LeftSidebarWidth { get; set; } = 270;
    public double RightInspectorWidth { get; set; } = 340;
    public int LightboxControlsPosition { get; set; } = 3; // 0=TopCenter, 1=TopRight, 2=BottomLeft, 3=BottomCenter, 4=BottomRight
    public bool LightboxFitToWindow { get; set; } = true;
    public bool LightboxFitSmallImages { get; set; } = true;
    public string? CustomExifToolPath { get; set; }
}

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
