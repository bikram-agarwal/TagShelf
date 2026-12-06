using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TagShelf.App.Shell;
using TagShelf.Core.Models;

namespace TagShelf.App.ViewModels;

public sealed class TileSizing : ObservableObject
{
    public const double MinWidth = 112;
    public const double MaxWidth = 320;

    public double Width
    {
        get => field;
        set
        {
            double clamped = Math.Clamp(value, MinWidth, MaxWidth);
            if (SetProperty(ref field, clamped))
            {
                OnPropertyChanged(nameof(Height));
                OnPropertyChanged(nameof(ImageHeight));
                OnPropertyChanged(nameof(CellWidth));
                OnPropertyChanged(nameof(CellHeight));
            }
        }
    } = 172;

    public double Height => Width + 32;
    public double ImageHeight => Math.Max(72, Width - 28);
    public double CellWidth => Width + 8;
    public double CellHeight => Height + 8;
}

public sealed partial class MediaItemViewModel : ObservableObject
{
    private readonly ShellThumbnailService _thumbnailService;
    private int _thumbnailLoadStarted;

    public MediaItem Model { get; }
    public TileSizing Sizing { get; }

    public string FilePath => Model.FilePath;
    public string FolderPath => Model.FolderPath;
    public string FileName => Model.FileName;
    public string ExtensionLabel => Model.Extension.TrimStart('.').ToUpperInvariant();
    public bool IsVideo => Model.Kind == MediaKind.Video;
    public bool IsCloudOnly => Model.IsCloudOnly;
    public int Rating => Model.Rating;
    public bool HasRating => Model.Rating > 0;
    public string RatingStarsText => Model.Rating > 0 ? new string('★', Model.Rating) : string.Empty;
    public int TagCount => Model.Tags.Count;
    public string TagSummaryText => Model.Tags.Count == 0 ? "Untagged" : string.Join(", ", Model.Tags);
    public string DimensionsText => Model.Width > 0 && Model.Height > 0 ? $"{Model.Width} × {Model.Height}" : "—";
    public string FileSizeText => FormatFileSize(Model.FileSizeBytes);
    public string DateDisplayText => (Model.DateTakenUtc ?? Model.LastWriteTimeUtc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string CreatedDisplayText => (Model.CreationTimeUtc.Ticks > 0 ? Model.CreationTimeUtc : Model.LastWriteTimeUtc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string ModifiedDisplayText => Model.LastWriteTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public bool HasDuration => IsVideo && Model.DurationSeconds > 0;

    public string DurationText
    {
        get
        {
            if (!IsVideo || Model.DurationSeconds <= 0) return string.Empty;
            var span = TimeSpan.FromSeconds(Model.DurationSeconds);
            return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"m\:ss");
        }
    }

    public ImageSource? Thumbnail
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    public bool IsSelected
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    public string SortValueText
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasSortValue));
            }
        }
    } = string.Empty;

    public bool HasSortValue => !string.IsNullOrEmpty(SortValueText);

    public void UpdateSortValue(TagShelf.Core.Storage.MediaSortField sortField)
    {
        SortValueText = sortField switch
        {
            TagShelf.Core.Storage.MediaSortField.DateTaken => (Model.DateTakenUtc ?? Model.LastWriteTimeUtc).ToLocalTime().ToString("yyyy-MM-dd"),
            TagShelf.Core.Storage.MediaSortField.Created => (Model.CreationTimeUtc.Ticks > 0 ? Model.CreationTimeUtc : Model.LastWriteTimeUtc).ToLocalTime().ToString("yyyy-MM-dd"),
            TagShelf.Core.Storage.MediaSortField.Modified => Model.LastWriteTimeUtc.ToLocalTime().ToString("yyyy-MM-dd"),
            TagShelf.Core.Storage.MediaSortField.Size => FileSizeText,
            TagShelf.Core.Storage.MediaSortField.Dimension => DimensionsText,
            TagShelf.Core.Storage.MediaSortField.Duration => HasDuration ? DurationText : string.Empty,
            _ => string.Empty
        };
    }

    public MediaItemViewModel(MediaItem model, ShellThumbnailService thumbnailService, TileSizing sizing)
    {
        Model = model;
        _thumbnailService = thumbnailService;
        Sizing = sizing;
    }

    public void EnsureThumbnailLoaded(DispatcherQueue dispatcher)
    {
        if (Interlocked.Exchange(ref _thumbnailLoadStarted, 1) == 1) return;

        // For local (non-cloud) photos, decode directly via WinUI BitmapImage (WIC) at 256px width.
        // This guarantees real photo thumbnails and avoids Windows Shell returning generic document icons.
        if (!Model.IsCloudOnly && !IsVideo && File.Exists(Model.FilePath))
        {
            dispatcher.TryEnqueue(() =>
            {
                try
                {
                    var bitmap = new BitmapImage
                    {
                        DecodePixelWidth = 256,
                        DecodePixelType = DecodePixelType.Logical,
                        UriSource = new Uri(Model.FilePath)
                    };
                    Thumbnail = bitmap;
                }
                catch
                {
                    // Fall back to Shell thumbnail if WIC cannot decode this format directly
                    LoadViaShellThumbnail(dispatcher);
                }
            });
            return;
        }

        LoadViaShellThumbnail(dispatcher);
    }

    private void LoadViaShellThumbnail(DispatcherQueue dispatcher)
    {
        _ = Task.Run(async () =>
        {
            var bitmap = await _thumbnailService.GetThumbnailAsync(Model.FilePath, 256, Model.IsCloudOnly, dispatcher);
            if (bitmap is not null)
            {
                dispatcher.TryEnqueue(() => Thumbnail = bitmap);
            }
        });
    }

    public void NotifyMetadataChanged()
    {
        OnPropertyChanged(nameof(TagCount));
        OnPropertyChanged(nameof(TagSummaryText));
        OnPropertyChanged(nameof(Rating));
        OnPropertyChanged(nameof(HasRating));
        OnPropertyChanged(nameof(RatingStarsText));
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
}

public sealed record InspectorTagChip(string Name, int MatchCount, int TotalSelected)
{
    public bool IsPartial => TotalSelected > 1 && MatchCount < TotalSelected;
    public string DisplayLabel => IsPartial ? $"{Name} ({MatchCount}/{TotalSelected})" : Name;
}

public sealed class TagSummaryViewModel : ObservableObject
{
    public string Name { get; }
    public int FileCount { get => field; set => SetProperty(ref field, value); }
    public bool IsSelected { get => field; set => SetProperty(ref field, value); }

    public TagSummaryViewModel(string name, int fileCount)
    {
        Name = name;
        FileCount = fileCount;
    }
}

public sealed class RatingSummaryViewModel : ObservableObject
{
    public int Rating { get; }
    public string Label { get; }
    public int FileCount { get => field; set => SetProperty(ref field, value); }
    public bool IsSelected { get => field; set => SetProperty(ref field, value); }

    public RatingSummaryViewModel(int rating, string label, int fileCount)
    {
        Rating = rating;
        Label = label;
        FileCount = fileCount;
    }
}

public sealed class MediaGroup : ObservableObject
{
    public string FolderPath { get; }
    public string DisplayPath { get; }
    public string IconGlyph { get; }
    public string BadgeText { get; }
    public bool HasBadgeText => !string.IsNullOrEmpty(BadgeText);
    public bool HasIconGlyph => string.IsNullOrEmpty(BadgeText) && !string.IsNullOrEmpty(IconGlyph);
    public TileSizing Sizing { get; }
    public ObservableCollection<MediaItemViewModel> Items { get; }
    public int TotalCount => Items.Count;
    public string HeaderText => $"{DisplayPath}  ({Items.Count:N0})";

    public bool IsExpanded
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(ChevronGlyph));
            }
        }
    } = true;

    public string ChevronGlyph => IsExpanded ? "\uE70D" : "\uE76C";

    public MediaGroup(string folderPath, string displayPath, string iconGlyph, TileSizing sizing, IEnumerable<MediaItemViewModel> items, string badgeText = "")
    {
        FolderPath = folderPath;
        DisplayPath = displayPath;
        IconGlyph = iconGlyph;
        BadgeText = badgeText;
        Sizing = sizing;
        Items = new ObservableCollection<MediaItemViewModel>(items);
    }

    public void ToggleExpanded() => IsExpanded = !IsExpanded;
}

public sealed class FolderTreeNode : ObservableObject
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public int FileCount { get; set; }
    public bool IsExpanded { get => field; set => SetProperty(ref field, value); }
    public ObservableCollection<FolderTreeNode> Children { get; } = [];
}
