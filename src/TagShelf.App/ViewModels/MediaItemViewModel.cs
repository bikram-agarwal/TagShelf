using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TagShelf.App.Resources;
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
                OnPropertyChanged(nameof(CellWidth));
                OnPropertyChanged(nameof(CellHeight));
            }
        }
    } = 172;

    public int LayoutStyle
    {
        get => field;
        set
        {
            int clamped = Math.Clamp(value, 0, 3);
            if (SetProperty(ref field, clamped))
            {
                NotifyLayoutMetricsChanged();
            }
        }
    } = 0;

    public int ThumbnailScaling
    {
        get => field;
        set
        {
            int clamped = Math.Clamp(value, 0, 1);
            if (SetProperty(ref field, clamped))
            {
                OnPropertyChanged(nameof(EffectiveThumbnailStretch));
            }
        }
    } = 1;

    public int CardPrimaryLabel
    {
        get => field;
        set
        {
            int clamped = Math.Clamp(value, 0, 9);
            if (SetProperty(ref field, clamped))
            {
                NotifyLayoutMetricsChanged();
            }
        }
    } = 1;

    public int CardSecondaryLabel
    {
        get => field;
        set
        {
            int clamped = Math.Clamp(value, 0, 9);
            if (SetProperty(ref field, clamped))
            {
                NotifyLayoutMetricsChanged();
            }
        }
    } = 2;

    public int HoverLabel
    {
        get => field;
        set => SetProperty(ref field, Math.Clamp(value, 0, 9));
    } = 1;

    public bool IsGeometryLayout => LayoutStyle is 2 or 3;
    public bool IsUniformLayout => !IsGeometryLayout;
    public bool ShowPrimaryLabel => LayoutStyle == 0 && CardPrimaryLabel != 0;
    public bool ShowSecondaryLabel => LayoutStyle == 0 && CardSecondaryLabel != 0;
    public bool ShowCaptionArea => ShowPrimaryLabel || ShowSecondaryLabel;
    public Stretch EffectiveThumbnailStretch => ThumbnailScaling == 0 ? Stretch.Uniform : Stretch.UniformToFill;

    private double CaptionHeightPixels => (ShowPrimaryLabel, ShowSecondaryLabel) switch
    {
        (true, true) => 54,
        (true, false) or (false, true) => 30,
        _ => 0
    };

    public GridLength CaptionHeight => new(CaptionHeightPixels);
    public double Height => LayoutStyle == 0 ? Math.Max(Width, Width - 22 + CaptionHeightPixels) : Width;
    public double ImageHeight => Math.Max(72, Width - 28);
    public double CellWidth => Width + 8;
    public double CellHeight => Height + 8;

    private void NotifyLayoutMetricsChanged()
    {
        OnPropertyChanged(nameof(IsGeometryLayout));
        OnPropertyChanged(nameof(IsUniformLayout));
        OnPropertyChanged(nameof(ShowPrimaryLabel));
        OnPropertyChanged(nameof(ShowSecondaryLabel));
        OnPropertyChanged(nameof(ShowCaptionArea));
        OnPropertyChanged(nameof(CaptionHeight));
        OnPropertyChanged(nameof(Height));
        OnPropertyChanged(nameof(CellHeight));
    }
}

public sealed partial class MediaItemViewModel : ObservableObject
{
    private readonly ShellThumbnailService _thumbnailService;
    private int _thumbnailLoadStarted;
    private int _thumbnailGeneration;
    private DispatcherQueue? _dispatcher;
    private TagShelf.Core.Storage.MediaSortField _activeSortField;

    public MediaItem Model { get; }
    public TileSizing Sizing { get; }

    public string FilePath => Model.FilePath;
    public string FolderPath => Model.FolderPath;
    public string FileName => Model.FileName;
    public string ExtensionLabel => Model.Extension.TrimStart('.').ToUpperInvariant();
    public bool IsVideo => Model.Kind == MediaKind.Video;
    public string MediaTypeGlyph => IsVideo ? "\uE714" : "\uEB9F";
    public bool IsCloudOnly => Model.IsCloudOnly;
    public MediaFileIssue FileIssue => Model.FileIssue;
    public bool HasFileIssue => Model.FileIssue != MediaFileIssue.None;
    public string FileIssueTooltip => Model.FileIssueDetail ?? string.Empty;

    public void SetFileIssue(MediaFileIssue issue, string? detail)
    {
        if (Model.FileIssue == issue && string.Equals(Model.FileIssueDetail, detail, StringComparison.Ordinal)) return;
        Model.FileIssue = issue;
        Model.FileIssueDetail = detail;
        OnPropertyChanged(nameof(FileIssue));
        OnPropertyChanged(nameof(HasFileIssue));
        OnPropertyChanged(nameof(FileIssueTooltip));
    }
    public int Rating => Model.Rating;
    public bool HasRating => Model.Rating > 0;
    public string RatingStarsText => Model.Rating > 0 ? new string('★', Model.Rating) : string.Empty;
    public string RatingDisplayText => Model.Rating > 0 ? new string('★', Model.Rating) + new string('☆', 5 - Model.Rating) : string.Empty;
    public int TagCount => Model.Tags.Count;
    public bool HasTags => Model.Tags.Count > 0;
    public IReadOnlyList<string> TagsList => Model.Tags.Count == 0 ? Array.Empty<string>() : Model.Tags.ToArray();
    public string TagSummaryText => Model.Tags.Count == 0 ? Strings.SidebarUntagged : string.Join(", ", Model.Tags);
    public string DimensionsText => Model.Width > 0 && Model.Height > 0 ? $"{Model.Width} × {Model.Height}" : "—";
    public string FileSizeText => FormatFileSize(Model.FileSizeBytes);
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

    public bool IsCut
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(TileOpacity));
            }
        }
    }

    public double TileOpacity => IsCut ? 0.45 : 1.0;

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

    public bool HasSortValue => !string.IsNullOrEmpty(SortValueText) && !IsSortValueDuplicatedByCardLabels();

    public void RefreshSortBadgeVisibility() => OnPropertyChanged(nameof(HasSortValue));

    private bool IsSortValueDuplicatedByCardLabels()
    {
        if (Sizing.LayoutStyle != 0) return false;

        int matchingLabel = _activeSortField switch
        {
            TagShelf.Core.Storage.MediaSortField.Created => 8,   // Created
            TagShelf.Core.Storage.MediaSortField.Modified => 9,  // Modified
            TagShelf.Core.Storage.MediaSortField.Dimension => 4, // Dimension
            TagShelf.Core.Storage.MediaSortField.Size => 3,      // Size
            _ => -1
        };

        return matchingLabel > 0 &&
            (Sizing.CardPrimaryLabel == matchingLabel || Sizing.CardSecondaryLabel == matchingLabel);
    }

    public string PrimaryLabelText { get => field; set => SetProperty(ref field, value); } = string.Empty;
    public string SecondaryLabelText { get => field; set => SetProperty(ref field, value); } = string.Empty;
    public string HoverLabelText
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasHoverLabel));
            }
        }
    } = string.Empty;

    public bool HasHoverLabel => Sizing.LayoutStyle != 0 && !string.IsNullOrEmpty(HoverLabelText);

    public void UpdateCardLabels(int primaryField, int secondaryField, int hoverField)
    {
        PrimaryLabelText = FormatCardLabel(primaryField);
        SecondaryLabelText = FormatCardLabel(secondaryField);
        HoverLabelText = FormatCardLabel(hoverField);
        OnPropertyChanged(nameof(HasHoverLabel));
    }

    public void RefreshHoverLabelVisibility() => OnPropertyChanged(nameof(HasHoverLabel));

    private string FormatCardLabel(int fieldIndex) => fieldIndex switch
    {
        1 => FileName,
        2 => TagSummaryText,
        3 => FileSizeText,
        4 => DimensionsText,
        6 => Path.GetFileName(FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } folderName
            ? folderName
            : FolderPath,
        7 => ExtensionLabel,
        8 => CreatedDisplayText,
        9 => ModifiedDisplayText,
        _ => string.Empty
    };

    public void UpdateSortValue(TagShelf.Core.Storage.MediaSortField sortField)
    {
        _activeSortField = sortField;
        SortValueText = sortField switch
        {
            TagShelf.Core.Storage.MediaSortField.Created => (Model.CreationTimeUtc.Ticks > 0 ? Model.CreationTimeUtc : Model.LastWriteTimeUtc).ToLocalTime().ToString("yyyy-MM-dd"),
            TagShelf.Core.Storage.MediaSortField.Modified => Model.LastWriteTimeUtc.ToLocalTime().ToString("yyyy-MM-dd"),
            TagShelf.Core.Storage.MediaSortField.Dimension => DimensionsText,
            TagShelf.Core.Storage.MediaSortField.Duration => HasDuration ? DurationText : string.Empty,
            TagShelf.Core.Storage.MediaSortField.Size => FileSizeText,
            _ => string.Empty
        };
        OnPropertyChanged(nameof(HasSortValue));
    }

    public MediaItemViewModel(MediaItem model, ShellThumbnailService thumbnailService, TileSizing sizing)
    {
        Model = model;
        _thumbnailService = thumbnailService;
        Sizing = sizing;
        UpdateCardLabels(sizing.CardPrimaryLabel, sizing.CardSecondaryLabel, sizing.HoverLabel);
    }

    public void EnsureThumbnailLoaded(DispatcherQueue dispatcher, bool bypassCache = false)
    {
        if (Interlocked.Exchange(ref _thumbnailLoadStarted, 1) == 1) return;
        _dispatcher = dispatcher;
        int generation = Volatile.Read(ref _thumbnailGeneration);

        // For local (non-cloud) photos, decode directly via WinUI BitmapImage (WIC) at 256px width.
        // Avoid synchronous File.Exists on the UI thread during scroll; ImageFailed falls back to Shell thumbnail.
        if (!Model.IsCloudOnly && !IsVideo)
        {
            void AssignLocalBitmap()
            {
                if (generation != Volatile.Read(ref _thumbnailGeneration)) return;
                try
                {
                    var bitmap = new BitmapImage
                    {
                        CreateOptions = bypassCache ? BitmapCreateOptions.IgnoreImageCache : BitmapCreateOptions.None,
                        DecodePixelWidth = 256,
                        DecodePixelType = DecodePixelType.Logical
                    };
                    bitmap.ImageFailed += (_, _) =>
                    {
                        // Async WIC decode failure (missing file, transient lock, or unsupported codec): fall back to Shell thumbnail
                        // instead of leaving a permanently blank tile.
                        if (generation == Volatile.Read(ref _thumbnailGeneration))
                        {
                            LoadViaShellThumbnail(dispatcher, generation);
                        }
                    };
                    bitmap.UriSource = new Uri(Model.FilePath);
                    if (generation == Volatile.Read(ref _thumbnailGeneration)) ReplaceThumbnail(bitmap);
                }
                catch
                {
                    // Fall back to Shell thumbnail if WIC cannot decode this format directly
                    LoadViaShellThumbnail(dispatcher, generation);
                }
            }

            if (dispatcher.HasThreadAccess)
            {
                AssignLocalBitmap();
            }
            else
            {
                dispatcher.TryEnqueue(AssignLocalBitmap);
            }
            return;
        }

        LoadViaShellThumbnail(dispatcher, generation);
    }

    private void LoadViaShellThumbnail(DispatcherQueue dispatcher, int generation, int retryAttempt = 0)
    {
        bool isCloudOnly = Model.IsCloudOnly;
        const int requestedSize = 256;
        _ = Task.Run(async () =>
        {
            var bitmap = await _thumbnailService.GetThumbnailAsync(Model.FilePath, requestedSize, isCloudOnly, dispatcher, IsVideo);
            if (generation != Volatile.Read(ref _thumbnailGeneration)) return;

            if (bitmap is not null)
            {
                dispatcher.TryEnqueue(() =>
                {
                    if (generation == Volatile.Read(ref _thumbnailGeneration)) ReplaceThumbnail(bitmap);
                });
            }
            else if (retryAttempt == 0 && !isCloudOnly)
            {
                // Transient write/lock race: clear any dead failed BitmapImage and retry once after a brief delay while visible.
                await Task.Delay(600);
                if (generation != Volatile.Read(ref _thumbnailGeneration)) return;
                dispatcher.TryEnqueue(() =>
                {
                    if (generation != Volatile.Read(ref _thumbnailGeneration)) return;
                    ReplaceThumbnail(null);
                    if (_liveTiles > 0)
                    {
                        LoadViaShellThumbnail(dispatcher, generation, retryAttempt: 1);
                    }
                    else
                    {
                        Interlocked.Exchange(ref _thumbnailLoadStarted, 0);
                    }
                });
            }
            else
            {
                // Allow a later pass (scroll/refresh/selection) to retry instead of leaving a dead BitmapImage.
                dispatcher.TryEnqueue(() =>
                {
                    if (generation == Volatile.Read(ref _thumbnailGeneration)) ReplaceThumbnail(null);
                });
                Interlocked.Exchange(ref _thumbnailLoadStarted, 0);
            }
        });
    }

    // How many realized tiles currently show this item (UI thread only). A refresh can prepare an item's new tile before
    // the old one is cleared, so "a tile was cleared" alone doesn't mean nothing shows the item any more.
    private int _liveTiles;

    public void NoteTileShown() => _liveTiles++;

    public void NoteTileGone()
    {
        if (_liveTiles > 0) _liveTiles--;
    }

    /// <summary>
    /// Lets go of the decoded thumbnail of an item that is no longer on screen, so scrolling through a big library doesn't
    /// keep a bitmap for every tile ever shown. The next time the tile is shown it is loaded again (it is a small decode).
    /// A load still in flight is discarded rather than put back.
    /// </summary>
    public void ReleaseThumbnail()
    {
        if (_liveTiles > 0) return;   // a tile showing this item exists (again) after all
        if (Volatile.Read(ref _thumbnailLoadStarted) == 0) return;
        Interlocked.Increment(ref _thumbnailGeneration);
        Interlocked.Exchange(ref _thumbnailLoadStarted, 0);
        ReplaceThumbnail(null);
    }

    /// <summary>
    /// Set by the page: frees the pixels of a thumbnail that was just replaced or released (see <see cref="ReplaceThumbnail"/>),
    /// at a moment of its choosing, once nothing shows it.
    /// </summary>
    public static Action<BitmapImage>? FreeDroppedThumbnail { get; set; }

    /// <summary>
    /// Swaps the thumbnail and hands the one it replaces to the page to free. WinUI keeps a BitmapImage's decoded pixels after
    /// the last reference to it is gone; only clearing its source lets them go. Measured on a 26 000-photo library, after one
    /// scroll through it and a GC: 1.3-1.5 GB of released thumbnails were still allocated (1.7-2.2 GB of RAM in all); with
    /// this, 0.6 GB of RAM.
    /// The tiles bound to Thumbnail have moved on by then (the property change updates them first).
    /// </summary>
    private void ReplaceThumbnail(ImageSource? next)
    {
        var previous = Thumbnail;
        Thumbnail = next;
        if (previous is BitmapImage { UriSource: not null } dropped && !ReferenceEquals(previous, next))
        {
            FreeDroppedThumbnail?.Invoke(dropped);
        }
    }

    /// <summary>Loads the thumbnail again the way a freshly created item would, keeping the current one on screen until then.</summary>
    private void ReloadThumbnail()
    {
        if (_dispatcher is null) return;   // never shown yet: its first load will already see the new state
        Interlocked.Increment(ref _thumbnailGeneration);
        Interlocked.Exchange(ref _thumbnailLoadStarted, 0);
        EnsureThumbnailLoaded(_dispatcher, bypassCache: true);
    }

    /// <summary>
    /// Takes over the size, modified time and online-only state the file has after a metadata write, so the card labels,
    /// the inspector, the sort badge and the OneDrive badge stop showing the old ones. (Re-sorting the grid is the
    /// caller's job.) Returns true when the file just stopped being (or became) online-only.
    /// </summary>
    public bool ApplyFileStamp(long sizeBytes, DateTime lastWriteTimeUtc, bool isCloudOnly)
    {
        bool cloudStateChanged = Model.IsCloudOnly != isCloudOnly;
        Model.FileSizeBytes = sizeBytes;
        Model.LastWriteTimeUtc = lastWriteTimeUtc;
        Model.IsCloudOnly = isCloudOnly;

        OnPropertyChanged(nameof(FileSizeText));
        OnPropertyChanged(nameof(ModifiedDisplayText));
        OnPropertyChanged(nameof(CreatedDisplayText));   // files without a creation time show the modified time here
        UpdateSortValue(_activeSortField);
        UpdateCardLabels(Sizing.CardPrimaryLabel, Sizing.CardSecondaryLabel, Sizing.HoverLabel);

        if (cloudStateChanged)
        {
            OnPropertyChanged(nameof(IsCloudOnly));
            // Online-only files get their thumbnail from the shell; local ones are decoded from the file itself.
            ReloadThumbnail();
        }

        return cloudStateChanged;
    }

    public void NotifyMetadataChanged()
    {
        OnPropertyChanged(nameof(TagCount));
        OnPropertyChanged(nameof(HasTags));
        OnPropertyChanged(nameof(TagsList));
        OnPropertyChanged(nameof(TagSummaryText));
        OnPropertyChanged(nameof(Rating));
        OnPropertyChanged(nameof(HasRating));
        OnPropertyChanged(nameof(RatingStarsText));
        OnPropertyChanged(nameof(RatingDisplayText));
        UpdateCardLabels(Sizing.CardPrimaryLabel, Sizing.CardSecondaryLabel, Sizing.HoverLabel);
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
    public bool IsExcluded { get => field; set => SetProperty(ref field, value); }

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
    public BulkObservableCollection<MediaItemViewModel> Items { get; }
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
                OnPropertyChanged(nameof(ChevronRotation));
            }
        }
    } = true;

    /// <summary>
    /// Tracks whether the group's tile body is currently visible and bound. Stays true while a collapse animation is in flight,
    /// then turns false on completion so <see cref="ItemsWhenShown"/> unbinds the repeater and releases decoded thumbnails.
    /// </summary>
    public bool IsBodyVisible
    {
        get => field;
        set => SetProperty(ref field, value);
    } = true;

    public bool IsActiveSection
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(DotHeight));
                OnPropertyChanged(nameof(ActiveDotOpacity));
            }
        }
    }

    public double DotHeight => IsActiveSection ? 16 : 6;
    public double ActiveDotOpacity => IsActiveSection ? 1.0 : 0.0;

    public string ChevronGlyph => IsExpanded ? "\uE70D" : "\uE76C";
    public float ChevronRotation => IsExpanded ? 0f : -90f;

    public MediaGroup(string folderPath, string displayPath, string iconGlyph, TileSizing sizing, IEnumerable<MediaItemViewModel> items, string badgeText = "")
    {
        FolderPath = folderPath;
        DisplayPath = displayPath;
        IconGlyph = iconGlyph;
        BadgeText = badgeText;
        Sizing = sizing;
        Items = new BulkObservableCollection<MediaItemViewModel>(items);

        // Items move in and out of a group after rating/tag edits; keep the "Title (count)" header in step.
        Items.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(TotalCount));
            OnPropertyChanged(nameof(HeaderText));
        };
    }

    public void ToggleExpanded() => SetExpandedImmediate(!IsExpanded);

    public void SetExpandedImmediate(bool expanded)
    {
        IsExpanded = expanded;
        IsBodyVisible = expanded;
    }

    public void CommitCollapsedBody()
    {
        if (!IsExpanded)
        {
            IsBodyVisible = false;
        }
    }

    /// <summary>
    /// What one of the group's two tile repeaters (uniform grid, justified / masonry) is bound to: the items while the group
    /// is expanded and that repeater's layout is the one in use, otherwise nothing. A hidden repeater is never laid out, so it
    /// never lets its tiles go: a collapsed group (or the repeater of the other layout) kept every tile it had, and with them
    /// their decoded thumbnails, for as long as the app ran. Unbinding it clears them like a scroll does.
    /// </summary>
    public BulkObservableCollection<MediaItemViewModel>? ItemsWhenShown(bool isExpanded, bool layoutInUse) =>
        isExpanded && layoutInUse ? Items : null;
}

public sealed class FolderTreeNode : ObservableObject
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsRoot { get; init; }
    public int FileCount { get => field; set => SetProperty(ref field, value); }
    public bool IsExpanded { get => field; set => SetProperty(ref field, value); }
    public bool IsSelected { get => field; set => SetProperty(ref field, value); }
    public bool IsExcluded { get => field; set => SetProperty(ref field, value); }
    public bool IsExcludedByAncestor
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(ContentOpacity));
            }
        }
    }
    public double ContentOpacity => IsExcludedByAncestor ? 0.45 : 1.0;
    public ObservableCollection<FolderTreeNode> Children { get; } = [];
}
