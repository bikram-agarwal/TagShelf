using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using TagShelf.App.Shell;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;

namespace TagShelf.App.ViewModels;

public enum LibraryViewMode
{
    AllMedia = 0,
    Untagged = 1,
    Tags = 2,
    Folder = 3,
    Rating = 4
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly LibraryDatabase _database;
    private readonly CompositeMetadataService _metadataService;
    private readonly LibraryScanner _scanner;
    private readonly LibraryWatcher _watcher;
    private readonly TagEditService _editService;
    private readonly FileOperationsService _fileOperations;
    private readonly ShellThumbnailService _thumbnailService;
    private readonly DispatcherQueue _dispatcher;

    private List<TagSummary> _allTags = [];
    private CancellationTokenSource? _scanCts;
    private int _lightboxIndex = -1;
    private IReadOnlyList<MediaItemViewModel>? _lightboxScopedItems;
    public bool IsLightboxScoped => _lightboxScopedItems is not null;

    public event Action? FolderTreeRebuilt;

    public ObservableCollection<RootFolder> RootFolders { get; } = [];
    public ObservableCollection<TagSummaryViewModel> FilteredTags { get; } = [];
    public ObservableCollection<RatingSummaryViewModel> RatingSummaries { get; } = [];
    public ObservableCollection<FolderTreeNode> FolderTreeRoots { get; } = [];
    public ObservableCollection<string> ActiveTags { get; } = [];
    public ObservableCollection<MediaItemViewModel> MediaItems { get; } = [];
    public ObservableCollection<MediaGroup> GroupedMediaItems { get; } = [];
    public ObservableCollection<InspectorTagChip> InspectorTags { get; } = [];
    public List<MediaItemViewModel> SelectedMediaItems { get; } = [];
    public TileSizing TileSizing { get; } = new();

    public AppSettings Settings { get => field; set => SetProperty(ref field, value); }
    public int TotalMediaCount { get => field; set => SetProperty(ref field, value); }
    public int UntaggedCount { get => field; set => SetProperty(ref field, value); }

    public LibraryViewMode ViewMode
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasContextFilterBanner));
                OnPropertyChanged(nameof(IsAllMediaSelected));
                OnPropertyChanged(nameof(IsUntaggedSelected));
                UpdateSidebarSelectionHighlights();
            }
        }
    }

    public bool IsAllMediaSelected => ViewMode == LibraryViewMode.AllMedia;
    public bool IsUntaggedSelected => ViewMode == LibraryViewMode.Untagged;

    public int TagSortOrderIndex
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(TagSortLabel));
                if (Settings is not null && Settings.TagSortOrderIndex != value)
                {
                    Settings.TagSortOrderIndex = value;
                    _database?.SaveSettings(Settings);
                }
                ApplySidebarTagFilter();
            }
        }
    }

    public string TagSortLabel => TagSortOrderIndex == 0 ? "Count" : "A–Z";

    public void ToggleTagSortOrder() => TagSortOrderIndex = TagSortOrderIndex == 0 ? 1 : 0;

    public string TagSearchQuery
    {
        get => field;
        set { if (SetProperty(ref field, value)) ApplySidebarTagFilter(); }
    }

    public string MediaSearchQuery
    {
        get => field;
        set { if (SetProperty(ref field, value)) RefreshMediaGrid(); }
    }

    public int KindFilterIndex
    {
        get => field;
        set
        {
            int clamped = Math.Clamp(value, 0, 2);
            if (SetProperty(ref field, clamped))
            {
                if (Settings is not null && Settings.KindFilterIndex != clamped)
                {
                    Settings.KindFilterIndex = clamped;
                    _database?.SaveSettings(Settings);
                }
                OnPropertyChanged(nameof(IsVideosFilterActive));
                if (clamped != 2 && SortOrderIndex == 4)
                {
                    SortOrderIndex = 0; // Reset Duration sort when leaving Videos filter
                    return;
                }
                RefreshMediaGrid();
            }
        }
    }

    public bool IsVideosFilterActive => KindFilterIndex == 2;

    public int SortOrderIndex
    {
        get => field;
        set
        {
            int clamped = Math.Clamp(value, 0, 5);
            if (SetProperty(ref field, clamped))
            {
                if (Settings is not null && Settings.SortOrderIndex != clamped)
                {
                    Settings.SortOrderIndex = clamped;
                    _database?.SaveSettings(Settings);
                }
                RefreshMediaGrid();
            }
        }
    }

    public bool SortDescending
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(SortDirectionGlyph));
                OnPropertyChanged(nameof(SortDirectionTooltip));
                if (Settings is not null && Settings.SortDescending != value)
                {
                    Settings.SortDescending = value;
                    _database?.SaveSettings(Settings);
                }
                RefreshMediaGrid();
            }
        }
    }

    public string SortDirectionGlyph => SortDescending ? "\uE74B" : "\uE74A";
    public string SortDirectionTooltip => SortDescending ? "Descending — click for Ascending" : "Ascending — click for Descending";

    public void ToggleSortDirection() => SortDescending = !SortDescending;

    public int GroupByMode
    {
        get => field;
        set
        {
            int clamped = Math.Clamp(value, 0, 6);
            if (SetProperty(ref field, clamped))
            {
                if (Settings is not null && Settings.GroupByMode != clamped)
                {
                    Settings.GroupByMode = clamped;
                    Settings.GroupByPath = clamped == 4;
                    _database?.SaveSettings(Settings);
                }
                RebuildGroupedMedia();
                OnPropertyChanged(nameof(IsGrouped));
                OnPropertyChanged(nameof(UsesRepeaterSelection));
                OnPropertyChanged(nameof(IsFlatGridVisible));
                OnPropertyChanged(nameof(IsFlatUniformGridVisible));
                OnPropertyChanged(nameof(IsFlatGeometryGridVisible));
                OnPropertyChanged(nameof(IsGroupedGridVisible));
            }
        }
    }

    public int LayoutStyle
    {
        get => field;
        set
        {
            int clamped = Math.Clamp(value, 0, 3);
            if (SetProperty(ref field, clamped))
            {
                TileSizing.LayoutStyle = clamped;
                if (Settings is not null && Settings.LayoutStyle != clamped)
                {
                    Settings.LayoutStyle = clamped;
                    _database?.SaveSettings(Settings);
                }
                OnPropertyChanged(nameof(IsGeometryLayout));
                OnPropertyChanged(nameof(UsesRepeaterSelection));
                OnPropertyChanged(nameof(IsFlatUniformGridVisible));
                OnPropertyChanged(nameof(IsFlatGeometryGridVisible));
                OnPropertyChanged(nameof(LayoutStyleGlyph));
                OnPropertyChanged(nameof(LayoutStyleTooltip));
                foreach (var item in MediaItems)
                {
                    item.RefreshSortBadgeVisibility();
                    item.RefreshHoverLabelVisibility();
                }
            }
        }
    }

    public bool IsGeometryLayout => LayoutStyle is 2 or 3;
    public bool UsesRepeaterSelection => IsGrouped || IsGeometryLayout;
    public bool IsGrouped => GroupByMode != 0;
    public bool IsFlatGridVisible => HasRoots && !IsGrouped;
    public bool IsFlatUniformGridVisible => HasRoots && !IsGrouped && !IsGeometryLayout;
    public bool IsFlatGeometryGridVisible => HasRoots && !IsGrouped && IsGeometryLayout;
    public bool IsGroupedGridVisible => HasRoots && IsGrouped;

    public string LayoutStyleGlyph => LayoutStyle switch
    {
        1 => "\uE80A", // Tile (grid)
        2 => "\uF0E2", // Justified (horizontal rows)
        3 => "\uE8A9", // Masonry (columns)
        _ => "\uE8FD"  // Card
    };

    public string LayoutStyleTooltip => LayoutStyle switch
    {
        1 => "Layout: Tile view (click to switch)",
        2 => "Layout: Justified view (click to switch)",
        3 => "Layout: Masonry view (click to switch)",
        _ => "Layout: Card view (click to switch)"
    };

    public void CycleLayoutStyle() => LayoutStyle = (LayoutStyle + 1) % 4;

    public void ApplyLayoutAppearanceSettings(int layoutStyle, int thumbnailScaling, int primaryLabel, int secondaryLabel, int hoverLabel)
    {
        if (primaryLabel != 0 && primaryLabel == secondaryLabel)
        {
            secondaryLabel = 0;
        }
        LayoutStyle = layoutStyle;
        TileSizing.ThumbnailScaling = thumbnailScaling;
        TileSizing.CardPrimaryLabel = primaryLabel;
        TileSizing.CardSecondaryLabel = secondaryLabel;
        TileSizing.HoverLabel = hoverLabel;
        foreach (var item in MediaItems)
        {
            item.UpdateCardLabels(primaryLabel, secondaryLabel, hoverLabel);
            item.RefreshSortBadgeVisibility();
        }
    }

    public void AdjustThumbnailSize(double delta)
    {
        double next = Math.Clamp(TileSizing.Width + delta, TileSizing.MinWidth, TileSizing.MaxWidth);
        if (Math.Abs(next - TileSizing.Width) < 0.5) return;
        TileSizing.Width = next;
        Settings.ThumbnailSize = next;
        _database.SaveSettings(Settings);
    }

    public string? ActiveFolderPath
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasContextFilterBanner));
                OnPropertyChanged(nameof(ContextFilterBannerText));
            }
        }
    }

    public int? ActiveRatingFilter
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasContextFilterBanner));
                OnPropertyChanged(nameof(ContextFilterBannerText));
            }
        }
    }

    public bool HasContextFilterBanner =>
        (ViewMode == LibraryViewMode.Folder && !string.IsNullOrEmpty(ActiveFolderPath)) ||
        (ViewMode == LibraryViewMode.Rating && ActiveRatingFilter.HasValue);

    public string ContextFilterBannerText => ViewMode switch
    {
        LibraryViewMode.Folder when !string.IsNullOrEmpty(ActiveFolderPath) =>
            $"Folder: {ActiveFolderPath}" + (Settings.IncludeSubfoldersInFolderView ? " (incl. subfolders)" : string.Empty),
        LibraryViewMode.Rating when ActiveRatingFilter.HasValue =>
            ActiveRatingFilter.Value == 0 ? "Rating: Unrated" : $"Rating: {new string('★', ActiveRatingFilter.Value)}",
        _ => string.Empty
    };

    public bool IsScanning
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsNotScanning));
            }
        }
    }
    public bool IsNotScanning => !IsScanning;

    public string ScanStatusText { get => field; set => SetProperty(ref field, value); }
    public bool IsWriting { get => field; set => SetProperty(ref field, value); }
    public string StatusMessage { get => field; set => SetProperty(ref field, value); }

    public bool HasRoots
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsFlatGridVisible));
                OnPropertyChanged(nameof(IsFlatUniformGridVisible));
                OnPropertyChanged(nameof(IsFlatGeometryGridVisible));
                OnPropertyChanged(nameof(IsGroupedGridVisible));
            }
        }
    }

    public bool CanUndo { get => field; set => SetProperty(ref field, value); }
    public bool CanRedo { get => field; set => SetProperty(ref field, value); }
    public string UndoTooltip { get => field; set => SetProperty(ref field, value); }
    public string RedoTooltip { get => field; set => SetProperty(ref field, value); }

    public MediaItemViewModel? PrimarySelectedItem { get => field; set => SetProperty(ref field, value); }
    public int SelectedCount { get => field; set => SetProperty(ref field, value); }
    public string SelectedTotalSizeText { get => field; set => SetProperty(ref field, value); } = string.Empty;
    public string SelectedSummaryHeaderText { get => field; set => SetProperty(ref field, value); } = string.Empty;
    public bool HasSelection { get => field; set => SetProperty(ref field, value); }
    public bool IsSingleSelection { get => field; set => SetProperty(ref field, value); }
    public double InspectorRatingValue { get => field; set => SetProperty(ref field, value); }

    public string MiscTitle { get => field; set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(HasMiscTitle)); } } = string.Empty;
    public string MiscSubject { get => field; set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(HasMiscSubject)); } } = string.Empty;
    public string MiscComments { get => field; set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(HasMiscComments)); } } = string.Empty;
    public bool HasMiscTitle => !string.IsNullOrWhiteSpace(MiscTitle);
    public bool HasMiscSubject => !string.IsNullOrWhiteSpace(MiscSubject);
    public bool HasMiscComments => !string.IsNullOrWhiteSpace(MiscComments);
    public bool HasAnyMiscMetadata { get => field; set => SetProperty(ref field, value); }

    // In-app lightbox viewer state
    public bool IsLightboxOpen { get => field; set => SetProperty(ref field, value); }
    public MediaItemViewModel? LightboxItem { get => field; set => SetProperty(ref field, value); }
    public string LightboxCounterText { get => field; set => SetProperty(ref field, value); }

    public MainViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;

        var dataDir = AppPaths.GetDataDirectory();
        _database = new LibraryDatabase(Path.Combine(dataDir, "library.db"));
        Settings = _database.LoadSettings();

        var windowsMetadata = new WindowsPropertyMetadataService();
        var exifToolMetadata = new ExifToolMetadataService(() => Settings.CustomExifToolPath);
        _metadataService = new CompositeMetadataService(windowsMetadata, exifToolMetadata);
        _scanner = new LibraryScanner(_database, _metadataService);
        _watcher = new LibraryWatcher();
        _editService = new TagEditService(_database, _metadataService, () => Settings.PreserveDateModified, _watcher);
        _fileOperations = new FileOperationsService(_database, _watcher);
        _thumbnailService = new ShellThumbnailService();

        ViewMode = LibraryViewMode.AllMedia;
        TagSearchQuery = string.Empty;
        MediaSearchQuery = string.Empty;
        ScanStatusText = string.Empty;
        StatusMessage = "Ready";
        UndoTooltip = "Undo (Ctrl+Z)";
        RedoTooltip = "Redo (Ctrl+Y)";
        InspectorRatingValue = -1;
        LightboxCounterText = string.Empty;
        TileSizing.Width = Settings.ThumbnailSize;
        TileSizing.ThumbnailScaling = Settings.ThumbnailScaling;
        TileSizing.CardPrimaryLabel = Settings.CardPrimaryLabel;
        TileSizing.CardSecondaryLabel = Settings.CardSecondaryLabel;
        TileSizing.HoverLabel = Settings.HoverLabel;
        LayoutStyle = Settings.LayoutStyle;
        TagSortOrderIndex = Settings.TagSortOrderIndex;
        if (Settings.RememberLastSession)
        {
            GroupByMode = Settings.GroupByMode;
            KindFilterIndex = Settings.KindFilterIndex;
            SortDescending = Settings.SortDescending;
            SortOrderIndex = Settings.SortOrderIndex;
        }
        else
        {
            GroupByMode = 0;
            KindFilterIndex = 0;
            SortDescending = false;
            SortOrderIndex = 0;
        }

        _watcher.FilesChanged += OnExternalFilesChanged;
    }

    public async Task InitializeAsync()
    {
        ReloadRootsFromDatabase();
        RestoreLastNavigationState();
        RefreshAllViews();

        if (RootFolders.Count > 0)
        {
            await RescanAllAsync();
        }
    }

    private void RestoreLastNavigationState()
    {
        ActiveTags.Clear();
        ActiveFolderPath = null;
        ActiveRatingFilter = null;

        if (!Settings.RememberLastSession)
        {
            ViewMode = LibraryViewMode.AllMedia;
            return;
        }

        var savedMode = (LibraryViewMode)Math.Clamp(Settings.LastViewMode, 0, 4);
        switch (savedMode)
        {
            case LibraryViewMode.Untagged:
                ViewMode = LibraryViewMode.Untagged;
                break;

            case LibraryViewMode.Tags:
                var savedTags = (Settings.LastSelectedTags ?? string.Empty)
                    .Split('\u001F', StringSplitOptions.RemoveEmptyEntries);
                var existingTagNames = _database.GetAllTagSummaries()
                    .Select(summary => summary.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var validSavedTags = savedTags
                    .Where(tag => existingTagNames.Contains(tag))
                    .ToList();
                if (validSavedTags.Count > 0)
                {
                    foreach (var tag in validSavedTags) ActiveTags.Add(tag);
                    ViewMode = LibraryViewMode.Tags;
                }
                else
                {
                    ViewMode = LibraryViewMode.AllMedia;
                }
                break;

            case LibraryViewMode.Folder:
                if (!string.IsNullOrWhiteSpace(Settings.LastSelectedFolderPath) &&
                    Directory.Exists(Settings.LastSelectedFolderPath) &&
                    IsPathWithinAnyRoot(Settings.LastSelectedFolderPath))
                {
                    ActiveFolderPath = Settings.LastSelectedFolderPath;
                    ViewMode = LibraryViewMode.Folder;
                }
                else
                {
                    ViewMode = LibraryViewMode.AllMedia;
                }
                break;

            case LibraryViewMode.Rating:
                if (Settings.LastSelectedRating.HasValue)
                {
                    ActiveRatingFilter = Settings.LastSelectedRating.Value;
                    ViewMode = LibraryViewMode.Rating;
                }
                else
                {
                    ViewMode = LibraryViewMode.AllMedia;
                }
                break;

            default:
                ViewMode = LibraryViewMode.AllMedia;
                break;
        }
    }

    private void PersistNavigationState()
    {
        if (Settings is null || _database is null) return;
        Settings.LastViewMode = (int)ViewMode;
        Settings.LastSelectedTags = string.Join('\u001F', ActiveTags);
        Settings.LastSelectedFolderPath = ActiveFolderPath;
        Settings.LastSelectedRating = ActiveRatingFilter;
        Settings.KindFilterIndex = KindFilterIndex;
        _database.SaveSettings(Settings);
    }

    public void SelectAllMedia()
    {
        ActiveTags.Clear();
        ActiveFolderPath = null;
        ActiveRatingFilter = null;
        ViewMode = LibraryViewMode.AllMedia;
        PersistNavigationState();
        RefreshMediaGrid();
    }

    public void SelectUntagged()
    {
        ActiveTags.Clear();
        ActiveFolderPath = null;
        ActiveRatingFilter = null;
        ViewMode = LibraryViewMode.Untagged;
        PersistNavigationState();
        RefreshMediaGrid();
    }

    public void SelectSingleTag(string tagName)
    {
        ActiveFolderPath = null;
        ActiveRatingFilter = null;
        ActiveTags.Clear();
        ActiveTags.Add(tagName);
        ViewMode = LibraryViewMode.Tags;
        PersistNavigationState();
        UpdateSidebarSelectionHighlights();
        RefreshMediaGrid();
    }

    public void ToggleTagFilter(string tagName)
    {
        ActiveFolderPath = null;
        ActiveRatingFilter = null;
        var existing = ActiveTags.FirstOrDefault(tag => tag.Equals(tagName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            ActiveTags.Remove(existing);
            if (ActiveTags.Count == 0)
            {
                ViewMode = LibraryViewMode.AllMedia;
            }
        }
        else
        {
            ActiveTags.Add(tagName);
            ViewMode = LibraryViewMode.Tags;
        }
        PersistNavigationState();
        UpdateSidebarSelectionHighlights();
        RefreshMediaGrid();
    }

    public void RemoveActiveTagFilter(string tagName)
    {
        var existing = ActiveTags.FirstOrDefault(tag => tag.Equals(tagName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            ActiveTags.Remove(existing);
            if (ActiveTags.Count == 0)
            {
                ViewMode = LibraryViewMode.AllMedia;
            }
            PersistNavigationState();
            UpdateSidebarSelectionHighlights();
            RefreshMediaGrid();
        }
    }

    public void SelectFolder(string folderPath)
    {
        ActiveTags.Clear();
        ActiveRatingFilter = null;
        ActiveFolderPath = folderPath;
        ViewMode = LibraryViewMode.Folder;
        PersistNavigationState();
        UpdateSidebarSelectionHighlights();
        RefreshMediaGrid();
    }

    public void SelectRating(int rating)
    {
        ActiveTags.Clear();
        ActiveFolderPath = null;
        ActiveRatingFilter = rating;
        ViewMode = LibraryViewMode.Rating;
        PersistNavigationState();
        UpdateSidebarSelectionHighlights();
        RefreshMediaGrid();
    }

    public IReadOnlyList<string> AllTagNames => _allTags.Select(t => t.Name).ToList();

    public RootFolder RegisterRootFolder(string folderPath)
    {
        var root = _database.AddRootFolder(folderPath);
        ReloadRootsFromDatabase();
        RefreshAllViews();
        StatusMessage = $"Added '{root.DisplayName}' — scanning…";
        return root;
    }

    public Task ScanRootFolderAsync(RootFolder root) => ScanSingleRootAsync(root);

    public async Task AddRootFolderAsync(string folderPath)
    {
        var root = RegisterRootFolder(folderPath);
        await ScanSingleRootAsync(root);
    }

    public void RemoveRootFolder(RootFolder root)
    {
        _database.RemoveRootFolder(root.Id);
        ReloadRootsFromDatabase();
        RefreshAllViews();
        StatusMessage = $"Removed folder '{root.DisplayName}' from library";
    }

    public async Task RescanAllAsync()
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;

        IsScanning = true;
        ScanStatusText = "Scanning folders…";
        try
        {
            var progress = new Progress<ScanProgress>(report =>
            {
                ScanStatusText = report.TotalFilesDiscovered > 0
                    ? $"Scanning {report.CurrentFolder}: {report.FilesProcessed:N0} / {report.TotalFilesDiscovered:N0}"
                    : $"Scanning {report.CurrentFolder}…";
            });

            await _scanner.ScanAllRootsAsync(progress, token);
            ReloadRootsFromDatabase();
            RefreshAllViews();
            StatusMessage = $"Library up to date ({TotalMediaCount:N0} items, {_allTags.Count:N0} tags)";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Scan cancelled";
        }
        finally
        {
            IsScanning = false;
            ScanStatusText = string.Empty;
        }
    }

    private async Task ScanSingleRootAsync(RootFolder root)
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        IsScanning = true;
        ScanStatusText = $"Scanning {root.DisplayName}…";
        try
        {
            var progress = new Progress<ScanProgress>(report =>
            {
                ScanStatusText = $"Scanning {report.CurrentFolder}: {report.FilesProcessed:N0} / {report.TotalFilesDiscovered:N0}";
            });

            await _scanner.ScanRootAsync(root, progress, _scanCts.Token);
            ReloadRootsFromDatabase();
            RefreshAllViews();
            StatusMessage = $"Scanned '{root.DisplayName}' ({TotalMediaCount:N0} total items)";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Scan cancelled";
        }
        finally
        {
            IsScanning = false;
            ScanStatusText = string.Empty;
        }
    }

    public void UpdateSelection(IReadOnlyList<MediaItemViewModel> selected)
    {
        var nextSet = selected.ToHashSet();
        foreach (var previousItem in SelectedMediaItems)
        {
            if (!nextSet.Contains(previousItem)) previousItem.IsSelected = false;
        }
        foreach (var nextItem in selected)
        {
            nextItem.IsSelected = true;
        }

        SelectedMediaItems.Clear();
        SelectedMediaItems.AddRange(selected);

        SelectedCount = SelectedMediaItems.Count;
        HasSelection = SelectedCount > 0;
        IsSingleSelection = SelectedCount == 1;
        PrimarySelectedItem = SelectedCount > 0 ? SelectedMediaItems[0] : null;
        long totalBytes = 0;
        foreach (var selectedItem in SelectedMediaItems)
        {
            totalBytes += selectedItem.Model.FileSizeBytes;
        }
        SelectedTotalSizeText = FormatCombinedFileSize(totalBytes);
        SelectedSummaryHeaderText = $"{SelectedCount:N0} items selected  •  {SelectedTotalSizeText}";

        if (SelectedCount == 0)
        {
            InspectorRatingValue = -1;
        }
        else
        {
            int firstRating = SelectedMediaItems[0].Rating;
            bool allSame = SelectedMediaItems.All(item => item.Rating == firstRating);
            InspectorRatingValue = allSame && firstRating > 0 ? firstRating : -1;
        }

        RebuildInspectorTags();
        RefreshMiscMetadata();
    }

    private void RefreshMiscMetadata()
    {
        if (!IsSingleSelection || PrimarySelectedItem is null)
        {
            MiscTitle = string.Empty;
            MiscSubject = string.Empty;
            MiscComments = string.Empty;
            HasAnyMiscMetadata = false;
            return;
        }

        try
        {
            var meta = _metadataService.ReadMetadata(PrimarySelectedItem.FilePath, PrimarySelectedItem.IsCloudOnly);
            MiscTitle = meta.Title ?? string.Empty;
            MiscSubject = meta.Subject ?? string.Empty;
            MiscComments = meta.Comments ?? string.Empty;
            HasAnyMiscMetadata = HasMiscTitle || HasMiscSubject || HasMiscComments;
        }
        catch
        {
            MiscTitle = string.Empty;
            MiscSubject = string.Empty;
            MiscComments = string.Empty;
            HasAnyMiscMetadata = false;
        }
    }

    public IReadOnlyList<string> GetTagSuggestions(string query)
    {
        var trimmed = query.Trim();
        var existingOnAll = SelectedCount > 0
            ? InspectorTags.Where(chip => !chip.IsPartial).Select(chip => chip.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return _allTags
            .Select(tag => tag.Name)
            .Where(name => !existingOnAll.Contains(name))
            .Where(name => trimmed.Length == 0 || name.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            .Take(12)
            .ToList();
    }

    public async Task AddTagToSelectionAsync(string tagName)
    {
        if (SelectedMediaItems.Count == 0 || string.IsNullOrWhiteSpace(tagName)) return;

        IsWriting = true;
        try
        {
            var models = SelectedMediaItems.Select(item => item.Model).ToList();
            var result = await _editService.AddTagAsync(models, tagName);
            ApplyPostEditRefresh(result, $"Saved: added '{tagName.Trim()}' ({result.SucceededCount} file{(result.SucceededCount == 1 ? "" : "s")})");
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task RemoveTagFromSelectionAsync(string tagName)
    {
        if (SelectedMediaItems.Count == 0 || string.IsNullOrWhiteSpace(tagName)) return;

        IsWriting = true;
        try
        {
            var models = SelectedMediaItems.Select(item => item.Model).ToList();
            var result = await _editService.RemoveTagAsync(models, tagName);
            ApplyPostEditRefresh(result, $"Saved: removed '{tagName.Trim()}' ({result.SucceededCount} file{(result.SucceededCount == 1 ? "" : "s")})");
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task ApplyTagDiffToItemsAsync(
        IReadOnlyList<MediaItemViewModel> targets,
        IReadOnlyList<string> tagsToAdd,
        IReadOnlyList<string> tagsToRemove)
    {
        if (targets.Count == 0) return;

        IsWriting = true;
        try
        {
            var models = targets.Select(item => item.Model).ToList();
            var result = await _editService.ApplyTagDiffAsync(models, tagsToAdd, tagsToRemove);
            ApplyPostEditRefresh(result, $"Saved tag changes ({result.SucceededCount} file{(result.SucceededCount == 1 ? "" : "s")})");
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task SetRatingOnItemsAsync(IReadOnlyList<MediaItemViewModel> targets, int stars)
    {
        if (targets.Count == 0) return;

        IsWriting = true;
        try
        {
            var models = targets.Select(item => item.Model).ToList();
            var result = await _editService.SetRatingAsync(models, stars);
            var label = stars == 0 ? "cleared rating" : $"set {stars}★";
            ApplyPostEditRefresh(result, $"Saved: {label} ({result.SucceededCount} file{(result.SucceededCount == 1 ? "" : "s")})");
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task RenameTagGloballyAsync(string oldTag, string newTag)
    {
        if (string.IsNullOrWhiteSpace(oldTag) || string.IsNullOrWhiteSpace(newTag)) return;

        IsWriting = true;
        try
        {
            var result = await _editService.RenameTagGloballyAsync(oldTag, newTag);
            bool activeTagRenamed = false;
            for (int index = 0; index < ActiveTags.Count; index++)
            {
                if (ActiveTags[index].Equals(oldTag, StringComparison.OrdinalIgnoreCase))
                {
                    ActiveTags[index] = newTag.Trim();
                    activeTagRenamed = true;
                }
            }
            if (activeTagRenamed)
            {
                PersistNavigationState();
            }
            ApplyPostEditRefresh(result, $"Renamed '{oldTag}' → '{newTag.Trim()}' across {result.SucceededCount} files");
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task DeleteTagGloballyAsync(string tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName)) return;

        IsWriting = true;
        try
        {
            var result = await _editService.DeleteTagGloballyAsync(tagName);
            RemoveActiveTagFilter(tagName);
            ApplyPostEditRefresh(result, $"Deleted '{tagName}' from {result.SucceededCount} files");
        }
        finally
        {
            IsWriting = false;
        }
    }

    public void RenameFile(MediaItemViewModel item, string newFileName)
    {
        try
        {
            var newPath = _fileOperations.RenameFile(item.FilePath, newFileName);
            RefreshAllViews();
            var renamedVm = MediaItems.FirstOrDefault(m => m.FilePath.Equals(newPath, StringComparison.OrdinalIgnoreCase));
            UpdateSelection(renamedVm is not null ? new[] { renamedVm } : Array.Empty<MediaItemViewModel>());
            StatusMessage = $"Renamed to '{Path.GetFileName(newPath)}'";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Rename failed: {ex.Message}";
        }
    }

    public void DeleteFilesToRecycleBin(IReadOnlyList<MediaItemViewModel> targets)
    {
        if (targets.Count == 0) return;

        try
        {
            var paths = targets.Select(t => t.FilePath).ToList();
            int deleted = _fileOperations.DeleteToRecycleBin(paths);
            if (IsLightboxOpen) CloseLightbox();
            RefreshAllViews();
            UpdateSelection([]);
            StatusMessage = $"Moved {deleted} file{(deleted == 1 ? "" : "s")} to Recycle Bin";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Delete failed: {ex.Message}";
        }
    }

    public async Task UndoAsync()
    {
        if (!_editService.CanUndo || IsWriting) return;

        IsWriting = true;
        try
        {
            var label = _editService.NextUndoDescription ?? "last change";
            var result = await _editService.UndoAsync();
            ApplyPostEditRefresh(result, $"Undid: {label}");
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task RedoAsync()
    {
        if (!_editService.CanRedo || IsWriting) return;

        IsWriting = true;
        try
        {
            var label = _editService.NextRedoDescription ?? "change";
            var result = await _editService.RedoAsync();
            ApplyPostEditRefresh(result, $"Redid: {label}");
        }
        finally
        {
            IsWriting = false;
        }
    }

    public IReadOnlyList<MediaItemViewModel> GetActiveDisplayOrder()
    {
        if (!IsGrouped) return MediaItems;
        var expandedItems = GroupedMediaItems
            .Where(group => group.IsExpanded)
            .SelectMany(group => group.Items)
            .ToList();
        return expandedItems.Count > 0 ? expandedItems : MediaItems;
    }

    public IReadOnlyList<MediaItemViewModel> OrderInActiveDisplayOrder(IReadOnlyList<MediaItemViewModel> items)
    {
        if (items.Count <= 1) return items;
        var targetSet = new HashSet<MediaItemViewModel>(items);
        var ordered = new List<MediaItemViewModel>(items.Count);
        foreach (var visible in GetActiveDisplayOrder())
        {
            if (targetSet.Remove(visible))
            {
                ordered.Add(visible);
                if (targetSet.Count == 0) break;
            }
        }
        foreach (var remaining in targetSet)
        {
            ordered.Add(remaining);
        }
        return ordered;
    }

    public void OpenLightbox(MediaItemViewModel item, IReadOnlyList<MediaItemViewModel>? scopeItems = null)
    {
        _lightboxScopedItems = scopeItems is { Count: > 1 } ? OrderInActiveDisplayOrder(scopeItems) : null;
        var list = _lightboxScopedItems ?? GetActiveDisplayOrder();
        int index = -1;
        for (int idx = 0; idx < list.Count; idx++)
        {
            if (ReferenceEquals(list[idx], item) ||
                list[idx].FilePath.Equals(item.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                index = idx;
                break;
            }
        }
        if (index < 0) return;

        _lightboxIndex = index;
        LightboxItem = list[index];
        LightboxCounterText = _lightboxScopedItems is not null
            ? $"{index + 1:N0} / {list.Count:N0} selected"
            : $"{index + 1:N0} / {list.Count:N0}";
        IsLightboxOpen = true;
    }

    public void StepLightbox(int delta)
    {
        var list = _lightboxScopedItems ?? GetActiveDisplayOrder();
        if (!IsLightboxOpen || list.Count == 0) return;
        int next = (_lightboxIndex + delta + list.Count) % list.Count;
        _lightboxIndex = next;
        LightboxItem = list[next];
        LightboxCounterText = _lightboxScopedItems is not null
            ? $"{next + 1:N0} / {list.Count:N0} selected"
            : $"{next + 1:N0} / {list.Count:N0}";
    }

    public void CloseLightbox()
    {
        IsLightboxOpen = false;
        LightboxItem = null;
        _lightboxIndex = -1;
        _lightboxScopedItems = null;
    }

    public void PersistCurrentSettings()
    {
        _database.SaveSettings(Settings);
    }

    public void SaveSettings(AppSettings updated)
    {
        bool subfolderModeChanged = Settings.IncludeSubfoldersInFolderView != updated.IncludeSubfoldersInFolderView;
        Settings = updated;
        _database.SaveSettings(updated);
        ApplyLayoutAppearanceSettings(
            updated.LayoutStyle,
            updated.ThumbnailScaling,
            updated.CardPrimaryLabel,
            updated.CardSecondaryLabel,
            updated.HoverLabel);
        _watcher.UpdateRoots(RootFolders, updated.WatchFoldersForChanges);
        if (subfolderModeChanged)
        {
            RebuildFolderTree();
            if (ViewMode == LibraryViewMode.Folder)
            {
                OnPropertyChanged(nameof(ContextFilterBannerText));
                RefreshMediaGrid();
            }
        }
        StatusMessage = "Settings saved";
    }

    private void ApplyPostEditRefresh(TagWriteResult result, string successText)
    {
        // 1. Update sidebar counts & summaries without rebuilding MediaItems (prevents full-grid flash)
        var (total, untagged) = _database.GetLibraryCounts();
        TotalMediaCount = total;
        UntaggedCount = untagged;

        _allTags = _database.GetAllTagSummaries();
        ApplySidebarTagFilter();
        SyncRatingSummaries();

        // 2. Patch affected MediaItemViewModels in-place so loaded thumbnails stay untouched
        var byPath = MediaItems.ToDictionary(item => item.FilePath, StringComparer.OrdinalIgnoreCase);

        if (result.AppliedTags is { Count: > 0 })
        {
            foreach (var change in result.AppliedTags)
            {
                if (byPath.TryGetValue(change.FilePath, out var vm))
                {
                    vm.Model.Tags = change.NewTags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
                    vm.NotifyMetadataChanged();
                }
            }
        }

        if (result.AppliedRatings is { Count: > 0 })
        {
            foreach (var change in result.AppliedRatings)
            {
                if (byPath.TryGetValue(change.FilePath, out var vm))
                {
                    vm.Model.Rating = change.NewRating;
                    vm.NotifyMetadataChanged();
                }
            }
        }

        // 3. Remove only items that no longer match the active filter (e.g., Untagged or specific Tag/Rating)
        var toRemove = MediaItems.Where(item => !MatchesCurrentFilter(item)).ToList();
        if (toRemove.Count > 0)
        {
            foreach (var item in toRemove)
            {
                MediaItems.Remove(item);
                SelectedMediaItems.Remove(item);
            }
            if (IsGrouped)
            {
                RebuildGroupedMedia();
            }
        }

        // 4. Refresh inspector state without clearing grid selection
        UpdateSelection(SelectedMediaItems.ToList());
        UpdateUndoRedoState();

        if (result.Failures.Count > 0)
        {
            StatusMessage = $"{successText} — {result.Failures.Count} failed: {result.Failures[0].Error}";
        }
        else if (result.SucceededCount > 0)
        {
            StatusMessage = $"{successText} (Ctrl+Z to Undo)";
        }
    }

    private bool MatchesCurrentFilter(MediaItemViewModel item)
    {
        return ViewMode switch
        {
            LibraryViewMode.Untagged => item.Model.Tags.Count == 0,
            LibraryViewMode.Tags => ActiveTags.All(tag => item.Model.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)),
            LibraryViewMode.Rating => !ActiveRatingFilter.HasValue || item.Model.Rating == ActiveRatingFilter.Value,
            _ => true
        };
    }

    private void UpdateUndoRedoState()
    {
        CanUndo = _editService.CanUndo;
        CanRedo = _editService.CanRedo;
        UndoTooltip = _editService.NextUndoDescription is { } undoDesc ? $"Undo: {undoDesc} (Ctrl+Z)" : "Undo (Ctrl+Z)";
        RedoTooltip = _editService.NextRedoDescription is { } redoDesc ? $"Redo: {redoDesc} (Ctrl+Y)" : "Redo (Ctrl+Y)";
    }

    private void ReloadRootsFromDatabase()
    {
        RootFolders.Clear();
        foreach (var root in _database.GetRootFolders())
        {
            RootFolders.Add(root);
        }
        HasRoots = RootFolders.Count > 0;
        _watcher.UpdateRoots(RootFolders, Settings.WatchFoldersForChanges);
    }

    public void RefreshAllViews()
    {
        var (total, untagged) = _database.GetLibraryCounts();
        TotalMediaCount = total;
        UntaggedCount = untagged;

        _allTags = _database.GetAllTagSummaries();
        ApplySidebarTagFilter();
        SyncRatingSummaries();

        RebuildFolderTree();
        RefreshMediaGrid();
    }

    private void SyncRatingSummaries()
    {
        var latest = _database.GetRatingSummaries();
        if (RatingSummaries.Count == latest.Count)
        {
            for (int index = 0; index < latest.Count; index++)
            {
                RatingSummaries[index].FileCount = latest[index].FileCount;
            }
            UpdateSidebarSelectionHighlights();
            return;
        }

        RatingSummaries.Clear();
        foreach (var rating in latest)
        {
            RatingSummaries.Add(new RatingSummaryViewModel(rating.Rating, rating.Label, rating.FileCount));
        }
        UpdateSidebarSelectionHighlights();
    }

    public void RefreshSelectionThemeBindings()
    {
        OnPropertyChanged(nameof(IsAllMediaSelected));
        OnPropertyChanged(nameof(IsUntaggedSelected));

        foreach (var tagVm in FilteredTags)
        {
            bool wasSelected = tagVm.IsSelected;
            tagVm.IsSelected = !wasSelected;
            tagVm.IsSelected = wasSelected;
        }

        foreach (var ratingVm in RatingSummaries)
        {
            bool wasSelected = ratingVm.IsSelected;
            ratingVm.IsSelected = !wasSelected;
            ratingVm.IsSelected = wasSelected;
        }
    }

    private void UpdateSidebarSelectionHighlights()
    {
        var activeTagSet = ViewMode == LibraryViewMode.Tags
            ? new HashSet<string>(ActiveTags, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var tagVm in FilteredTags)
        {
            tagVm.IsSelected = activeTagSet.Contains(tagVm.Name);
        }

        foreach (var ratingVm in RatingSummaries)
        {
            ratingVm.IsSelected = ViewMode == LibraryViewMode.Rating && ActiveRatingFilter == ratingVm.Rating;
        }
    }

    private void RebuildFolderTree()
    {
        FolderTreeRoots.Clear();
        var allFilePaths = _database.GetAllFilePaths();
        var directCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var filePath in allFilePaths)
        {
            var dir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(dir)) continue;
            var normalizedDir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            directCounts[normalizedDir] = directCounts.TryGetValue(normalizedDir, out var existing) ? existing + 1 : 1;
        }

        var distinctDirs = directCounts.Keys
            .OrderBy(dir => dir, StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool includeSubfolders = Settings.IncludeSubfoldersInFolderView;

        foreach (var root in RootFolders)
        {
            var rootPath = root.FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var rootNode = new FolderTreeNode
            {
                Name = root.DisplayName,
                FullPath = rootPath
            };

            var nodeMap = new Dictionary<string, FolderTreeNode>(StringComparer.OrdinalIgnoreCase)
            {
                [rootPath] = rootNode
            };

            var prefix = rootPath + Path.DirectorySeparatorChar;
            foreach (var dir in distinctDirs)
            {
                if (!dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

                var relative = dir[prefix.Length..];
                var segments = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
                var currentPath = rootPath;
                var parentNode = rootNode;

                foreach (var segment in segments)
                {
                    currentPath = Path.Combine(currentPath, segment);
                    if (!nodeMap.TryGetValue(currentPath, out var childNode))
                    {
                        childNode = new FolderTreeNode
                        {
                            Name = segment,
                            FullPath = currentPath
                        };
                        nodeMap[currentPath] = childNode;
                        parentNode.Children.Add(childNode);
                    }
                    parentNode = childNode;
                }
            }

            AssignFolderCounts(rootNode, directCounts, includeSubfolders);
            FolderTreeRoots.Add(rootNode);
        }

        FolderTreeRebuilt?.Invoke();
    }

    private bool IsPathWithinAnyRoot(string folderPath)
    {
        var normalized = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var root in RootFolders)
        {
            var rootNormalized = root.FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (normalized.Equals(rootNormalized, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(rootNormalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static int AssignFolderCounts(FolderTreeNode node, Dictionary<string, int> directCounts, bool includeSubfolders)
    {
        int direct = directCounts.TryGetValue(node.FullPath, out var count) ? count : 0;
        int subtreeChildren = 0;
        foreach (var child in node.Children)
        {
            subtreeChildren += AssignFolderCounts(child, directCounts, includeSubfolders);
        }

        int total = direct + subtreeChildren;
        node.FileCount = includeSubfolders ? total : direct;
        return total;
    }

    private void ApplySidebarTagFilter()
    {
        var query = TagSearchQuery.Trim();
        IEnumerable<TagSummary> filtered = _allTags
            .Where(tag => query.Length == 0 || tag.Name.Contains(query, StringComparison.OrdinalIgnoreCase));

        filtered = TagSortOrderIndex == 1
            ? filtered.OrderBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase)
            : filtered.OrderByDescending(tag => tag.FileCount).ThenBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase);

        var desired = filtered.ToList();
        var desiredMap = desired.ToDictionary(tag => tag.Name, StringComparer.OrdinalIgnoreCase);

        // Remove tags no longer present
        for (int index = FilteredTags.Count - 1; index >= 0; index--)
        {
            if (!desiredMap.ContainsKey(FilteredTags[index].Name))
            {
                FilteredTags.RemoveAt(index);
            }
        }

        // Update existing counts in-place and insert/move only when needed (prevents sidebar flash)
        var existingByName = FilteredTags.ToDictionary(vm => vm.Name, StringComparer.OrdinalIgnoreCase);
        for (int targetIndex = 0; targetIndex < desired.Count; targetIndex++)
        {
            var summary = desired[targetIndex];
            if (existingByName.TryGetValue(summary.Name, out var existingVm))
            {
                existingVm.FileCount = summary.FileCount;
                int currentIndex = FilteredTags.IndexOf(existingVm);
                if (currentIndex != targetIndex && currentIndex >= 0)
                {
                    FilteredTags.Move(currentIndex, targetIndex);
                }
            }
            else
            {
                FilteredTags.Insert(targetIndex, new TagSummaryViewModel(summary.Name, summary.FileCount));
            }
        }

        UpdateSidebarSelectionHighlights();
    }

    private void RefreshMediaGrid()
    {
        MediaKind? kind = KindFilterIndex switch
        {
            1 => MediaKind.Photo,
            2 => MediaKind.Video,
            _ => null
        };

        var sortField = (MediaSortField)Math.Clamp(SortOrderIndex, 0, 5);
        var items = _database.QueryMedia(
            requiredTags: ViewMode == LibraryViewMode.Tags ? ActiveTags : null,
            untaggedOnly: ViewMode == LibraryViewMode.Untagged,
            ratingFilter: ViewMode == LibraryViewMode.Rating ? ActiveRatingFilter : null,
            folderFilter: ViewMode == LibraryViewMode.Folder ? ActiveFolderPath : null,
            includeSubfolders: Settings.IncludeSubfoldersInFolderView,
            searchQuery: MediaSearchQuery,
            kindFilter: kind,
            sortField: sortField,
            sortDescending: SortDescending);

        MediaItems.Clear();
        foreach (var model in items)
        {
            var vm = new MediaItemViewModel(model, _thumbnailService, TileSizing);
            vm.UpdateSortValue(sortField);
            MediaItems.Add(vm);
        }

        RebuildGroupedMedia();
    }

    private void RebuildGroupedMedia()
    {
        GroupedMediaItems.Clear();
        if (!IsGrouped) return;

        switch (GroupByMode)
        {
            case 1: // Dimension (4K desktop scale with XL / L / M / S badges)
            {
                var groups = MediaItems
                    .GroupBy(GetDimensionBucket)
                    .OrderBy(group => group.Key.Order);

                foreach (var group in groups)
                {
                    GroupedMediaItems.Add(new MediaGroup(group.Key.Label, group.Key.Label, string.Empty, TileSizing, group, group.Key.Badge));
                }
                break;
            }
            case 2: // Format (file extension, e.g. JPG, PNG, WEBP, HEIC, MP4, MOV)
            {
                var groups = MediaItems
                    .GroupBy(GetFormatBucket)
                    .OrderBy(group => group.Key.Label, StringComparer.OrdinalIgnoreCase);

                foreach (var group in groups)
                {
                    GroupedMediaItems.Add(new MediaGroup(group.Key.Label, group.Key.Label, string.Empty, TileSizing, group, group.Key.Badge));
                }
                break;
            }
            case 3: // Orientation (distinct Landscape / Portrait / Square / Unknown icons)
            {
                var groups = MediaItems
                    .GroupBy(GetOrientationBucket)
                    .OrderBy(group => group.Key.Order);

                foreach (var group in groups)
                {
                    GroupedMediaItems.Add(new MediaGroup(group.Key.Label, group.Key.Label, group.Key.Glyph, TileSizing, group));
                }
                break;
            }
            case 4: // Path (relative to root)
            {
                bool multipleRoots = RootFolders.Count > 1;
                var orderedRoots = RootFolders
                    .OrderByDescending(root => root.FolderPath.Length)
                    .ToList();

                var groups = MediaItems
                    .GroupBy(item => item.FolderPath, StringComparer.OrdinalIgnoreCase)
                    .Select(group => (
                        FullPath: group.Key,
                        DisplayPath: FormatRelativeGroupPath(group.Key, orderedRoots, multipleRoots),
                        Items: group))
                    .OrderBy(entry => entry.DisplayPath, StringComparer.OrdinalIgnoreCase);

                foreach (var entry in groups)
                {
                    GroupedMediaItems.Add(new MediaGroup(entry.FullPath, entry.DisplayPath, "\uE8B7", TileSizing, entry.Items));
                }
                break;
            }
            case 5: // Stars (5★ down to 1★, then Unrated)
            {
                var groups = MediaItems
                    .GroupBy(item => item.Model.Rating)
                    .OrderByDescending(group => group.Key == 0 ? -1 : group.Key);

                foreach (var group in groups)
                {
                    string label = group.Key > 0
                        ? new string('★', group.Key) + new string('☆', 5 - group.Key)
                        : "Unrated";
                    GroupedMediaItems.Add(new MediaGroup(label, label, "\uE734", TileSizing, group));
                }
                break;
            }
            case 6: // Tag (files with multiple tags appear under each tag; untagged at bottom)
            {
                var byTag = new Dictionary<string, List<MediaItemViewModel>>(StringComparer.OrdinalIgnoreCase);
                var untagged = new List<MediaItemViewModel>();

                foreach (var item in MediaItems)
                {
                    if (item.Model.Tags.Count == 0)
                    {
                        untagged.Add(item);
                    }
                    else
                    {
                        foreach (var tag in item.Model.Tags)
                        {
                            if (!byTag.TryGetValue(tag, out var list))
                            {
                                list = new List<MediaItemViewModel>();
                                byTag[tag] = list;
                            }
                            list.Add(item);
                        }
                    }
                }

                foreach (var pair in byTag.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                {
                    GroupedMediaItems.Add(new MediaGroup(pair.Key, pair.Key, "\uE8EC", TileSizing, pair.Value));
                }

                if (untagged.Count > 0)
                {
                    GroupedMediaItems.Add(new MediaGroup("Untagged", "Untagged", "\uE8EC", TileSizing, untagged));
                }
                break;
            }
        }
    }

    private static (string Label, string Badge) GetFormatBucket(MediaItemViewModel item)
    {
        var ext = item.Model.Extension.TrimStart('.').ToUpperInvariant();
        return ext switch
        {
            "JPG" or "JPEG" => ("JPEG Image", "JPG"),
            "PNG" => ("PNG Image", "PNG"),
            "WEBP" => ("WebP Image", "WEBP"),
            "HEIC" or "HEIF" => ("HEIC Image", "HEIC"),
            "AVIF" => ("AVIF Image", "AVIF"),
            "TIFF" or "TIF" => ("TIFF Image", "TIFF"),
            "BMP" => ("Bitmap Image", "BMP"),
            "GIF" => ("GIF Image", "GIF"),
            "MP4" => ("MP4 Video", "MP4"),
            "MOV" => ("QuickTime Video", "MOV"),
            "M4V" => ("M4V Video", "M4V"),
            "" => ("Other", "?"),
            _ => ($"{ext} File", ext.Length <= 4 ? ext : ext[..4])
        };
    }

    private static (int Order, string Label, string Glyph) GetOrientationBucket(MediaItemViewModel item)
    {
        int w = item.Model.Width;
        int h = item.Model.Height;
        if (w <= 0 || h <= 0) return (3, "Unknown", "\uE897");
        if (w > h) return (0, "Landscape", "\uE7F4");
        if (h > w) return (1, "Portrait", "\uE8EA");
        return (2, "Square", "\uE739");
    }

    private static (int Order, string Label, string Badge) GetDimensionBucket(MediaItemViewModel item)
    {
        int longEdge = Math.Max(item.Model.Width, item.Model.Height);
        if (longEdge <= 0) return (4, "Unknown", "?");
        if (longEdge > 4096) return (0, "> 4K", "XL");
        if (longEdge > 2560) return (1, "4K / UHD", "L");
        if (longEdge > 1280) return (2, "HD – QHD", "M");
        return (3, "≤ 720p", "S");
    }

    private static string FormatRelativeGroupPath(string folderPath, IReadOnlyList<RootFolder> roots, bool includeRootName)
    {
        var normalizedFolder = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var root in roots)
        {
            var normalizedRoot = root.FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (normalizedFolder.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return root.DisplayName;
            }

            var prefix = normalizedRoot + Path.DirectorySeparatorChar;
            if (normalizedFolder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var relative = normalizedFolder[prefix.Length..];
                return includeRootName ? Path.Combine(root.DisplayName, relative) : relative;
            }
        }

        return folderPath;
    }

    private void RebuildInspectorTags()
    {
        InspectorTags.Clear();
        if (SelectedMediaItems.Count == 0) return;

        var counts = new Dictionary<string, (string DisplayName, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in SelectedMediaItems)
        {
            foreach (var tag in item.Model.Tags)
            {
                if (counts.TryGetValue(tag, out var existing))
                {
                    counts[tag] = (existing.DisplayName, existing.Count + 1);
                }
                else
                {
                    counts[tag] = (tag, 1);
                }
            }
        }

        foreach (var entry in counts.Values.OrderByDescending(v => v.Count).ThenBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            InspectorTags.Add(new InspectorTagChip(entry.DisplayName, entry.Count, SelectedMediaItems.Count));
        }
    }

    private void OnExternalFilesChanged(IReadOnlyDictionary<string, long> changedFiles)
    {
        foreach (var pair in changedFiles)
        {
            try
            {
                _scanner.ScanSingleFile(pair.Value, pair.Key);
            }
            catch
            {
                // Skip locked files during external writes
            }
        }

        _dispatcher.TryEnqueue(() =>
        {
            RefreshAllViews();
            StatusMessage = $"Synced {changedFiles.Count} external file change{(changedFiles.Count == 1 ? "" : "s")}";
        });
    }

    private static string FormatCombinedFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    public void Dispose()
    {
        _scanCts?.Cancel();
        _watcher.Dispose();
        _database.Dispose();
    }
}
