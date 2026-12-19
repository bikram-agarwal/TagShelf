using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using TagShelf.App.Resources;
using TagShelf.App.Shell;
using TagShelf.Core.Diagnostics;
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

public enum FilterChipKind
{
    Folder,
    ExcludedFolder,
    Untagged,
    Tag,
    ExcludedTag,
    Rating
}

public sealed record ActiveFilterChip(FilterChipKind Kind, string Key, string Label, string Glyph)
{
    public bool IsExcluded => Kind is FilterChipKind.ExcludedTag or FilterChipKind.ExcludedFolder;
}

/// <summary>What a batch rename did: how many files were renamed, and which ones could not be, with the reason.</summary>
public sealed record RenameResult(int RenamedCount, IReadOnlyList<(string FileName, string Error)> Failures);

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

    // Typing in the search box restarts this timer; the grid is rebuilt (a database query plus a new view-model per file)
    // only once typing pauses, not on every keystroke.
    private const int SearchDebounceMilliseconds = 250;
    private readonly DispatcherQueueTimer _searchDebounceTimer;

    // Ctrl+wheel zoom changes the size dozens of times a second; each step only updates the in-memory settings and the
    // write to the database waits until the wheel stops.
    private const int SettingsSaveDebounceMilliseconds = 500;
    private readonly DispatcherQueueTimer _settingsSaveTimer;

    // While the constructor applies the saved sort / group / filter settings, each assignment would rebuild the whole
    // grid from the database. The one real build happens in InitializeAsync.
    private bool _gridRefreshSuspended = true;
    private int _lightboxIndex = -1;
    private IReadOnlyList<MediaItemViewModel>? _lightboxScopedItems;
    public bool IsLightboxScoped => _lightboxScopedItems is not null;

    public event Action? FolderTreeRebuilt;

    /// <summary>The item the inspector is previewing was replaced or changed under it (a grid rebuild created new item
    /// objects, or an edit made an online-only file local), so the page must re-read the preview and its selection anchor.</summary>
    public event Action? InspectorPreviewInvalidated;

    /// <summary>Fired right before a metadata write, rename, delete, or undo/redo so the view can close and dispose
    /// any active MediaPlayerElement file handle that would otherwise lock the target video on disk.</summary>
    public event Action? FileHandlesReleaseRequested;

    /// <summary>A rebuild of the same view created new item objects while the plain card grid (which keeps its own selection
    /// and loses it when its items are replaced) was showing, so the page must select these items in it again.</summary>
    public event Action<IReadOnlyList<MediaItemViewModel>>? CardGridSelectionRestoreRequested;

    /// <summary>Raised right before, and right after, a refresh that keeps the user where they are (delete, rename, rescan,
    /// external change) replaces the grid's items. The plain card grid jumps back to the top when its items are replaced, so
    /// the page notes its scroll position on the first and puts it back on the second.</summary>
    public event Action? MediaItemsRebuilding;
    public event Action? MediaItemsRebuilt;

    /// <summary>Raised when an edit or refresh removes the current lightbox item from the active view and the viewer
    /// auto-advances to the next remaining item, so the page loads the new media.</summary>
    public event Action? LightboxItemAutoAdvanced;

    /// <summary>Raised when an edit or refresh leaves no items remaining for an open lightbox, so the page closes the overlay.</summary>
    public event Action? LightboxCloseRequested;

    /// <summary>Raised when an edit or refresh removes the selected item(s) from the active view in the main window
    /// and selection auto-advances to the next remaining item, so the page syncs the active grid and inspector preview.</summary>
    public event Action<MediaItemViewModel>? SelectionAutoAdvanced;

    public ObservableCollection<RootFolder> RootFolders { get; } = [];
    public ObservableCollection<TagSummaryViewModel> FilteredTags { get; } = [];
    public ObservableCollection<RatingSummaryViewModel> RatingSummaries { get; } = [];
    public ObservableCollection<FolderTreeNode> FolderTreeRoots { get; } = [];
    public ObservableCollection<string> ActiveTags { get; } = [];
    public ObservableCollection<string> ExcludedTags { get; } = [];
    public ObservableCollection<string> ActiveFolderPaths { get; } = [];
    public ObservableCollection<string> ExcludedFolderPaths { get; } = [];
    public ObservableCollection<ActiveFilterChip> ActiveFilterChips { get; } = [];
    public bool HasActiveFilterChips => ActiveFilterChips.Count > 0;
    public bool HasMultipleFilterChips => ActiveFilterChips.Count > 1;
    public bool ShowFilteredResultCount =>
        HasMultipleFilterChips ||
        (HasActiveFilterChips && (KindFilterIndex != 0 || !string.IsNullOrWhiteSpace(MediaSearchQuery)));
    public string FilteredResultCountText =>
        $"{MediaItems.Count:N0} {(MediaItems.Count == 1 ? Strings.WordFileSingular : Strings.WordFilePlural)}";
    public ObservableCollection<MediaItemViewModel> MediaItems { get; } = [];
    public ObservableCollection<MediaGroup> GroupedMediaItems { get; } = [];
    public ObservableCollection<InspectorTagChip> InspectorTags { get; } = [];
    public List<MediaItemViewModel> SelectedMediaItems { get; } = [];
    public TileSizing TileSizing { get; } = new();

    public AppSettings Settings { get => field; set => SetProperty(ref field, value); }
    public int TotalMediaCount { get => field; set => SetProperty(ref field, value); }
    public int UntaggedCount { get => field; set => SetProperty(ref field, value); }
    public int FileIssuesCount
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(ShowFileIssuesShortcut));
            }
        }
    }
    public bool ShowFileIssuesShortcut => FileIssuesCount > 0 || IsFileIssuesFilterActive;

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

    public bool IsUntaggedFilterActive
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsAllMediaSelected));
                OnPropertyChanged(nameof(IsUntaggedSelected));
            }
        }
    }

    public bool IsFileIssuesFilterActive
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsAllMediaSelected));
                OnPropertyChanged(nameof(IsFileIssuesSelected));
                OnPropertyChanged(nameof(ShowFileIssuesShortcut));
            }
        }
    }

    public bool IsAllMediaSelected =>
        !IsUntaggedFilterActive &&
        !IsFileIssuesFilterActive &&
        ActiveTags.Count == 0 &&
        ExcludedTags.Count == 0 &&
        ActiveFolderPaths.Count == 0 &&
        ExcludedFolderPaths.Count == 0 &&
        !ActiveRatingFilter.HasValue;

    public bool IsUntaggedSelected => IsUntaggedFilterActive;
    public bool IsFileIssuesSelected => IsFileIssuesFilterActive;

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

    public string TagSortLabel => TagSortOrderIndex == 0 ? Strings.TagSortCount : Strings.TagSortAlpha;

    public void ToggleTagSortOrder() => TagSortOrderIndex = TagSortOrderIndex == 0 ? 1 : 0;

    public string TagSearchQuery
    {
        get => field;
        set { if (SetProperty(ref field, value)) ApplySidebarTagFilter(); }
    }

    public string MediaSearchQuery
    {
        get => field;
        set
        {
            if (!SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(ShowFilteredResultCount));
            if (_gridRefreshSuspended) return;

            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        }
    }

    /// <summary>Applies a search that is still waiting out its pause right now (Enter in the box, or anything that needs the grid to match the query).</summary>
    public void ApplyPendingSearch()
    {
        if (!_searchDebounceTimer.IsRunning) return;
        _searchDebounceTimer.Stop();
        RefreshMediaGrid();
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
                OnPropertyChanged(nameof(ShowFilteredResultCount));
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
    public string SortDirectionTooltip => SortDescending ? Strings.TooltipSortDescending : Strings.TooltipSortAscending;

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
                OnPropertyChanged(nameof(ShowSectionDotRail));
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
    public bool IsFlatGridVisible => (HasRoots || IsTemporaryView) && !IsGrouped;
    public bool IsFlatUniformGridVisible => (HasRoots || IsTemporaryView) && !IsGrouped && !IsGeometryLayout;
    public bool IsFlatGeometryGridVisible => (HasRoots || IsTemporaryView) && !IsGrouped && IsGeometryLayout;
    public bool IsGroupedGridVisible => (HasRoots || IsTemporaryView) && IsGrouped;
    public bool ShowSectionDotRail => IsGroupedGridVisible && GroupedMediaItems.Count >= 2;
    public bool HasGroupedMediaItems => GroupedMediaItems.Count > 0;
    public bool AnyGroupExpanded => GroupedMediaItems.Any(group => group.IsExpanded);
    public string ToggleAllGroupsGlyph => AnyGroupExpanded ? "\uF165" : "\uECCD";
    public string ToggleAllGroupsTooltip => AnyGroupExpanded ? Strings.TooltipCollapseAllGroups : Strings.TooltipExpandAllGroups;

    public string LayoutStyleGlyph => LayoutStyle switch
    {
        1 => "\uE80A", // Tile (grid)
        2 => "\uF0E2", // Justified (horizontal rows)
        3 => "\uE8A9", // Masonry (columns)
        _ => "\uE8FD"  // Card
    };

    public string LayoutStyleTooltip => LayoutStyle switch
    {
        1 => Strings.LayoutTooltipTile,
        2 => Strings.LayoutTooltipJustified,
        3 => Strings.LayoutTooltipMasonry,
        _ => Strings.LayoutTooltipCard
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
        ScheduleSettingsSave();
    }

    public string? ActiveFolderPath => ActiveFolderPaths.Count == 1 ? ActiveFolderPaths[0] : null;

    private void ClearFolderFilters()
    {
        ActiveFolderPaths.Clear();
        ExcludedFolderPaths.Clear();
    }

    private void NotifyFolderFilterPropertiesChanged()
    {
        OnPropertyChanged(nameof(ActiveFolderPath));
        OnPropertyChanged(nameof(HasContextFilterBanner));
        OnPropertyChanged(nameof(ContextFilterBannerText));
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
            Strings.Format(Strings.BannerFolderFormat, ActiveFolderPath) + (Settings.IncludeSubfoldersInFolderView ? Strings.BannerIncludingSubfoldersSuffix : string.Empty),
        LibraryViewMode.Rating when ActiveRatingFilter.HasValue =>
            ActiveRatingFilter.Value == 0 ? Strings.BannerRatingUnrated : Strings.Format(Strings.BannerRatingStarsFormat, new string('★', ActiveRatingFilter.Value)),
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
    // Raises PropertyChanged even when the text is the same as before: the status toast is driven by that notification, so
    // doing the same thing twice ("Copied file path", "Moved 1 file to Recycle Bin") has to show the toast twice.
    public string StatusMessage { get => field; set { field = value; OnPropertyChanged(); } }

    public bool HasRoots
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(ShowWelcomeEmptyState));
                OnPropertyChanged(nameof(IsFlatGridVisible));
                OnPropertyChanged(nameof(IsFlatUniformGridVisible));
                OnPropertyChanged(nameof(IsFlatGeometryGridVisible));
                OnPropertyChanged(nameof(IsGroupedGridVisible));
                OnPropertyChanged(nameof(ShowSectionDotRail));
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
    public bool IsMultiSelection { get => field; set => SetProperty(ref field, value); }
    public int SelectionVersion { get; private set; }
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
    public MediaItemViewModel? LightboxItem
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                NotifyLightboxToolbarState();
            }
        }
    }
    public string LightboxCounterText { get => field; set => SetProperty(ref field, value); }
    public string LightboxTagsButtonLabel => LightboxItem is { TagCount: > 0 } item
        ? Strings.Format(Strings.LightboxTagsCountFormat, item.TagCount)
        : Strings.SidebarTags;
    public string LightboxRatingButtonLabel => LightboxItem is { Rating: > 0 } item
        ? $"{item.Rating}"
        : Strings.InspectorRating;
    public string LightboxRatingGlyph => LightboxItem is { Rating: > 0 } ? "\uE735" : "\uE734";
    public double LightboxRatingValue => LightboxItem is { Rating: > 0 } item ? item.Rating : -1;
    public ObservableCollection<string> LightboxAssignedTags { get; } = [];
    public bool IsLightboxExpandedLayout => Settings.LightboxViewerLayout == 1;
    public bool IsLightboxCompactLayout => Settings.LightboxViewerLayout == 0;

    public void NotifyLightboxLayoutChanged()
    {
        OnPropertyChanged(nameof(IsLightboxExpandedLayout));
        OnPropertyChanged(nameof(IsLightboxCompactLayout));
    }

    public void NotifyLightboxToolbarState()
    {
        OnPropertyChanged(nameof(LightboxTagsButtonLabel));
        OnPropertyChanged(nameof(LightboxRatingButtonLabel));
        OnPropertyChanged(nameof(LightboxRatingGlyph));
        OnPropertyChanged(nameof(LightboxRatingValue));

        var desired = LightboxItem?.Model.Tags
            .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];

        for (int index = LightboxAssignedTags.Count - 1; index >= 0; index--)
        {
            if (!desired.Contains(LightboxAssignedTags[index], StringComparer.OrdinalIgnoreCase))
            {
                LightboxAssignedTags.RemoveAt(index);
            }
        }

        for (int targetIndex = 0; targetIndex < desired.Count; targetIndex++)
        {
            string tag = desired[targetIndex];
            int currentIndex = -1;
            for (int searchIndex = 0; searchIndex < LightboxAssignedTags.Count; searchIndex++)
            {
                if (string.Equals(LightboxAssignedTags[searchIndex], tag, StringComparison.OrdinalIgnoreCase))
                {
                    currentIndex = searchIndex;
                    break;
                }
            }

            if (currentIndex < 0)
            {
                LightboxAssignedTags.Insert(targetIndex, tag);
            }
            else if (currentIndex != targetIndex)
            {
                LightboxAssignedTags.Move(currentIndex, targetIndex);
            }
        }
    }

    public MainViewModel(DispatcherQueue dispatcher, TemporaryWindowSession? temporarySession = null)
    {
        _dispatcher = dispatcher;
        _temporarySession = temporarySession;

        _searchDebounceTimer = dispatcher.CreateTimer();
        _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(SearchDebounceMilliseconds);
        _searchDebounceTimer.IsRepeating = false;
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            RefreshMediaGrid();
        };

        _settingsSaveTimer = dispatcher.CreateTimer();
        _settingsSaveTimer.Interval = TimeSpan.FromMilliseconds(SettingsSaveDebounceMilliseconds);
        _settingsSaveTimer.IsRepeating = false;
        _settingsSaveTimer.Tick += (_, _) => FlushPendingSettingsSave();

        if (temporarySession is not null)
        {
            _tempDatabasePath = TemporaryWindowSession.CreateTempDatabasePath();
            _database = new LibraryDatabase(_tempDatabasePath);
            var seededSettings = TemporaryWindowSession.LoadSettingsSnapshotFromMainLibrary();
            _database.SaveSettings(seededSettings);
            Settings = _database.LoadSettings();
            DiagnosticLog.Info("App", $"Temporary session database initialized at '{_tempDatabasePath}'.");
        }
        else
        {
            var dataDir = AppPaths.GetDataDirectory();
            _database = new LibraryDatabase(Path.Combine(dataDir, "library.db"));
            Settings = _database.LoadSettings();
            DiagnosticLog.VerboseEnabled = Settings.VerboseLogging;
            DiagnosticLog.Info("App", $"Settings loaded (VerboseLogging={Settings.VerboseLogging}, WatchFolders={Settings.WatchFoldersForChanges}, RememberSession={Settings.RememberLastSession}).");
        }

        var windowsMetadata = new WindowsPropertyMetadataService();
        var exifToolMetadata = new ExifToolMetadataService(() => Settings.CustomExifToolPath);
        _metadataService = new CompositeMetadataService(windowsMetadata, exifToolMetadata, writeModeProvider: () => Settings.MetadataWriteMode);
        _scanner = new LibraryScanner(_database, _metadataService);
        _watcher = new LibraryWatcher();
        _editService = new TagEditService(_database, _metadataService, () => Settings.PreserveDateModified, _watcher);
        _fileOperations = new FileOperationsService(_database, _watcher);
        _thumbnailService = new ShellThumbnailService();

        ViewMode = LibraryViewMode.AllMedia;
        TagSearchQuery = string.Empty;
        MediaSearchQuery = string.Empty;
        ScanStatusText = string.Empty;
        StatusMessage = Strings.CommonReady;
        UndoTooltip = Strings.TooltipUndo;
        RedoTooltip = Strings.TooltipRedo;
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

        MediaItems.CollectionChanged += (_, _) =>
        {
            if (!_suppressFilteredCountNotify) OnPropertyChanged(nameof(FilteredResultCountText));
        };
        GroupedMediaItems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ShowSectionDotRail));
            NotifyGroupExpansionStateChanged();
        };
        _watcher.ChangesDetected += OnExternalChangesDetected;
        _gridRefreshSuspended = false;
    }

    public async Task InitializeAsync(bool skipBackgroundRescan = false)
    {
        if (IsTemporaryView)
        {
            await InitializeTemporarySessionAsync();
            return;
        }

        ReloadRootsFromDatabase();
        RestoreLastNavigationState();

        // The first (and, if the scan finds nothing new, only) build of the grid.
        RefreshAllViews();

        if (!skipBackgroundRescan && RootFolders.Count > 0)
        {
            await RescanAllAsync();
        }
    }

    private void RestoreLastNavigationState()
    {
        IsUntaggedFilterActive = false;
        ActiveTags.Clear();
        ExcludedTags.Clear();
        ClearFolderFilters();
        ActiveRatingFilter = null;

        if (!Settings.RememberLastSession)
        {
            _pendingRestoredCollapsedGroups = null;
            SyncViewModeAndChips();
            return;
        }

        _pendingRestoredCollapsedGroups = !string.IsNullOrEmpty(Settings.LastCollapsedGroups)
            ? new HashSet<string>(
                Settings.LastCollapsedGroups.Split('\u001F', StringSplitOptions.RemoveEmptyEntries),
                StringComparer.OrdinalIgnoreCase)
            : null;

        var savedMode = (LibraryViewMode)Math.Clamp(Settings.LastViewMode, 0, 4);

        var savedFolderPaths = (Settings.LastSelectedFolderPaths ?? string.Empty)
            .Split('\u001F', StringSplitOptions.RemoveEmptyEntries);
        if (savedFolderPaths.Length > 0)
        {
            foreach (var rawPath in savedFolderPaths)
            {
                if (Directory.Exists(rawPath) && IsPathWithinAnyRoot(rawPath))
                {
                    var trimmed = PathNormalizer.TrimFolder(rawPath);
                    if (!ActiveFolderPaths.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    {
                        ActiveFolderPaths.Add(trimmed);
                    }
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(Settings.LastSelectedFolderPath) &&
            Directory.Exists(Settings.LastSelectedFolderPath) &&
            IsPathWithinAnyRoot(Settings.LastSelectedFolderPath))
        {
            ActiveFolderPaths.Add(PathNormalizer.TrimFolder(Settings.LastSelectedFolderPath));
        }

        var savedExcludedFolders = (Settings.LastExcludedFolderPaths ?? string.Empty)
            .Split('\u001F', StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawExcluded in savedExcludedFolders)
        {
            if (Directory.Exists(rawExcluded) && IsPathWithinAnyRoot(rawExcluded))
            {
                var trimmed = PathNormalizer.TrimFolder(rawExcluded);
                if (!ActiveFolderPaths.Contains(trimmed, StringComparer.OrdinalIgnoreCase) &&
                    !ExcludedFolderPaths.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    ExcludedFolderPaths.Add(trimmed);
                }
            }
        }

        if (savedMode == LibraryViewMode.Untagged)
        {
            IsUntaggedFilterActive = true;
        }
        else
        {
            var savedTags = (Settings.LastSelectedTags ?? string.Empty)
                .Split('\u001F', StringSplitOptions.RemoveEmptyEntries);
            var savedExcludedTags = (Settings.LastExcludedTags ?? string.Empty)
                .Split('\u001F', StringSplitOptions.RemoveEmptyEntries);
            if (savedTags.Length > 0 || savedExcludedTags.Length > 0)
            {
                var existingTagNames = _database.GetAllTagSummaries()
                    .Select(summary => summary.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var tag in savedTags.Where(tag => existingTagNames.Contains(tag)))
                {
                    ActiveTags.Add(tag);
                }
                foreach (var tag in savedExcludedTags.Where(tag => existingTagNames.Contains(tag) && !ActiveTags.Contains(tag, StringComparer.OrdinalIgnoreCase)))
                {
                    ExcludedTags.Add(tag);
                }
            }
        }

        if (Settings.LastSelectedRating.HasValue)
        {
            ActiveRatingFilter = Settings.LastSelectedRating.Value;
        }

        SyncViewModeAndChips();
    }

    private void SyncViewModeAndChips()
    {
        if (IsUntaggedFilterActive) ViewMode = LibraryViewMode.Untagged;
        else if (ActiveTags.Count > 0 || ExcludedTags.Count > 0) ViewMode = LibraryViewMode.Tags;
        else if (ActiveFolderPaths.Count > 0 || ExcludedFolderPaths.Count > 0) ViewMode = LibraryViewMode.Folder;
        else if (ActiveRatingFilter.HasValue) ViewMode = LibraryViewMode.Rating;
        else ViewMode = LibraryViewMode.AllMedia;

        ActiveFilterChips.Clear();
        foreach (var folderPath in ActiveFolderPaths)
        {
            string folderLabel = Path.GetFileName(folderPath);
            if (string.IsNullOrWhiteSpace(folderLabel)) folderLabel = folderPath;
            ActiveFilterChips.Add(new ActiveFilterChip(FilterChipKind.Folder, folderPath, folderLabel, "\uE8B7"));
        }
        foreach (var excludedFolder in ExcludedFolderPaths)
        {
            string folderLabel = Path.GetFileName(excludedFolder);
            if (string.IsNullOrWhiteSpace(folderLabel)) folderLabel = excludedFolder;
            ActiveFilterChips.Add(new ActiveFilterChip(FilterChipKind.ExcludedFolder, excludedFolder, folderLabel, "\uE8B7"));
        }
        if (IsUntaggedFilterActive)
        {
            ActiveFilterChips.Add(new ActiveFilterChip(FilterChipKind.Untagged, "untagged", Strings.SidebarUntagged, "\uE8EC"));
        }
        foreach (var tag in ActiveTags)
        {
            ActiveFilterChips.Add(new ActiveFilterChip(FilterChipKind.Tag, tag, tag, "\uE8EC"));
        }
        foreach (var tag in ExcludedTags)
        {
            ActiveFilterChips.Add(new ActiveFilterChip(FilterChipKind.ExcludedTag, tag, tag, "\uE8EC"));
        }
        if (ActiveRatingFilter.HasValue)
        {
            string ratingLabel = ActiveRatingFilter.Value == 0 ? Strings.SidebarUnrated : $"{ActiveRatingFilter.Value}★";
            ActiveFilterChips.Add(new ActiveFilterChip(FilterChipKind.Rating, ActiveRatingFilter.Value.ToString(), ratingLabel, "\uE734"));
        }

        OnPropertyChanged(nameof(IsAllMediaSelected));
        OnPropertyChanged(nameof(IsUntaggedSelected));
        NotifyFolderFilterPropertiesChanged();
        OnPropertyChanged(nameof(HasActiveFilterChips));
        OnPropertyChanged(nameof(HasMultipleFilterChips));
        OnPropertyChanged(nameof(ShowFilteredResultCount));
        OnPropertyChanged(nameof(FilteredResultCountText));
    }

    private void PersistNavigationState()
    {
        if (Settings is null || _database is null) return;
        Settings.LastViewMode = (int)ViewMode;
        Settings.LastSelectedTags = string.Join('\u001F', ActiveTags);
        Settings.LastExcludedTags = string.Join('\u001F', ExcludedTags);
        Settings.LastSelectedFolderPath = ActiveFolderPath;
        Settings.LastSelectedFolderPaths = string.Join('\u001F', ActiveFolderPaths);
        Settings.LastExcludedFolderPaths = string.Join('\u001F', ExcludedFolderPaths);
        Settings.LastSelectedRating = ActiveRatingFilter;
        Settings.KindFilterIndex = KindFilterIndex;
        _database.SaveSettings(Settings);
    }

    private void ApplyFilterNavigationChange()
    {
        SyncViewModeAndChips();
        PersistNavigationState();
        UpdateSidebarSelectionHighlights();
        RefreshMediaGrid(keepView: false);
    }

    public void SelectAllMedia()
    {
        IsUntaggedFilterActive = false;
        IsFileIssuesFilterActive = false;
        ActiveTags.Clear();
        ExcludedTags.Clear();
        ClearFolderFilters();
        ActiveRatingFilter = null;
        ApplyFilterNavigationChange();
    }

    public void SelectFileIssues()
    {
        IsUntaggedFilterActive = false;
        ActiveTags.Clear();
        ExcludedTags.Clear();
        ClearFolderFilters();
        ActiveRatingFilter = null;
        IsFileIssuesFilterActive = true;
        ApplyFilterNavigationChange();
    }

    public void SelectUntagged(bool combine = false)
    {
        if (combine)
        {
            IsUntaggedFilterActive = !IsUntaggedFilterActive;
            if (IsUntaggedFilterActive)
            {
                ActiveTags.Clear();
                ExcludedTags.Clear();
            }
        }
        else
        {
            IsFileIssuesFilterActive = false;
            ActiveTags.Clear();
            ExcludedTags.Clear();
            ClearFolderFilters();
            ActiveRatingFilter = null;
            IsUntaggedFilterActive = true;
        }
        ApplyFilterNavigationChange();
    }

    public void SelectSingleTag(string tagName)
    {
        IsUntaggedFilterActive = false;
        IsFileIssuesFilterActive = false;
        ClearFolderFilters();
        ActiveRatingFilter = null;
        ActiveTags.Clear();
        ExcludedTags.Clear();
        ActiveTags.Add(tagName);
        ApplyFilterNavigationChange();
    }

    public void ToggleTagFilter(string tagName)
    {
        var excluded = ExcludedTags.FirstOrDefault(tag => tag.Equals(tagName, StringComparison.OrdinalIgnoreCase));
        if (excluded is not null)
        {
            ExcludedTags.Remove(excluded);
        }

        var existing = ActiveTags.FirstOrDefault(tag => tag.Equals(tagName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            ActiveTags.Remove(existing);
        }
        else
        {
            IsUntaggedFilterActive = false;
            ActiveTags.Add(tagName);
        }
        ApplyFilterNavigationChange();
    }

    public void ExcludeTagFromFilter(string tagName)
    {
        var included = ActiveTags.FirstOrDefault(tag => tag.Equals(tagName, StringComparison.OrdinalIgnoreCase));
        if (included is not null)
        {
            ActiveTags.Remove(included);
        }
        if (!ExcludedTags.Contains(tagName, StringComparer.OrdinalIgnoreCase))
        {
            ExcludedTags.Add(tagName);
        }
        IsUntaggedFilterActive = false;
        ApplyFilterNavigationChange();
    }

    public void ToggleExcludeTagFilter(string tagName)
    {
        var excluded = ExcludedTags.FirstOrDefault(tag => tag.Equals(tagName, StringComparison.OrdinalIgnoreCase));
        if (excluded is not null)
        {
            ExcludedTags.Remove(excluded);
            ApplyFilterNavigationChange();
            return;
        }
        ExcludeTagFromFilter(tagName);
    }

    public void RemoveActiveTagFilter(string tagName)
    {
        var existing = ActiveTags.FirstOrDefault(tag => tag.Equals(tagName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            ActiveTags.Remove(existing);
            ApplyFilterNavigationChange();
        }
    }

    public void RemoveFilterChip(ActiveFilterChip chip)
    {
        switch (chip.Kind)
        {
            case FilterChipKind.Folder:
                var existingFolder = ActiveFolderPaths.FirstOrDefault(path => path.Equals(chip.Key, StringComparison.OrdinalIgnoreCase));
                if (existingFolder is not null) ActiveFolderPaths.Remove(existingFolder);
                break;
            case FilterChipKind.ExcludedFolder:
                var excludedFolder = ExcludedFolderPaths.FirstOrDefault(path => path.Equals(chip.Key, StringComparison.OrdinalIgnoreCase));
                if (excludedFolder is not null) ExcludedFolderPaths.Remove(excludedFolder);
                break;
            case FilterChipKind.Untagged:
                IsUntaggedFilterActive = false;
                break;
            case FilterChipKind.Tag:
                var existing = ActiveTags.FirstOrDefault(tag => tag.Equals(chip.Key, StringComparison.OrdinalIgnoreCase));
                if (existing is not null) ActiveTags.Remove(existing);
                break;
            case FilterChipKind.ExcludedTag:
                var excludedMatch = ExcludedTags.FirstOrDefault(tag => tag.Equals(chip.Key, StringComparison.OrdinalIgnoreCase));
                if (excludedMatch is not null) ExcludedTags.Remove(excludedMatch);
                break;
            case FilterChipKind.Rating:
                ActiveRatingFilter = null;
                break;
        }
        ApplyFilterNavigationChange();
    }

    public bool IsPathExcludedByAncestor(string folderPath)
    {
        if (ExcludedFolderPaths.Count == 0) return false;
        string trimmedPath = PathNormalizer.TrimFolder(folderPath);
        foreach (var excluded in ExcludedFolderPaths)
        {
            string excludedPrefix = PathNormalizer.AsPrefix(excluded);
            if (trimmedPath.StartsWith(excludedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public void SelectFolder(string folderPath, bool combine = false)
    {
        string trimmedPath = PathNormalizer.TrimFolder(folderPath);
        if (combine)
        {
            // Subfolders of an excluded parent are already excluded as a subtree; block Ctrl+Click on them.
            if (IsPathExcludedByAncestor(trimmedPath))
            {
                return;
            }

            var excluded = ExcludedFolderPaths.FirstOrDefault(path => path.Equals(trimmedPath, StringComparison.OrdinalIgnoreCase));
            if (excluded is not null)
            {
                ExcludedFolderPaths.Remove(excluded);
            }

            var existing = ActiveFolderPaths.FirstOrDefault(path => path.Equals(trimmedPath, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                ActiveFolderPaths.Remove(existing);
            }
            else
            {
                ActiveFolderPaths.Add(trimmedPath);
            }
        }
        else
        {
            bool wasOnlySelected = ActiveFolderPaths.Count == 1
                && ActiveFolderPaths[0].Equals(trimmedPath, StringComparison.OrdinalIgnoreCase)
                && ExcludedFolderPaths.Count == 0
                && ActiveTags.Count == 0
                && ExcludedTags.Count == 0
                && !ActiveRatingFilter.HasValue
                && !IsUntaggedFilterActive;

            IsUntaggedFilterActive = false;
            IsFileIssuesFilterActive = false;
            ActiveTags.Clear();
            ExcludedTags.Clear();
            ActiveRatingFilter = null;
            ClearFolderFilters();
            if (!wasOnlySelected)
            {
                ActiveFolderPaths.Add(trimmedPath);
            }
        }
        ApplyFilterNavigationChange();
    }

    public void ExcludeFolderFromFilter(string folderPath)
    {
        string trimmedPath = PathNormalizer.TrimFolder(folderPath);
        if (IsPathExcludedByAncestor(trimmedPath))
        {
            return;
        }

        string subtreePrefix = PathNormalizer.AsPrefix(trimmedPath);
        for (int index = ActiveFolderPaths.Count - 1; index >= 0; index--)
        {
            var activePath = ActiveFolderPaths[index];
            if (activePath.Equals(trimmedPath, StringComparison.OrdinalIgnoreCase) ||
                activePath.StartsWith(subtreePrefix, StringComparison.OrdinalIgnoreCase))
            {
                ActiveFolderPaths.RemoveAt(index);
            }
        }
        for (int index = ExcludedFolderPaths.Count - 1; index >= 0; index--)
        {
            if (ExcludedFolderPaths[index].StartsWith(subtreePrefix, StringComparison.OrdinalIgnoreCase))
            {
                ExcludedFolderPaths.RemoveAt(index);
            }
        }

        if (!ExcludedFolderPaths.Contains(trimmedPath, StringComparer.OrdinalIgnoreCase))
        {
            ExcludedFolderPaths.Add(trimmedPath);
        }
        ApplyFilterNavigationChange();
    }

    public void ToggleExcludeFolderFilter(string folderPath)
    {
        string trimmedPath = PathNormalizer.TrimFolder(folderPath);
        var excluded = ExcludedFolderPaths.FirstOrDefault(path => path.Equals(trimmedPath, StringComparison.OrdinalIgnoreCase));
        if (excluded is not null)
        {
            ExcludedFolderPaths.Remove(excluded);
            ApplyFilterNavigationChange();
            return;
        }
        ExcludeFolderFromFilter(trimmedPath);
    }

    public RootFolder? FindRootFolderByPath(string folderPath)
    {
        string trimmedPath = PathNormalizer.TrimFolder(folderPath);
        return RootFolders.FirstOrDefault(root =>
            PathNormalizer.TrimFolder(root.FolderPath).Equals(trimmedPath, StringComparison.OrdinalIgnoreCase));
    }

    public void SelectRating(int rating, bool combine = false)
    {
        if (combine)
        {
            ActiveRatingFilter = ActiveRatingFilter == rating ? null : rating;
        }
        else
        {
            IsUntaggedFilterActive = false;
            ActiveTags.Clear();
            ExcludedTags.Clear();
            ClearFolderFilters();
            ActiveRatingFilter = rating;
        }
        ApplyFilterNavigationChange();
    }

    public IReadOnlyList<string> AllTagNames => _allTags.Select(t => t.Name).ToList();

    public RootFolder RegisterRootFolder(string folderPath)
    {
        var root = _database.AddRootFolder(folderPath);
        ReloadRootsFromDatabase();
        RefreshAllViews();
        StatusMessage = Strings.Format(Strings.StatusFolderAddedScanningFormat, root.DisplayName);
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
        StatusMessage = Strings.Format(Strings.StatusFolderRemovedFormat, root.DisplayName);
    }

    /// <summary>
    /// Starts a scan session: whatever scan is running is told to stop, and the new one becomes "the current scan". Only
    /// the current scan may touch <see cref="IsScanning"/>, the progress text and the status line — a scan that was
    /// replaced finishes later (it only notices the cancellation at its next check) and must not switch the indicators off
    /// while its replacement is still running.
    /// </summary>
    private CancellationTokenSource BeginScan(string statusText)
    {
        var session = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _scanCts, session);
        previous?.Cancel();

        IsScanning = true;
        ScanStatusText = statusText;
        return session;
    }

    private bool IsCurrentScan(CancellationTokenSource session) => ReferenceEquals(Volatile.Read(ref _scanCts), session);

    private void EndScan(CancellationTokenSource session)
    {
        if (!IsCurrentScan(session)) return;
        IsScanning = false;
        ScanStatusText = string.Empty;
    }

    public async Task RescanAllAsync(bool forceRefresh = false)
    {
        if (IsTemporaryFilesView && _temporarySession?.FilePaths is { Count: > 0 })
        {
            if (forceRefresh) _thumbnailService.ClearCache();
            var existingPaths = MediaItems.Count > 0
                ? MediaItems.Select(item => item.FilePath).ToList()
                : _temporarySession.FilePaths;
            await LoadTemporaryFilesIntoSessionDbAsync(existingPaths);
            return;
        }

        var session = BeginScan(Strings.StatusScanningFolders);
        try
        {
            if (forceRefresh)
            {
                _thumbnailService.ClearCache();
            }

            var progress = new Progress<ScanProgress>(report =>
            {
                if (!IsCurrentScan(session)) return;
                ScanStatusText = report.TotalFilesDiscovered > 0
                    ? Strings.Format(Strings.StatusScanningFolderProgressFormat, report.CurrentFolder, report.FilesProcessed, report.TotalFilesDiscovered)
                    : Strings.Format(Strings.StatusScanningFolderFormat, report.CurrentFolder);
            });

            var result = await _scanner.ScanAllRootsAsync(progress, session.Token, forceFullScan: forceRefresh);
            if (!IsCurrentScan(session)) return;

            ReloadRootsFromDatabase();
            // A background startup scan that found everything as it was doesn't need to rebuild the grid,
            // but an explicit user-triggered rescan always refreshes the UI and thumbnails.
            if (forceRefresh || result.IndexChanged) RefreshAllViews();
            StatusMessage = Strings.Format(Strings.StatusLibraryUpToDateFormat, TotalMediaCount, _allTags.Count);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentScan(session)) StatusMessage = Strings.StatusScanCancelled;
        }
        catch (Exception ex)
        {
            // Callers are async-void event handlers; anything thrown here would end the app.
            if (IsCurrentScan(session)) StatusMessage = Strings.Format(Strings.StatusScanFailedFormat, ex.Message);
        }
        finally
        {
            EndScan(session);
        }
    }

    /// <summary>
    /// Header-only pass over every indexed local file. Online-only placeholders are left alone so they are not downloaded.
    /// </summary>
    public async Task ScanFileIssuesAsync()
    {
        var session = BeginScan(Strings.StatusScanningFileIssues);
        try
        {
            var records = _database.GetFileIssueRecords();
            var localRecords = records.Where(record => !record.IsCloudOnly).ToList();
            int skippedCloudCount = records.Count - localRecords.Count;
            int totalLocal = localRecords.Count;
            int processed = 0;
            int filesWithIssues = 0;
            var changes = new List<FileIssueRecord>();
            var changesGate = new object();

            await Task.Run(() =>
            {
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                    CancellationToken = session.Token
                };

                Parallel.ForEach(localRecords, options, record =>
                {
                    var (issue, detail) = MediaFileHealthService.Inspect(record.FilePath, isCloudOnly: false);
                    bool unchanged = record.Issue == issue && string.Equals(record.Detail, detail, StringComparison.Ordinal);
                    if (!unchanged)
                    {
                        lock (changesGate)
                        {
                            changes.Add(new FileIssueRecord(record.FilePath, false, issue, detail));
                        }
                    }

                    if (issue != MediaFileIssue.None)
                    {
                        Interlocked.Increment(ref filesWithIssues);
                    }

                    int seen = Interlocked.Increment(ref processed);
                    if (seen % 200 == 0 || seen == totalLocal)
                    {
                        int snapshot = seen;
                        _dispatcher.TryEnqueue(() =>
                        {
                            if (!IsCurrentScan(session)) return;
                            ScanStatusText = Strings.Format(Strings.StatusScanningFileIssuesProgressFormat, snapshot, totalLocal);
                        });
                    }
                });
            }, session.Token);

            if (!IsCurrentScan(session)) return;

            if (changes.Count > 0)
            {
                _database.UpdateFileIssues(changes);
                RefreshAllViews();
            }

            StatusMessage = skippedCloudCount > 0
                ? Strings.Format(Strings.StatusFileIssueScanDoneSkippedFormat, totalLocal, filesWithIssues, skippedCloudCount)
                : Strings.Format(Strings.StatusFileIssueScanDoneFormat, totalLocal, filesWithIssues);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentScan(session)) StatusMessage = Strings.StatusScanCancelled;
        }
        catch (Exception ex)
        {
            if (IsCurrentScan(session)) StatusMessage = Strings.Format(Strings.StatusScanFailedFormat, ex.Message);
        }
        finally
        {
            EndScan(session);
        }
    }

    private async Task ScanSingleRootAsync(RootFolder root)
    {
        var session = BeginScan(Strings.Format(Strings.StatusScanningFolderFormat, root.DisplayName));
        try
        {
            var progress = new Progress<ScanProgress>(report =>
            {
                if (!IsCurrentScan(session)) return;
                ScanStatusText = Strings.Format(Strings.StatusScanningFolderProgressFormat, report.CurrentFolder, report.FilesProcessed, report.TotalFilesDiscovered);
            });

            await _scanner.ScanRootAsync(root, progress, session.Token);
            if (!IsCurrentScan(session)) return;

            ReloadRootsFromDatabase();
            RefreshAllViews();

            // The folder may have been removed from the library while it was being scanned.
            StatusMessage = RootFolders.Any(existing => existing.Id == root.Id)
                ? Strings.Format(Strings.StatusScannedFolderFormat, root.DisplayName, TotalMediaCount)
                : Strings.Format(Strings.StatusFolderRemovedFormat, root.DisplayName);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentScan(session)) StatusMessage = Strings.StatusScanCancelled;
        }
        catch (Exception ex)
        {
            // Callers are async-void event handlers; anything thrown here would end the app.
            if (IsCurrentScan(session)) StatusMessage = Strings.Format(Strings.StatusScanFailedFormat, ex.Message);
        }
        finally
        {
            EndScan(session);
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
        SelectionVersion++;
        HasSelection = SelectedCount > 0;
        IsSingleSelection = SelectedCount == 1;
        IsMultiSelection = SelectedCount > 1;
        PrimarySelectedItem = SelectedCount > 0 ? SelectedMediaItems[0] : null;
        long totalBytes = 0;
        foreach (var selectedItem in SelectedMediaItems)
        {
            totalBytes += selectedItem.Model.FileSizeBytes;
        }
        SelectedTotalSizeText = FormatCombinedFileSize(totalBytes);
        SelectedSummaryHeaderText = Strings.Format(Strings.InspectorSelectedSummaryFormat, SelectedCount, SelectedTotalSizeText);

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

    public void RefreshInspectorTagsAndRating()
    {
        if (SelectedMediaItems.Count == 0)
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
    }

    private int _miscMetadataVersion;
    private string? _miscMetadataPath;

    private void ClearMiscMetadata()
    {
        MiscTitle = string.Empty;
        MiscSubject = string.Empty;
        MiscComments = string.Empty;
        HasAnyMiscMetadata = false;
    }

    /// <summary>
    /// Title / subject / comments of the single selected file come from the file itself. Reading them takes the shell's
    /// property handler (and, for a cloud or network file, can take a while), so it runs in the background; the inspector
    /// shows them as soon as they arrive, and ignores a read that finished after the selection moved on.
    /// </summary>
    private void RefreshMiscMetadata()
    {
        int version = ++_miscMetadataVersion;

        if (!IsSingleSelection || PrimarySelectedItem is null)
        {
            _miscMetadataPath = null;
            ClearMiscMetadata();
            return;
        }

        string path = PrimarySelectedItem.FilePath;
        bool isCloudOnly = PrimarySelectedItem.IsCloudOnly;

        // A different file: don't show the previous file's text while this one is read. The same file (after an edit):
        // keep what is shown until the fresh values arrive, so the panel doesn't flicker.
        if (!string.Equals(_miscMetadataPath, path, StringComparison.OrdinalIgnoreCase))
        {
            ClearMiscMetadata();
        }
        _miscMetadataPath = path;

        _ = LoadMiscMetadataAsync(version, path, isCloudOnly);
    }

    private async Task LoadMiscMetadataAsync(int version, string path, bool isCloudOnly)
    {
        MediaMetadata? meta = null;
        try
        {
            meta = await Task.Run(() => _metadataService.ReadMetadata(path, isCloudOnly));
        }
        catch
        {
            // Unreadable right now: show it as having nothing.
        }

        if (version != _miscMetadataVersion) return;   // another file is selected by now

        if (meta is null)
        {
            ClearMiscMetadata();
            return;
        }

        MiscTitle = meta.Title ?? string.Empty;
        MiscSubject = meta.Subject ?? string.Empty;
        MiscComments = meta.Comments ?? string.Empty;
        HasAnyMiscMetadata = HasMiscTitle || HasMiscSubject || HasMiscComments;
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

    /// <summary>
    /// Claims the single write slot. An edit works out its changes from the tags/ratings the grid shows right now and
    /// writes them on a background thread; a second edit started before the first one has been applied would start
    /// from stale state (losing the first change) and race it on the same files and the undo history.
    /// </summary>
    private bool TryBeginWrite()
    {
        if (IsWriting)
        {
            StatusMessage = Strings.StatusStillSavingPreviousChange;
            return false;
        }

        IsWriting = true;
        FileHandlesReleaseRequested?.Invoke();
        return true;
    }

    public Func<IReadOnlyList<MediaItemViewModel>, Task<bool>>? ConfirmFragmentedMp4WriteAsync { get; set; }

    private async Task<bool> PrepareTargetsForWriteAsync(IReadOnlyList<MediaItemViewModel> targets)
    {
        var fragmented = new List<MediaItemViewModel>();
        foreach (var target in targets)
        {
            if (target.IsCloudOnly) continue;

            if (target.FileIssue == MediaFileIssue.None)
            {
                var (detectedIssue, detail) = MediaFileHealthService.Inspect(target.FilePath, target.IsCloudOnly);
                if (detectedIssue != MediaFileIssue.None)
                {
                    target.SetFileIssue(detectedIssue, detail);
                    _database.UpdateFileIssue(target.FilePath, detectedIssue, detail);
                }
            }

            if (target.FileIssue == MediaFileIssue.FragmentedMp4)
            {
                fragmented.Add(target);
            }
        }

        if (fragmented.Count == 0 || ConfirmFragmentedMp4WriteAsync is null)
        {
            return true;
        }

        return await ConfirmFragmentedMp4WriteAsync(fragmented);
    }

    public async Task<(int ConvertedCount, List<(string FilePath, string Error)> Failures)> RemuxFragmentedMp4sAsync(
        IReadOnlyList<MediaItemViewModel> targets)
    {
        int converted = 0;
        var failures = new List<(string FilePath, string Error)>();
        bool preserveTimestamp = Settings.PreserveDateModified;

        foreach (var target in targets)
        {
            try
            {
                _watcher.SuppressPathBriefly(target.FilePath);
                await RemuxWithMetadataAsync(target.FilePath, preserveTimestamp);
                target.SetFileIssue(MediaFileIssue.None, null);
                _database.UpdateFileIssue(target.FilePath, MediaFileIssue.None, null);
                converted++;
            }
            catch (Exception ex)
            {
                failures.Add((target.FilePath, ex.Message));
            }
        }

        FileIssuesCount = _database.GetFileIssuesCount();
        return (converted, failures);
    }

    private Task RemuxWithMetadataAsync(string filePath, bool preserveTimestamp)
    {
        return Task.Run(async () =>
        {
            await MediaFileHealthService.RemuxFragmentedMp4Async(filePath, preserveTimestamp,
                prepareReplacement: stagedPath =>
                {
                    var nativeXmp = new NativeXmpMetadataService();
                    nativeXmp.TryReadXmpMetadata(filePath, out var tags, out int rating);
                    if (tags.Length > 0) _metadataService.WriteTags(stagedPath, tags, preserveDateModified: false);
                    if (rating > 0) _metadataService.WriteRating(stagedPath, rating, preserveDateModified: false);
                    if (tags.Length == 0 && rating <= 0) return;
                    var verified = _metadataService.ReadMetadata(stagedPath, isCloudOnly: false);
                    if (!tags.All(tag => verified.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) ||
                        (rating > 0 && rating != verified.Rating))
                    {
                        throw new IOException("The repaired video did not preserve the original tags or rating.");
                    }
                });
        });
    }

    public async Task<(int FixedCount, List<(string FilePath, string Error)> Failures)> FixFileIssuesAsync(
        IReadOnlyList<MediaItemViewModel> targets)
    {
        int fixedCount = 0;
        var failures = new List<(string FilePath, string Error)>();
        bool preserveTimestamp = Settings.PreserveDateModified;
        foreach (var target in targets)
        {
            try
            {
                switch (target.FileIssue)
                {
                    case MediaFileIssue.FragmentedMp4:
                        _watcher.SuppressPathBriefly(target.FilePath);
                        await RemuxWithMetadataAsync(target.FilePath, preserveTimestamp);
                        target.SetFileIssue(MediaFileIssue.None, null);
                        _database.UpdateFileIssue(target.FilePath, MediaFileIssue.None, null);
                        fixedCount++;
                        break;

                    case MediaFileIssue.MalformedJpegXmp:
                        _watcher.SuppressPathBriefly(target.FilePath);
                        await Task.Run(() => MediaFileHealthService.RepairMalformedJpegXmp(target.FilePath, preserveTimestamp));
                        target.SetFileIssue(MediaFileIssue.None, null);
                        _database.UpdateFileIssue(target.FilePath, MediaFileIssue.None, null);
                        fixedCount++;
                        break;

                    case MediaFileIssue.WrongExtension:
                        await Task.Run(() => _fileOperations.RepairWrongExtension(target.FilePath));
                        fixedCount++;
                        break;
                }
            }
            catch (Exception ex)
            {
                failures.Add((target.FilePath, ex.Message));
            }
        }

        if (fixedCount > 0)
        {
            RefreshAllViews();
        }

        StatusMessage = failures.Count > 0
            ? Strings.Format(Strings.StatusFixedFileIssuesWithFailuresFormat, fixedCount, failures.Count, failures[0].Error)
            : Strings.Format(Strings.StatusFixedFileIssuesFormat, fixedCount);

        return (fixedCount, failures);
    }

    private void ClearRepairedJpegIssues(IReadOnlyList<MediaItemViewModel> targets, TagWriteResult result)
    {
        if (result.SucceededCount == 0) return;

        var failedPaths = new HashSet<string>(
            result.Failures.Select(failure => failure.FilePath),
            StringComparer.OrdinalIgnoreCase);

        foreach (var target in targets)
        {
            if (target.FileIssue == MediaFileIssue.MalformedJpegXmp && !failedPaths.Contains(target.FilePath))
            {
                target.SetFileIssue(MediaFileIssue.None, null);
                _database.UpdateFileIssue(target.FilePath, MediaFileIssue.None, null);
            }
        }
    }

    public Task AddTagToSelectionAsync(string tagName) =>
        AddTagToItemsAsync(SelectedMediaItems.ToList(), tagName);

    public async Task AddTagToItemsAsync(IReadOnlyList<MediaItemViewModel> targets, string tagName)
    {
        if (targets.Count == 0 || string.IsNullOrWhiteSpace(tagName)) return;
        if (!await PrepareTargetsForWriteAsync(targets)) return;

        if (!TryBeginWrite()) return;
        try
        {
            var models = targets.Select(item => item.Model).ToList();
            var result = await _editService.AddTagAsync(models, tagName);
            ClearRepairedJpegIssues(targets, result);
            string addedMessage = result.SucceededCount == 1
                ? Strings.Format(Strings.StatusSavedAddedTagSingleFormat, tagName.Trim())
                : Strings.Format(Strings.StatusSavedAddedTagFormat, tagName.Trim(), result.SucceededCount, Strings.WordFilePlural);
            ApplyPostEditRefresh(result, addedMessage);
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task RemoveTagFromSelectionAsync(string tagName)
    {
        if (SelectedMediaItems.Count == 0 || string.IsNullOrWhiteSpace(tagName)) return;
        var targets = SelectedMediaItems.ToList();
        if (!await PrepareTargetsForWriteAsync(targets)) return;

        if (!TryBeginWrite()) return;
        try
        {
            var models = targets.Select(item => item.Model).ToList();
            var result = await _editService.RemoveTagAsync(models, tagName);
            ClearRepairedJpegIssues(targets, result);
            string removedMessage = result.SucceededCount == 1
                ? Strings.Format(Strings.StatusSavedRemovedTagSingleFormat, tagName.Trim())
                : Strings.Format(Strings.StatusSavedRemovedTagFormat, tagName.Trim(), result.SucceededCount, Strings.WordFilePlural);
            ApplyPostEditRefresh(result, removedMessage);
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
        if (!await PrepareTargetsForWriteAsync(targets)) return;

        if (!TryBeginWrite()) return;
        try
        {
            var models = targets.Select(item => item.Model).ToList();
            var result = await _editService.ApplyTagDiffAsync(models, tagsToAdd, tagsToRemove);
            ClearRepairedJpegIssues(targets, result);
            string tagChangesMessage = result.SucceededCount == 1
                ? Strings.StatusSavedTagChangesSingle
                : Strings.Format(Strings.StatusSavedTagChangesFormat, result.SucceededCount, Strings.WordFilePlural);
            ApplyPostEditRefresh(result, tagChangesMessage);
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task SetRatingOnItemsAsync(IReadOnlyList<MediaItemViewModel> targets, int stars)
    {
        if (targets.Count == 0) return;
        if (!await PrepareTargetsForWriteAsync(targets)) return;

        if (!TryBeginWrite()) return;
        try
        {
            var models = targets.Select(item => item.Model).ToList();
            var result = await _editService.SetRatingAsync(models, stars);
            ClearRepairedJpegIssues(targets, result);
            var label = stars == 0 ? Strings.StatusClearedRatingLabel : Strings.Format(Strings.StatusSetRatingLabelFormat, stars);
            string ratingMessage = result.SucceededCount == 1
                ? Strings.Format(Strings.StatusSavedRatingSingleFormat, label)
                : Strings.Format(Strings.StatusSavedRatingFormat, label, result.SucceededCount, Strings.WordFilePlural);
            ApplyPostEditRefresh(result, ratingMessage);
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task ApplyTagDiffAndRatingToItemsAsync(
        IReadOnlyList<MediaItemViewModel> targets,
        IReadOnlyList<string> tagsToAdd,
        IReadOnlyList<string> tagsToRemove,
        int stars)
    {
        if (targets.Count == 0) return;
        if (!await PrepareTargetsForWriteAsync(targets)) return;

        if (!TryBeginWrite()) return;
        try
        {
            var models = targets.Select(item => item.Model).ToList();
            var result = await _editService.ApplyTagDiffAndRatingAsync(models, tagsToAdd, tagsToRemove, stars);
            ClearRepairedJpegIssues(targets, result);
            var label = stars == 0 ? Strings.StatusClearedRatingLabel : Strings.Format(Strings.StatusSetRatingLabelFormat, stars);
            int affectedFileCount = result.UpdatedFiles?.Count ?? 0;
            string combinedMessage = affectedFileCount == 1
                ? Strings.Format(Strings.StatusSavedTagAndRatingSingleFormat, label)
                : Strings.Format(Strings.StatusSavedTagAndRatingFormat, label, affectedFileCount, Strings.WordFilePlural);
            ApplyPostEditRefresh(result, combinedMessage);
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task RenameTagGloballyAsync(string oldTag, string newTag)
    {
        if (string.IsNullOrWhiteSpace(oldTag) || string.IsNullOrWhiteSpace(newTag)) return;

        if (!TryBeginWrite()) return;
        try
        {
            var result = await _editService.RenameTagGloballyAsync(oldTag, newTag);
            bool filterTagRenamed = false;
            for (int index = 0; index < ActiveTags.Count; index++)
            {
                if (ActiveTags[index].Equals(oldTag, StringComparison.OrdinalIgnoreCase))
                {
                    ActiveTags[index] = newTag.Trim();
                    filterTagRenamed = true;
                }
            }
            for (int index = 0; index < ExcludedTags.Count; index++)
            {
                if (ExcludedTags[index].Equals(oldTag, StringComparison.OrdinalIgnoreCase))
                {
                    ExcludedTags[index] = newTag.Trim();
                    filterTagRenamed = true;
                }
            }
            if (filterTagRenamed)
            {
                PersistNavigationState();
            }
            ApplyPostEditRefresh(result, Strings.Format(Strings.StatusRenamedTagFormat, oldTag, newTag.Trim(), result.SucceededCount));
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task DeleteTagGloballyAsync(string tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName)) return;

        if (!TryBeginWrite()) return;
        try
        {
            var result = await _editService.DeleteTagGloballyAsync(tagName);
            bool filterChanged = false;
            var activeMatch = ActiveTags.FirstOrDefault(tag => tag.Equals(tagName, StringComparison.OrdinalIgnoreCase));
            if (activeMatch is not null)
            {
                ActiveTags.Remove(activeMatch);
                filterChanged = true;
            }
            var excludedMatch = ExcludedTags.FirstOrDefault(tag => tag.Equals(tagName, StringComparison.OrdinalIgnoreCase));
            if (excludedMatch is not null)
            {
                ExcludedTags.Remove(excludedMatch);
                filterChanged = true;
            }
            if (filterChanged)
            {
                SyncViewModeAndChips();
                PersistNavigationState();
                UpdateSidebarSelectionHighlights();
                RefreshMediaGrid(keepView: false);
            }
            ApplyPostEditRefresh(result, Strings.Format(Strings.StatusDeletedTagFormat, tagName, result.SucceededCount), gridAlreadyRefreshed: filterChanged);
        }
        finally
        {
            IsWriting = false;
        }
    }

    public void RenameFile(MediaItemViewModel item, string newFileName) => RenameFiles(new[] { (item, newFileName) });

    /// <summary>
    /// Renames several files, then rebuilds the views once (not once per file) and says how it went: how many were
    /// renamed and, if some were not, how many failed and why. The renamed files end up selected.
    /// </summary>
    public RenameResult RenameFiles(IReadOnlyList<(MediaItemViewModel Item, string NewFileName)> renames)
    {
        FileHandlesReleaseRequested?.Invoke();
        var renamedPaths = new List<string>();
        var failures = new List<(string FileName, string Error)>();

        foreach (var (item, newFileName) in renames)
        {
            try
            {
                renamedPaths.Add(_fileOperations.RenameFile(item.FilePath, newFileName));
            }
            catch (Exception ex)
            {
                failures.Add((item.FileName, ex.Message));
            }
        }

        try
        {
            if (renamedPaths.Count > 0)
            {
                RefreshAllViews();
                var wanted = new HashSet<string>(renamedPaths, StringComparer.OrdinalIgnoreCase);
                UpdateSelection(MediaItems.Where(item => wanted.Contains(item.FilePath)).ToList());
                InspectorPreviewInvalidated?.Invoke();
            }
        }
        catch (Exception ex)
        {
            failures.Add(("(view refresh)", ex.Message));
        }

        if (failures.Count == 0)
        {
            StatusMessage = renamedPaths.Count == 1
                ? Strings.Format(Strings.StatusRenamedSingleFileFormat, Path.GetFileName(renamedPaths[0]))
                : Strings.Format(Strings.StatusRenamedMultipleFilesFormat, renamedPaths.Count);
        }
        else if (renamedPaths.Count == 0)
        {
            StatusMessage = Strings.Format(Strings.StatusRenameFailedFormat, failures[0].Error);
        }
        else
        {
            StatusMessage = Strings.Format(Strings.StatusRenamePartialFailedFormat, renamedPaths.Count, renames.Count, failures.Count, failures[0].Error);
        }

        return new RenameResult(renamedPaths.Count, failures);
    }

    public void DeleteFilesToRecycleBin(IReadOnlyList<MediaItemViewModel> targets)
    {
        if (targets.Count == 0 || IsWriting) return;
        FileHandlesReleaseRequested?.Invoke();

        try
        {
            foreach (var target in targets)
            {
                string? dir = Path.GetDirectoryName(target.FilePath);
                if (!string.IsNullOrEmpty(dir)) _watcher.SuppressFolderBriefly(dir);
            }
            var snapshots = targets.Select(t => t.Model).ToList();
            var result = _fileOperations.DeleteToRecycleBinWithRecords(snapshots);
            if (result.RemovedCount > 0)
            {
                _redoTimeline.Clear();
                _editService.DiscardRedoHistory();
            }
            if (result.Undoable.Count > 0)
            {
                string undoUnit = result.Undoable.Count == 1 ? Strings.WordFileSingular : Strings.WordFilePlural;
                _undoTimeline.Push(new DeleteUndoEntry(result.Undoable, $"delete {result.Undoable.Count} {undoUnit}"));
            }
            UpdateUndoRedoState();
            RefreshAllViews();

            if (result.Failures.Count > 0)
            {
                StatusMessage = Strings.Format(Strings.StatusDeleteFailedFormat, result.Failures[0]);
            }
            else if (result.RemovedCount > 0)
            {
                string unit = result.RemovedCount == 1 ? Strings.WordFileSingular : Strings.WordFilePlural;
                string movedText = Strings.Format(Strings.StatusMovedToRecycleBinFormat, result.RemovedCount, unit);
                StatusMessage = Strings.Format(Strings.StatusPostEditUndoHintFormat, movedText);
            }
        }
        catch (Exception ex)
        {
            // The delete may have gone through for some of the files before failing. Rebuild the grid from the index
            // (which the service has already brought in line with the disk) so deleted files don't linger as tiles.
            try
            {
                RefreshAllViews();
            }
            catch
            {
                // Keep the original failure as the message the user sees.
            }
            StatusMessage = Strings.Format(Strings.StatusDeleteFailedFormat, ex.Message);
        }
    }

    public async Task UndoAsync()
    {
        if (_undoTimeline.Count == 0 || IsWriting) return;

        var entry = _undoTimeline.Pop();
        bool historyUpdated = false;
        IsWriting = true;
        FileHandlesReleaseRequested?.Invoke();
        try
        {
            if (entry is DeleteUndoEntry deleteEntry)
            {
                foreach (var record in deleteEntry.Records)
                {
                    string? dir = Path.GetDirectoryName(record.Snapshot.FilePath);
                    if (!string.IsNullOrEmpty(dir)) _watcher.SuppressFolderBriefly(dir);
                }
                var restore = _fileOperations.RestoreFromRecycleBin(deleteEntry.Records);
                if (restore.Pending.Count > 0) _undoTimeline.Push(deleteEntry with { Records = restore.Pending });
                historyUpdated = true;
                if (restore.Restored.Count > 0)
                {
                    _redoTimeline.Push(new DeleteRedoEntry(restore.Restored, deleteEntry.Description));
                    RefreshAllViews();
                }
                StatusMessage = restore.Failures.Count > 0
                    ? restore.Failures[0]
                    : Strings.Format(Strings.StatusUndidFormat, deleteEntry.Description);
                UpdateUndoRedoState();
                return;
            }

            if (!_editService.CanUndo)
            {
                UpdateUndoRedoState();
                return;
            }

            var label = _editService.NextUndoDescription ?? Strings.StatusLastChangeFallback;
            var result = await _editService.UndoAsync();
            if (result.SucceededCount > 0) _redoTimeline.Push(entry);
            if (result.HasPendingHistory) _undoTimeline.Push(entry);
            historyUpdated = true;
            ApplyPostEditRefresh(result, Strings.Format(Strings.StatusUndidFormat, label), recordMetadataUndo: false);
        }
        catch (Exception ex)
        {
            if (!historyUpdated) _undoTimeline.Push(entry);
            StatusMessage = ex.Message;
            UpdateUndoRedoState();
        }
        finally
        {
            IsWriting = false;
        }
    }

    public async Task RedoAsync()
    {
        if (_redoTimeline.Count == 0 || IsWriting) return;

        var entry = _redoTimeline.Pop();
        bool historyUpdated = false;
        IsWriting = true;
        FileHandlesReleaseRequested?.Invoke();
        try
        {
            if (entry is DeleteRedoEntry deleteEntry)
            {
                var deleted = _fileOperations.RedoRecycle(deleteEntry.Records);
                if (deleted.Undoable.Count > 0)
                {
                    _undoTimeline.Push(new DeleteUndoEntry(deleted.Undoable, deleteEntry.Description));
                }
                historyUpdated = true;
                if (deleted.RemovedCount > 0) RefreshAllViews();
                StatusMessage = deleted.Failures.Count > 0
                    ? deleted.Failures[0]
                    : Strings.Format(Strings.StatusRedidFormat, deleteEntry.Description);
                UpdateUndoRedoState();
                return;
            }

            if (!_editService.CanRedo)
            {
                UpdateUndoRedoState();
                return;
            }

            var label = _editService.NextRedoDescription ?? Strings.StatusChangeFallback;
            var result = await _editService.RedoAsync();
            if (result.SucceededCount > 0) _undoTimeline.Push(entry);
            if (result.HasPendingHistory) _redoTimeline.Push(entry);
            historyUpdated = true;
            ApplyPostEditRefresh(result, Strings.Format(Strings.StatusRedidFormat, label), recordMetadataUndo: false);
        }
        catch (Exception ex)
        {
            if (!historyUpdated) _redoTimeline.Push(entry);
            StatusMessage = ex.Message;
            UpdateUndoRedoState();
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

    /// <summary>
    /// Opens the viewer on <paramref name="item"/>. A file inside a collapsed group is not part of what the viewer steps
    /// through, so its group is expanded first. Returns false (and leaves nothing half-open) when the file is not in the
    /// grid at all, e.g. it was removed a moment ago.
    /// </summary>
    public bool OpenLightbox(MediaItemViewModel item, IReadOnlyList<MediaItemViewModel>? scopeItems = null)
    {
        var scoped = scopeItems is { Count: > 1 } ? OrderInActiveDisplayOrder(scopeItems) : null;

        int IndexIn(IReadOnlyList<MediaItemViewModel> list)
        {
            for (int idx = 0; idx < list.Count; idx++)
            {
                if (ReferenceEquals(list[idx], item) ||
                    list[idx].FilePath.Equals(item.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    return idx;
                }
            }
            return -1;
        }

        var list = scoped ?? GetActiveDisplayOrder();
        int index = IndexIn(list);
        if (index < 0 && scoped is null && IsGrouped)
        {
            var collapsed = GroupedMediaItems.FirstOrDefault(group => !group.IsExpanded && group.Items.Any(member =>
                ReferenceEquals(member, item) || member.FilePath.Equals(item.FilePath, StringComparison.OrdinalIgnoreCase)));
            if (collapsed is not null)
            {
                collapsed.SetExpandedImmediate(true);
                PersistCollapsedGroups();
                NotifyGroupExpansionStateChanged();
                list = GetActiveDisplayOrder();
                index = IndexIn(list);
            }
        }
        if (index < 0) return false;

        _lightboxScopedItems = scoped;
        _lightboxIndex = index;
        LightboxItem = list[index];
        LightboxCounterText = _lightboxScopedItems is not null
            ? $"{index + 1:N0} / {list.Count:N0} selected"
            : $"{index + 1:N0} / {list.Count:N0}";
        IsLightboxOpen = true;
        return true;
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

    public IReadOnlyList<MediaItemViewModel> GetLightboxAdjacentItems(int preferredDirection = 1)
    {
        var list = _lightboxScopedItems ?? GetActiveDisplayOrder();
        if (!IsLightboxOpen || list.Count <= 1 || _lightboxIndex < 0 || _lightboxIndex >= list.Count)
        {
            return Array.Empty<MediaItemViewModel>();
        }

        int firstDelta = preferredDirection < 0 ? -1 : 1;
        int secondDelta = -firstDelta;
        int firstIndex = (_lightboxIndex + firstDelta + list.Count) % list.Count;
        int secondIndex = (_lightboxIndex + secondDelta + list.Count) % list.Count;

        if (firstIndex == secondIndex)
        {
            return new[] { list[firstIndex] };
        }
        return new[] { list[firstIndex], list[secondIndex] };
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
        _settingsSaveTimer.Stop();
        _settingsSavePending = false;
        _database.SaveSettings(Settings);
    }

    // Tracked here rather than read off the timer: a one-shot timer is already stopped by the time its Tick runs, so
    // "the timer is running" can't tell the Tick (or the shutdown flush) whether something still needs writing.
    private bool _settingsSavePending;
    private HashSet<string>? _pendingRestoredCollapsedGroups;
    private readonly Stack<UndoTimelineEntry> _undoTimeline = new();
    private readonly Stack<UndoTimelineEntry> _redoTimeline = new();

    private abstract record UndoTimelineEntry;
    private sealed record MetadataUndoEntry : UndoTimelineEntry;
    private sealed record DeleteUndoEntry(IReadOnlyList<RecycledFileRecord> Records, string Description) : UndoTimelineEntry;
    private sealed record DeleteRedoEntry(IReadOnlyList<RestoredFileRecord> Records, string Description) : UndoTimelineEntry;

    /// <summary>Asks for the settings to be written once things have been quiet for a moment (see <c>SettingsSaveDebounceMilliseconds</c>).</summary>
    private void ScheduleSettingsSave()
    {
        _settingsSavePending = true;
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    /// <summary>Writes settings that are still waiting out their pause (when the pause ends, and when the app closes).</summary>
    public void FlushPendingSettingsSave()
    {
        if (!_settingsSavePending) return;
        PersistCurrentSettings();
    }

    public void SaveSettings(AppSettings updated)
    {
        bool subfolderModeChanged = Settings.IncludeSubfoldersInFolderView != updated.IncludeSubfoldersInFolderView;
        bool verboseChanged = Settings.VerboseLogging != updated.VerboseLogging;

        // Same rule ApplyLayoutAppearanceSettings applies: the second label may not repeat the first.
        int primaryLabel = updated.CardPrimaryLabel;
        int secondaryLabel = primaryLabel != 0 && primaryLabel == updated.CardSecondaryLabel ? 0 : updated.CardSecondaryLabel;
        bool layoutChanged =
            LayoutStyle != Math.Clamp(updated.LayoutStyle, 0, 3) ||
            TileSizing.ThumbnailScaling != updated.ThumbnailScaling ||
            TileSizing.CardPrimaryLabel != primaryLabel ||
            TileSizing.CardSecondaryLabel != secondaryLabel ||
            TileSizing.HoverLabel != updated.HoverLabel;

        Settings = updated;
        NotifyLightboxLayoutChanged();
        _settingsSaveTimer.Stop();
        _settingsSavePending = false;
        _database.SaveSettings(updated);
        DiagnosticLog.VerboseEnabled = updated.VerboseLogging;
        if (verboseChanged)
        {
            DiagnosticLog.Info("Diagnostics", $"Verbose logging {(updated.VerboseLogging ? "enabled" : "disabled")}.");
        }

        // Saving the dialog with nothing changed in these must not re-label every tile in the library.
        if (layoutChanged)
        {
            ApplyLayoutAppearanceSettings(
                updated.LayoutStyle,
                updated.ThumbnailScaling,
                updated.CardPrimaryLabel,
                updated.CardSecondaryLabel,
                updated.HoverLabel);
        }
        _watcher.UpdateRoots(RootFolders, updated.WatchFoldersForChanges && !IsTemporaryFilesView);   // a no-op when what to watch is unchanged
        if (subfolderModeChanged)
        {
            RebuildFolderTree();
            if (ActiveFolderPaths.Count > 0 || ExcludedFolderPaths.Count > 0)
            {
                OnPropertyChanged(nameof(ContextFilterBannerText));
                RefreshMediaGrid();
            }
        }
        StatusMessage = Strings.StatusSettingsSaved;
    }

    public void SetVerboseLogging(bool enabled)
    {
        if (Settings.VerboseLogging == enabled) return;
        Settings.VerboseLogging = enabled;
        DiagnosticLog.VerboseEnabled = enabled;
        _database.SaveSettings(Settings);
        DiagnosticLog.Info("Diagnostics", $"Verbose logging {(enabled ? "enabled" : "disabled")}.");
    }

    public string BuildDiagnosticReport()
    {
        var assemblyVersion = typeof(MainViewModel).Assembly.GetName().Version;
        string versionText = assemblyVersion is not null
            ? $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{Math.Max(0, assemblyVersion.Build)}"
            : "0.1.0";

        string buildFlavor =
#if FRAMEWORK_DEPENDENT
            "Minimal (Framework-Dependent)";
#else
            "Self-Contained";
#endif

        string? exifToolPath = _metadataService.FindExifToolExecutablePath();
        var environmentInfo = new Dictionary<string, string>
        {
            ["App Version"] = $"v{versionText}",
            ["Build Flavor"] = buildFlavor,
            ["Install Mode"] = AppPaths.IsPortableMode() ? "Portable" : "Installed",
            ["Data Directory"] = AppPaths.GetDataDirectory(),
            ["OS"] = GetFriendlyOsDescription(),
            ["Process Architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["OS Architecture"] = RuntimeInformation.OSArchitecture.ToString(),
            [".NET Runtime"] = RuntimeInformation.FrameworkDescription,
            ["Culture / TimeZone"] = $"{CultureInfo.CurrentCulture.Name} / {TimeZoneInfo.Local.Id}",
            ["ExifTool"] = exifToolPath is not null ? $"Detected ({exifToolPath})" : "Not detected (using Windows Property System + built-in XMP)"
        };

        DiagnosticLibraryStats stats = _database.GetDiagnosticStats();
        var appState = new Dictionary<string, string>
        {
            ["Database Size"] = $"{stats.DatabaseSizeBytes:N0} bytes",
            ["Root Folders"] = stats.RootFolderCount.ToString(CultureInfo.InvariantCulture),
            ["Indexed Media Files"] = stats.MediaFileCount.ToString(CultureInfo.InvariantCulture),
            ["Untagged Media Files"] = stats.UntaggedCount.ToString(CultureInfo.InvariantCulture),
            ["Distinct Tags"] = stats.TagCount.ToString(CultureInfo.InvariantCulture),
            ["Theme / Backdrop"] = $"Theme={Settings.AppTheme}, Backdrop={Settings.BackdropMode}",
            ["Layout / GroupBy / Sort"] = $"Layout={Settings.LayoutStyle}, GroupBy={Settings.GroupByMode}, Sort={Settings.SortOrderIndex} (Desc={Settings.SortDescending})",
            ["Watch Folders"] = Settings.WatchFoldersForChanges.ToString(),
            ["Preserve Date Modified"] = Settings.PreserveDateModified.ToString(),
            ["Metadata Storage"] = Settings.MetadataWriteMode.ToString(),
            ["Remember Last Session"] = Settings.RememberLastSession.ToString(),
            ["Include Subfolders"] = Settings.IncludeSubfoldersInFolderView.ToString(),
            ["In-App Viewer"] = Settings.OpenInAppViewerOnDoubleClick.ToString(),
            ["Custom ExifTool Path Configured"] = (!string.IsNullOrWhiteSpace(Settings.CustomExifToolPath)).ToString()
        };

        return DiagnosticLog.BuildDiagnosticReport(environmentInfo, appState);
    }

    public string BuildGitHubDeviceInfoSummary()
    {
        var assemblyVersion = typeof(MainViewModel).Assembly.GetName().Version;
        string versionText = assemblyVersion is not null
            ? $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{Math.Max(0, assemblyVersion.Build)}"
            : "0.1.0";

        string buildFlavor =
#if FRAMEWORK_DEPENDENT
            "Minimal (Framework-Dependent)";
#else
            "Self-Contained";
#endif
        string installMode = AppPaths.IsPortableMode() ? "Portable" : "Installed";
        string exifToolStatus = _metadataService.FindExifToolExecutablePath() is not null ? "Detected" : "Not detected";

        return
            $"- App Version: v{versionText} ({buildFlavor}, {installMode})\n" +
            $"- OS: {GetFriendlyOsDescription()} ({RuntimeInformation.OSArchitecture})\n" +
            $"- Other info: {RuntimeInformation.FrameworkDescription}, Process {RuntimeInformation.ProcessArchitecture}, ExifTool: {exifToolStatus}";
    }

    private static string GetFriendlyOsDescription()
    {
        try
        {
            var version = Environment.OSVersion.Version;
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            string? productName = key?.GetValue("ProductName") as string;
            string? displayVersion = key?.GetValue("DisplayVersion") as string ?? key?.GetValue("ReleaseId") as string;
            string? buildNumberText = key?.GetValue("CurrentBuildNumber") as string;
            int? ubr = key?.GetValue("UBR") is int ubrValue ? ubrValue : null;

            int buildNumber = int.TryParse(buildNumberText, out int parsedBuild) ? parsedBuild : version.Build;
            bool isWindows11 = version.Major >= 10 && buildNumber >= 22000;

            string osName = string.IsNullOrWhiteSpace(productName)
                ? (isWindows11 ? "Windows 11" : RuntimeInformation.OSDescription)
                : (isWindows11 ? productName.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase) : productName);

            string buildString = ubr.HasValue ? $"{buildNumber}.{ubr.Value}" : buildNumber.ToString(CultureInfo.InvariantCulture);
            return string.IsNullOrWhiteSpace(displayVersion)
                ? $"{osName} (Build {buildString})"
                : $"{osName} {displayVersion} (Build {buildString})";
        }
        catch
        {
            var version = Environment.OSVersion.Version;
            string prefix = version.Major >= 10 && version.Build >= 22000 ? "Windows 11" : RuntimeInformation.OSDescription;
            return $"{prefix} (Build {version.Build})";
        }
    }

    private bool _suppressFilteredCountNotify;

    private void ApplyPostEditRefresh(TagWriteResult result, string successText, bool recordMetadataUndo = true, bool gridAlreadyRefreshed = false)
    {
        if (recordMetadataUndo && result.SucceededCount > 0)
        {
            _undoTimeline.Push(new MetadataUndoEntry());
            _redoTimeline.Clear();
        }
        // 1. Update sidebar counts & summaries without rebuilding MediaItems (prevents full-grid flash)
        var (total, untagged) = _database.GetLibraryCounts();
        TotalMediaCount = total;
        UntaggedCount = untagged;
        FileIssuesCount = _database.GetFileIssuesCount();

        _allTags = _database.GetAllTagSummaries();
        ApplySidebarTagFilter();
        SyncRatingSummaries();

        bool selectedPreviewStale = false;
        if (!gridAlreadyRefreshed)
        {
        // 2. Patch affected MediaItemViewModels in-place so loaded thumbnails stay untouched
        var byPath = ToCaseInsensitiveMap(MediaItems, item => item.FilePath);

        // The write also changed the files themselves: they grew, and unless "preserve date modified" is on they were
        // touched. Size / Modified labels and the Size / Modified / Created sort have to follow.
        bool fileStampsChanged = false;
        if (result.UpdatedFiles is { Count: > 0 })
        {
            foreach (var (path, stamp) in result.UpdatedFiles)
            {
                if (byPath.TryGetValue(path, out var stamped) &&
                    (stamped.Model.FileSizeBytes != stamp.SizeBytes ||
                     stamped.Model.LastWriteTimeUtc != stamp.LastWriteTimeUtc ||
                     stamped.Model.IsCloudOnly != stamp.IsCloudOnly))
                {
                    // The inspector previews the file itself once it is local, but the shell thumbnail while it is online-only.
                    if (stamped.ApplyFileStamp(stamp.SizeBytes, stamp.LastWriteTimeUtc, stamp.IsCloudOnly) && stamped.IsSelected)
                    {
                        selectedPreviewStale = true;
                    }
                    fileStampsChanged = true;
                }
            }
        }

        if (result.AppliedTags is { Count: > 0 })
        {
            foreach (var change in result.AppliedTags)
            {
                if (byPath.TryGetValue(change.FilePath, out var vm))
                {
                    vm.Model.Tags = change.NewTags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
                    vm.NotifyMetadataChanged();
                }
                else if (LightboxItem is { } lightboxVm &&
                         lightboxVm.FilePath.Equals(change.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    lightboxVm.Model.Tags = change.NewTags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
                    lightboxVm.NotifyMetadataChanged();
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
                else if (LightboxItem is { } lightboxVm &&
                         lightboxVm.FilePath.Equals(change.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    lightboxVm.Model.Rating = change.NewRating;
                    lightboxVm.NotifyMetadataChanged();
                }
            }
        }

        if (fileStampsChanged)
        {
            ResortAfterFileChange();
        }

        // 3. Membership. An edit can take files out of the view (untag a file while looking at Untagged) and — most visibly
        //    with Undo — bring files in that are not shown right now. The index says which of the edited files belong here.
        int priorSelectionIndex = !IsLightboxOpen ? GetPrimarySelectionDisplayIndex() : -1;
        bool membershipHandled = ReconcileEditedMembership(result, byPath);
        if (!membershipHandled && IsGrouped)
        {
            // Nothing entered or left the view, but an edit can still change which group an item belongs to
            // (Group by Stars after a rating change, Group by Tag after a tag change).
            RegroupEditedItems(result, byPath);
        }

        // 4. Refresh inspector state without clearing grid selection; if the edit removed all selected items from
        //    the active view (e.g. tagging inside Untagged), auto-advance selection to the next remaining item.
        if (!IsLightboxOpen && priorSelectionIndex >= 0 && SelectedMediaItems.Count == 0)
        {
            if (TryAutoAdvanceSelection(priorSelectionIndex))
            {
                selectedPreviewStale = false;   // SelectionAutoAdvanced refreshes the inspector preview itself
            }
            else
            {
                UpdateSelection(Array.Empty<MediaItemViewModel>());
            }
        }
        else
        {
            UpdateSelection(SelectedMediaItems.ToList());
        }
        }
        UpdateUndoRedoState();
        RefreshLightboxPosition();   // an edit can reorder or remove items, which moves the lightbox item within its list
        if (selectedPreviewStale)
        {
            InspectorPreviewInvalidated?.Invoke();
        }

        if (result.Failures.Count > 0)
        {
            StatusMessage = Strings.Format(Strings.StatusPostEditFailuresFormat, successText, result.Failures.Count, result.Failures[0].Error);
        }
        else if (result.SucceededCount > 0)
        {
            StatusMessage = Strings.Format(Strings.StatusPostEditUndoHintFormat, successText);
        }
    }

    /// <summary>
    /// Moves the items whose size / modified time just changed to where the active sort now puts them. The SQL ORDER BY
    /// only runs on a re-query, and a re-query recreates every item (thumbnails, scroll position, collapsed groups), so
    /// the order is repaired in place — one remove + insert per displaced item, nothing else is touched. Groups keep
    /// their items in grid order, so each is repaired the same way.
    /// </summary>
    private void ResortAfterFileChange()
    {
        var sortField = (MediaSortField)Math.Clamp(SortOrderIndex, 0, 5);
        if (!MediaOrdering.DependsOnFileStamp(sortField)) return;

        var sorted = MediaItems.OrderBy(item => item.Model, MediaOrdering.CreateComparer(sortField, SortDescending)).ToList();   // OrderBy is stable
        var rank = new Dictionary<MediaItemViewModel, int>(sorted.Count);
        foreach (var item in sorted)
        {
            rank[item] = rank.Count;
        }
        int RankOf(MediaItemViewModel item) => rank.TryGetValue(item, out int value) ? value : int.MaxValue;

        ListOrdering.ReorderInPlace(MediaItems, RankOf);
        foreach (var group in GroupedMediaItems)
        {
            ListOrdering.ReorderInPlace(group.Items, RankOf);
        }
    }

    private const string UnratedGroupLabel = "Unrated";
    private const string UntaggedGroupLabel = "Untagged";
    private const string StarsGroupGlyph = "";
    private const string TagGroupGlyph = "";

    private static string StarsGroupLabel(int rating)
    {
        int stars = Math.Clamp(rating, 0, 5);
        return stars > 0 ? new string('★', stars) + new string('☆', 5 - stars) : UnratedGroupLabel;
    }

    /// <summary>5★ first, Unrated last — the same order <see cref="RebuildGroupedMedia"/> produces.</summary>
    private static int CompareStarsGroups(string a, string b) => StarsGroupRank(b).CompareTo(StarsGroupRank(a));

    private static int StarsGroupRank(string label) => label == UnratedGroupLabel ? -1 : label.Count(character => character == '★');

    /// <summary>Alphabetical, "Untagged" last — the same order <see cref="RebuildGroupedMedia"/> produces.</summary>
    private static int CompareTagGroups(string a, string b)
    {
        bool aUntagged = a == UntaggedGroupLabel, bUntagged = b == UntaggedGroupLabel;
        if (aUntagged || bUntagged) return aUntagged == bUntagged ? 0 : (aUntagged ? 1 : -1);
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Moves the items an edit just changed into the groups they now belong to, in place. A full rebuild would also be
    /// correct, but it recreates every group, drops the scroll position and re-expands collapsed groups.
    /// Only the Stars and Tag groupings depend on what an edit changes; every other grouping is left alone.
    /// </summary>
    private void RegroupEditedItems(TagWriteResult result, IReadOnlyDictionary<string, MediaItemViewModel> byPath)
    {
        Dictionary<MediaItemViewModel, int>? displayOrder = null;
        Dictionary<MediaItemViewModel, int> DisplayOrder() => displayOrder ??= BuildDisplayOrder();

        if (GroupByMode == 5 && result.AppliedRatings is { Count: > 0 })
        {
            foreach (var change in result.AppliedRatings)
            {
                if (change.PreviousRating == change.NewRating || !byPath.TryGetValue(change.FilePath, out var item)) continue;

                RemoveFromGroup(item, StarsGroupLabel(change.PreviousRating));
                AddToGroup(item, StarsGroupLabel(change.NewRating), StarsGroupGlyph, CompareStarsGroups, DisplayOrder());
            }
        }
        else if (GroupByMode == 6 && result.AppliedTags is { Count: > 0 })
        {
            foreach (var change in result.AppliedTags)
            {
                if (!byPath.TryGetValue(change.FilePath, out var item)) continue;

                var before = new HashSet<string>(change.PreviousTags, StringComparer.OrdinalIgnoreCase);
                var after = new HashSet<string>(change.NewTags, StringComparer.OrdinalIgnoreCase);

                foreach (var tag in before.Where(tag => !after.Contains(tag)))
                {
                    RemoveFromGroup(item, tag);
                }
                foreach (var tag in change.NewTags.Where(tag => !before.Contains(tag)))
                {
                    AddToGroup(item, tag, TagGroupGlyph, CompareTagGroups, DisplayOrder());
                }

                if (after.Count == 0 && before.Count > 0)
                {
                    AddToGroup(item, UntaggedGroupLabel, TagGroupGlyph, CompareTagGroups, DisplayOrder());
                }
                else if (before.Count == 0 && after.Count > 0)
                {
                    RemoveFromGroup(item, UntaggedGroupLabel);
                }
            }
        }
    }

    private Dictionary<MediaItemViewModel, int> BuildDisplayOrder()
    {
        var order = new Dictionary<MediaItemViewModel, int>(MediaItems.Count);
        foreach (var item in MediaItems)
        {
            order[item] = order.Count;
        }
        return order;
    }

    private MediaGroup? FindGroup(string key)
    {
        foreach (var group in GroupedMediaItems)
        {
            if (string.Equals(group.FolderPath, key, StringComparison.OrdinalIgnoreCase)) return group;
        }
        return null;
    }

    private void RemoveFromGroup(MediaItemViewModel item, string key)
    {
        var group = FindGroup(key);
        if (group is null) return;

        group.Items.Remove(item);
        if (group.Items.Count == 0)
        {
            GroupedMediaItems.Remove(group);   // a rebuild never produces empty groups either
        }
    }

    private void AddToGroup(MediaItemViewModel item, string key, string glyph, Comparison<string> compareGroups, Dictionary<MediaItemViewModel, int> displayOrder)
    {
        var group = FindGroup(key);
        if (group is null)
        {
            int position = GroupedMediaItems.Count;
            for (int index = 0; index < GroupedMediaItems.Count; index++)
            {
                if (compareGroups(key, GroupedMediaItems[index].FolderPath) < 0)
                {
                    position = index;
                    break;
                }
            }
            GroupedMediaItems.Insert(position, new MediaGroup(key, key, glyph, TileSizing, new[] { item }));
            return;
        }

        if (group.Items.Contains(item)) return;

        // Keep the group in the grid's current sort order, like a rebuild would.
        int itemOrder = displayOrder[item];
        int insertAt = group.Items.Count;
        for (int index = 0; index < group.Items.Count; index++)
        {
            if (displayOrder.TryGetValue(group.Items[index], out int existingOrder) && existingOrder > itemOrder)
            {
                insertAt = index;
                break;
            }
        }
        group.Items.Insert(insertAt, item);
    }

    /// <summary>Navigation modes and searches whose membership is decided by tags / ratings, which edits change.</summary>
    private bool ViewMembershipDependsOnEdits =>
        IsUntaggedFilterActive || ActiveTags.Count > 0 || ExcludedTags.Count > 0 || ActiveRatingFilter.HasValue ||
        !string.IsNullOrWhiteSpace(MediaSearchQuery);

    private const int MaxEditedFilesToPatch = 5000;

    /// <summary>
    /// Brings the grid's membership in line with what the index says about the files an edit just touched: files that
    /// no longer match the view leave, files that now match and are not shown come in (at the place the sort puts them).
    /// Everything else is left alone, so thumbnails, scroll position and collapsed groups survive.
    /// </summary>
    /// <returns>True when files entered or left (the groups were brought in line in that case); false when nothing changed.</returns>
    private bool ReconcileEditedMembership(TagWriteResult result, IReadOnlyDictionary<string, MediaItemViewModel> byPath)
    {
        if (!ViewMembershipDependsOnEdits) return false;

        var edited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (result.AppliedTags is not null) foreach (var change in result.AppliedTags) edited.Add(change.FilePath);
        if (result.AppliedRatings is not null) foreach (var change in result.AppliedRatings) edited.Add(change.FilePath);
        if (edited.Count == 0) return false;

        if (edited.Count > MaxEditedFilesToPatch)
        {
            RefreshMediaGrid(keepScroll: true);   // a query with that many paths is no cheaper than rebuilding the view
            return true;
        }

        var belongHere = QueryCurrentView(edited);
        var belongPaths = new HashSet<string>(belongHere.Select(model => model.FilePath), StringComparer.OrdinalIgnoreCase);

        var leaving = new HashSet<MediaItemViewModel>();
        foreach (var path in edited)
        {
            if (byPath.TryGetValue(path, out var shown) && !belongPaths.Contains(path))
            {
                leaving.Add(shown);
            }
        }

        var arriving = belongHere.Where(model => !byPath.ContainsKey(model.FilePath)).ToList();
        if (leaving.Count == 0 && arriving.Count == 0) return false;

        if (leaving.Count > 0)
        {
            for (int index = MediaItems.Count - 1; index >= 0; index--)   // one pass instead of an O(n) Remove per file
            {
                if (leaving.Contains(MediaItems[index])) MediaItems.RemoveAt(index);
            }
            SelectedMediaItems.RemoveAll(leaving.Contains);
            foreach (var item in leaving) item.IsSelected = false;
        }

        if (arriving.Count > 0)
        {
            var sortField = (MediaSortField)Math.Clamp(SortOrderIndex, 0, 5);
            var comparer = MediaOrdering.CreateComparer(sortField, SortDescending);
            foreach (var model in arriving)
            {
                var vm = new MediaItemViewModel(model, _thumbnailService, TileSizing);
                vm.UpdateSortValue(sortField);

                // The grid is kept in sort order, so the place for a new file is found by bisection (after equal ones, as the query orders ties).
                int low = 0, high = MediaItems.Count;
                while (low < high)
                {
                    int middle = (low + high) / 2;
                    if (comparer.Compare(MediaItems[middle].Model, model) <= 0) low = middle + 1; else high = middle;
                }
                MediaItems.Insert(low, vm);
            }
        }

        if (IsGrouped)
        {
            SyncGroupedMedia();
        }
        return true;
    }

    private void UpdateUndoRedoState()
    {
        CanUndo = _undoTimeline.Count > 0;
        CanRedo = _redoTimeline.Count > 0;

        string? undoDesc = _undoTimeline.Count > 0
            ? (_undoTimeline.Peek() is DeleteUndoEntry deleteUndo ? deleteUndo.Description : _editService.NextUndoDescription)
            : null;
        string? redoDesc = _redoTimeline.Count > 0
            ? (_redoTimeline.Peek() is DeleteRedoEntry deleteRedo ? deleteRedo.Description : _editService.NextRedoDescription)
            : null;

        UndoTooltip = undoDesc is not null ? Strings.Format(Strings.TooltipUndoWithDescriptionFormat, undoDesc) : Strings.TooltipUndo;
        RedoTooltip = redoDesc is not null ? Strings.Format(Strings.TooltipRedoWithDescriptionFormat, redoDesc) : Strings.TooltipRedo;
    }

    private void ReloadRootsFromDatabase()
    {
        RootFolders.Clear();
        foreach (var root in _database.GetRootFolders())
        {
            RootFolders.Add(root);
        }
        HasRoots = RootFolders.Count > 0;
        _watcher.UpdateRoots(RootFolders, Settings.WatchFoldersForChanges && !IsTemporaryFilesView);
    }

    /// <summary>
    /// The view can be pointing at a folder that has since gone away — its library folder was removed, or the folder was
    /// deleted outside the app. Startup already drops such a target; do the same whenever the views are rebuilt, instead
    /// of leaving an empty "folder" view for a folder the sidebar no longer lists.
    /// </summary>
    private void ReconcileNavigationTarget()
    {
        if (ActiveFolderPaths.Count == 0 && ExcludedFolderPaths.Count == 0) return;

        bool changed = false;
        for (int index = ActiveFolderPaths.Count - 1; index >= 0; index--)
        {
            var path = ActiveFolderPaths[index];
            if (!IsPathWithinAnyRoot(path) || !Directory.Exists(path))
            {
                ActiveFolderPaths.RemoveAt(index);
                changed = true;
            }
        }
        for (int index = ExcludedFolderPaths.Count - 1; index >= 0; index--)
        {
            var path = ExcludedFolderPaths[index];
            if (!IsPathWithinAnyRoot(path) || !Directory.Exists(path))
            {
                ExcludedFolderPaths.RemoveAt(index);
                changed = true;
            }
        }

        if (!changed) return;

        SyncViewModeAndChips();
        PersistNavigationState();
        UpdateSidebarSelectionHighlights();
    }

    public void RefreshAllViews()
    {
        ReconcileNavigationTarget();

        var (total, untagged) = _database.GetLibraryCounts();
        TotalMediaCount = total;
        UntaggedCount = untagged;
        FileIssuesCount = _database.GetFileIssuesCount();

        _allTags = _database.GetAllTagSummaries();
        ApplySidebarTagFilter();
        SyncRatingSummaries();

        RebuildFolderTree();
        RefreshMediaGrid(keepScroll: true);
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
        var activeTagSet = new HashSet<string>(ActiveTags, StringComparer.OrdinalIgnoreCase);
        var excludedTagSet = new HashSet<string>(ExcludedTags, StringComparer.OrdinalIgnoreCase);

        foreach (var tagVm in FilteredTags)
        {
            tagVm.IsSelected = activeTagSet.Contains(tagVm.Name);
            tagVm.IsExcluded = excludedTagSet.Contains(tagVm.Name);
        }

        foreach (var ratingVm in RatingSummaries)
        {
            ratingVm.IsSelected = ActiveRatingFilter.HasValue && ActiveRatingFilter.Value == ratingVm.Rating;
        }

        var activeFolderSet = new HashSet<string>(ActiveFolderPaths, StringComparer.OrdinalIgnoreCase);
        var excludedFolderSet = new HashSet<string>(ExcludedFolderPaths, StringComparer.OrdinalIgnoreCase);
        ApplyFolderNodeHighlights(FolderTreeRoots, activeFolderSet, excludedFolderSet);
    }

    private static void ApplyFolderNodeHighlights(
        IEnumerable<FolderTreeNode> nodes,
        HashSet<string> activeFolderSet,
        HashSet<string> excludedFolderSet,
        bool parentExcluded = false)
    {
        foreach (var node in nodes)
        {
            string trimmedPath = PathNormalizer.TrimFolder(node.FullPath);
            bool isDirectlyExcluded = excludedFolderSet.Contains(trimmedPath);
            node.IsExcludedByAncestor = parentExcluded;
            node.IsExcluded = isDirectlyExcluded;
            node.IsSelected = !parentExcluded && activeFolderSet.Contains(trimmedPath);
            if (node.Children.Count > 0)
            {
                ApplyFolderNodeHighlights(node.Children, activeFolderSet, excludedFolderSet, parentExcluded || isDirectlyExcluded);
            }
        }
    }

    public string GetCollapsedRootFoldersSetting() =>
        string.Join('\u001F', FolderTreeRoots.Where(node => !node.IsExpanded).Select(node => node.FullPath));

    private void RebuildFolderTree()
    {
        bool isInitialBuild = FolderTreeRoots.Count == 0;
        var expandedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectExpandedFolderPaths(FolderTreeRoots, expandedPaths);

        HashSet<string>? savedCollapsedRoots = null;
        if (isInitialBuild && Settings.RememberLastSession && !string.IsNullOrEmpty(Settings.LastCollapsedRootFolders))
        {
            savedCollapsedRoots = new HashSet<string>(
                Settings.LastCollapsedRootFolders.Split('\u001F', StringSplitOptions.RemoveEmptyEntries),
                StringComparer.OrdinalIgnoreCase);
        }

        var directCounts = _database.GetFolderFileCounts();

        var distinctDirs = directCounts.Keys
            .OrderBy(dir => dir, StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool includeSubfolders = Settings.IncludeSubfoldersInFolderView;
        var desiredRoots = new List<FolderTreeNode>(RootFolders.Count);

        foreach (var root in RootFolders)
        {
            var rootPath = PathNormalizer.TrimFolder(root.FolderPath);
            bool rootExpanded = isInitialBuild
                ? !(savedCollapsedRoots?.Contains(rootPath) ?? false)
                : expandedPaths.Contains(rootPath);
            var rootNode = new FolderTreeNode
            {
                Name = root.DisplayName,
                FullPath = rootPath,
                IsRoot = true,
                IsExpanded = rootExpanded
            };

            var nodeMap = new Dictionary<string, FolderTreeNode>(StringComparer.OrdinalIgnoreCase)
            {
                [rootPath] = rootNode
            };

            var prefix = PathNormalizer.AsPrefix(rootPath);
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
                            FullPath = currentPath,
                            IsExpanded = expandedPaths.Contains(currentPath)
                        };
                        nodeMap[currentPath] = childNode;
                        parentNode.Children.Add(childNode);
                    }
                    parentNode = childNode;
                }
            }

            AssignFolderCounts(rootNode, directCounts, includeSubfolders);
            desiredRoots.Add(rootNode);
        }

        // Sync in-place so TreeViewItems aren't torn down on every copy/move/delete (prevents sidebar flash & scroll jump).
        bool structureChanged = SyncFolderTreeLevel(FolderTreeRoots, desiredRoots);
        UpdateSidebarSelectionHighlights();
        if (structureChanged)
        {
            FolderTreeRebuilt?.Invoke();
        }
    }

    private static bool SyncFolderTreeLevel(ObservableCollection<FolderTreeNode> current, IReadOnlyList<FolderTreeNode> desired)
    {
        bool changed = false;
        var desiredByPath = new Dictionary<string, FolderTreeNode>(desired.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var node in desired) desiredByPath.TryAdd(node.FullPath, node);

        for (int index = current.Count - 1; index >= 0; index--)
        {
            if (!desiredByPath.ContainsKey(current[index].FullPath))
            {
                current.RemoveAt(index);
                changed = true;
            }
        }

        var currentByPath = new Dictionary<string, FolderTreeNode>(current.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var node in current) currentByPath.TryAdd(node.FullPath, node);

        for (int targetIndex = 0; targetIndex < desired.Count; targetIndex++)
        {
            var wanted = desired[targetIndex];
            if (currentByPath.TryGetValue(wanted.FullPath, out var existing))
            {
                existing.FileCount = wanted.FileCount;
                int currentIndex = current.IndexOf(existing);
                if (currentIndex != targetIndex && currentIndex >= 0)
                {
                    current.Move(currentIndex, targetIndex);
                    changed = true;
                }
                if (SyncFolderTreeLevel(existing.Children, wanted.Children))
                {
                    changed = true;
                }
            }
            else
            {
                current.Insert(targetIndex, wanted);
                changed = true;
            }
        }

        return changed;
    }

    private static void CollectExpandedFolderPaths(IEnumerable<FolderTreeNode> nodes, HashSet<string> expandedPaths)
    {
        foreach (var node in nodes)
        {
            if (node.IsExpanded)
            {
                expandedPaths.Add(node.FullPath);
            }
            if (node.Children.Count > 0)
            {
                CollectExpandedFolderPaths(node.Children, expandedPaths);
            }
        }
    }

    private bool IsPathWithinAnyRoot(string folderPath)
    {
        foreach (var root in RootFolders)
        {
            if (PathNormalizer.IsSameOrInside(root.FolderPath, folderPath))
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

    /// <summary>
    /// Like <c>ToDictionary(key, StringComparer.OrdinalIgnoreCase)</c>, but a second entry whose key differs only by case
    /// is ignored instead of throwing. The database's NOCASE collation folds ASCII only, so it can hand back two names
    /// (or paths) that .NET considers equal; an exception here would abort startup on every launch.
    /// </summary>
    private static Dictionary<string, T> ToCaseInsensitiveMap<T>(IEnumerable<T> source, Func<T, string> keySelector)
    {
        var map = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in source)
        {
            map.TryAdd(keySelector(item), item);
        }
        return map;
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
        var desiredMap = ToCaseInsensitiveMap(desired, tag => tag.Name);

        // Remove tags no longer present
        for (int index = FilteredTags.Count - 1; index >= 0; index--)
        {
            if (!desiredMap.ContainsKey(FilteredTags[index].Name))
            {
                FilteredTags.RemoveAt(index);
            }
        }

        // Update existing counts in-place and insert/move only when needed (prevents sidebar flash)
        var existingByName = ToCaseInsensitiveMap(FilteredTags, vm => vm.Name);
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

    /// <summary>The files the current view (navigation, search, type filter, sort) shows — optionally limited to some paths.</summary>
    private List<MediaItem> QueryCurrentView(IReadOnlyCollection<string>? onlyPaths = null)
    {
        MediaKind? kind = KindFilterIndex switch
        {
            1 => MediaKind.Photo,
            2 => MediaKind.Video,
            _ => null
        };

        return _database.QueryMedia(
            requiredTags: ActiveTags.Count > 0 ? ActiveTags : null,
            excludedTags: ExcludedTags.Count > 0 ? ExcludedTags : null,
            untaggedOnly: IsUntaggedFilterActive,
            ratingFilter: ActiveRatingFilter,
            folderFilters: ActiveFolderPaths.Count > 0 ? ActiveFolderPaths : null,
            excludedFolders: ExcludedFolderPaths.Count > 0 ? ExcludedFolderPaths : null,
            includeSubfolders: Settings.IncludeSubfoldersInFolderView,
            searchQuery: MediaSearchQuery,
            kindFilter: kind,
            sortField: (MediaSortField)Math.Clamp(SortOrderIndex, 0, 5),
            sortDescending: SortDescending,
            onlyPaths: onlyPaths,
            fileIssuesOnly: IsFileIssuesFilterActive);
    }

    /// <param name="keepView">True for a rebuild of the same view (sort, filter, search, rescan, external change): the
    /// selection, the open lightbox and the collapsed groups carry over to the new items. False when the user navigated
    /// to a different view: the selection is cleared and every group starts expanded.</param>
    /// <param name="keepScroll">True when what is shown is the same files as before, give or take a few (delete, rename, rescan,
    /// external change): the groups are kept and the page keeps its scroll position. False when the content is a new result
    /// (sort, filter, search), which starts at the top.</param>
    private void RefreshMediaGrid(bool keepView = true, bool keepScroll = false)
    {
        if (_gridRefreshSuspended) return;
        _searchDebounceTimer.Stop();   // the grid is about to reflect the latest query anyway

        // A rebuild creates brand-new item objects. Anything that still holds the old ones — the selection (and with it
        // the inspector) and the lightbox — would keep showing stale copies, so remember what they pointed at by path.
        var selectedPaths = keepView && SelectedMediaItems.Count > 0
            ? SelectedMediaItems.Select(item => item.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        int priorSelectionIndex = keepView && !IsLightboxOpen ? GetPrimarySelectionDisplayIndex() : -1;
        string? lightboxPath = IsLightboxOpen ? LightboxItem?.FilePath : null;
        var lightboxScopePaths = IsLightboxOpen && _lightboxScopedItems is not null
            ? _lightboxScopedItems.Select(item => item.FilePath).ToList()
            : null;

        var sortField = (MediaSortField)Math.Clamp(SortOrderIndex, 0, 5);
        var items = QueryCurrentView();

        bool patchedInPlace = false;
        if (keepScroll && MediaItems.Count > 0)
        {
            var existingByPath = ToCaseInsensitiveMap(MediaItems, item => item.FilePath);
            var targetList = new List<MediaItemViewModel>(items.Count);
            int survivors = 0;

            foreach (var model in items)
            {
                if (existingByPath.TryGetValue(model.FilePath, out var existing) &&
                    existing.Model.LastWriteTimeUtc == model.LastWriteTimeUtc &&
                    existing.Model.FileSizeBytes == model.FileSizeBytes &&
                    existing.Model.Rating == model.Rating &&
                    existing.Model.FileIssue == model.FileIssue &&
                    existing.Model.Tags.SequenceEqual(model.Tags))
                {
                    existing.UpdateSortValue(sortField);
                    targetList.Add(existing);
                    survivors++;
                }
                else
                {
                    var vm = new MediaItemViewModel(model, _thumbnailService, TileSizing);
                    vm.UpdateSortValue(sortField);
                    targetList.Add(vm);
                }
            }

            if (survivors * 2 >= Math.Max(MediaItems.Count, targetList.Count))
            {
                _suppressFilteredCountNotify = true;
                try
                {
                    SyncObservableItems(MediaItems, targetList);
                }
                finally
                {
                    _suppressFilteredCountNotify = false;
                    OnPropertyChanged(nameof(FilteredResultCountText));
                }
                patchedInPlace = true;
            }
        }

        if (!patchedInPlace)
        {
            if (keepScroll) MediaItemsRebuilding?.Invoke();
            _suppressFilteredCountNotify = true;
            try
            {
                MediaItems.Clear();
                foreach (var model in items)
                {
                    var vm = new MediaItemViewModel(model, _thumbnailService, TileSizing);
                    vm.UpdateSortValue(sortField);
                    MediaItems.Add(vm);
                }
            }
            finally
            {
                _suppressFilteredCountNotify = false;
                OnPropertyChanged(nameof(FilteredResultCountText));
            }
        }

        if (keepScroll && IsGrouped)
        {
            SyncGroupedMedia();   // same files, new items: keep the groups so the page keeps its scroll position
        }
        else
        {
            RebuildGroupedMedia(keepCollapsed: keepView);
        }
        RebindSelection(keepView, selectedPaths, priorSelectionIndex);
        RebindLightbox(lightboxPath, lightboxScopePaths);
        if (keepScroll && !patchedInPlace) MediaItemsRebuilt?.Invoke();
    }

    /// <summary>
    /// Points the selection at the freshly built items. The grouped / geometry layouts keep the selection in the
    /// view-model, so it is moved here. The plain card grid owns its selection and clears it when its items go, so the page
    /// is asked to select the new items in it again (otherwise a sort change would drop the selection in that layout only).
    /// </summary>
    private void RebindSelection(bool keepView, HashSet<string>? selectedPaths, int priorSelectionIndex)
    {
        if (!UsesRepeaterSelection)
        {
            if (keepView && selectedPaths is { Count: > 0 })
            {
                var restored = MediaItems.Where(item => selectedPaths.Contains(item.FilePath)).ToList();
                if (restored.Count > 0)
                {
                    CardGridSelectionRestoreRequested?.Invoke(restored);
                }
                else if (!IsLightboxOpen && priorSelectionIndex >= 0)
                {
                    TryAutoAdvanceSelection(priorSelectionIndex);
                }
            }
            return;
        }
        if (SelectedMediaItems.Count == 0) return;

        var next = keepView && selectedPaths is { Count: > 0 }
            ? MediaItems.Where(item => selectedPaths.Contains(item.FilePath)).ToList()
            : new List<MediaItemViewModel>();

        if (keepView && next.Count == 0 && !IsLightboxOpen && priorSelectionIndex >= 0 && TryAutoAdvanceSelection(priorSelectionIndex))
        {
            return;
        }

        UpdateSelection(next);
        InspectorPreviewInvalidated?.Invoke();
    }

    private int GetPrimarySelectionDisplayIndex()
    {
        if (SelectedMediaItems.Count == 0) return -1;
        var anchor = PrimarySelectedItem ?? SelectedMediaItems[0];
        var order = GetActiveDisplayOrder();
        for (int idx = 0; idx < order.Count; idx++)
        {
            if (ReferenceEquals(order[idx], anchor))
            {
                return idx;
            }
        }
        return -1;
    }

    private bool TryAutoAdvanceSelection(int priorSelectionIndex)
    {
        var order = GetActiveDisplayOrder();
        if (order.Count == 0) return false;

        int nextIndex = priorSelectionIndex < order.Count ? priorSelectionIndex : order.Count - 1;
        var nextItem = order[nextIndex];
        UpdateSelection(new[] { nextItem });
        SelectionAutoAdvanced?.Invoke(nextItem);
        return true;
    }

    private void RebindLightbox(string? lightboxPath, IReadOnlyList<string>? scopePaths)
    {
        if (!IsLightboxOpen || lightboxPath is null) return;

        var byPath = ToCaseInsensitiveMap(MediaItems, item => item.FilePath);
        if (scopePaths is not null)
        {
            var scoped = scopePaths.Select(path => byPath.TryGetValue(path, out var item) ? item : null).OfType<MediaItemViewModel>().ToList();
            _lightboxScopedItems = scoped.Count > 1 ? scoped : null;
        }

        if (!byPath.TryGetValue(lightboxPath, out var current))
        {
            AutoAdvanceOrCloseLightbox();
            return;
        }

        LightboxItem = current;
        RefreshLightboxPosition();
    }

    /// <summary>Recomputes where the lightbox item sits in the list it steps through, and the "3 / 50" counter.
    /// If an edit removed the current item from the active view (e.g. tagging inside Untagged), auto-advances to the next item.</summary>
    private void RefreshLightboxPosition()
    {
        if (!IsLightboxOpen || LightboxItem is null) return;

        var list = _lightboxScopedItems ?? GetActiveDisplayOrder();
        int index = -1;
        for (int position = 0; position < list.Count; position++)
        {
            if (ReferenceEquals(list[position], LightboxItem))
            {
                index = position;
                break;
            }
        }
        if (index < 0)
        {
            AutoAdvanceOrCloseLightbox();
            return;
        }

        _lightboxIndex = index;
        LightboxCounterText = _lightboxScopedItems is not null
            ? $"{index + 1:N0} / {list.Count:N0} selected"
            : $"{index + 1:N0} / {list.Count:N0}";
        NotifyLightboxToolbarState();
    }

    private void AutoAdvanceOrCloseLightbox()
    {
        var list = _lightboxScopedItems ?? GetActiveDisplayOrder();
        if (list.Count == 0)
        {
            CloseLightbox();
            LightboxCloseRequested?.Invoke();
            return;
        }

        int nextIndex = _lightboxIndex >= 0 && _lightboxIndex < list.Count ? _lightboxIndex : 0;
        _lightboxIndex = nextIndex;
        LightboxItem = list[nextIndex];
        LightboxCounterText = _lightboxScopedItems is not null
            ? $"{nextIndex + 1:N0} / {list.Count:N0} selected"
            : $"{nextIndex + 1:N0} / {list.Count:N0}";
        NotifyLightboxToolbarState();
        LightboxItemAutoAdvanced?.Invoke();
    }

    public void SuppressWatcherForFileOp(IReadOnlyList<string> sourcePaths, string destinationFolder)
    {
        _watcher.SuppressFolderBriefly(destinationFolder);
        foreach (string sourcePath in sourcePaths)
        {
            string? sourceDir = Path.GetDirectoryName(sourcePath);
            if (!string.IsNullOrEmpty(sourceDir))
            {
                _watcher.SuppressFolderBriefly(sourceDir);
            }
        }
    }

    public async Task SyncFoldersAfterFileOpAsync(IReadOnlyList<string> sourcePaths, string destinationFolder)
    {
        SuppressWatcherForFileOp(sourcePaths, destinationFolder);

        var touchedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(destinationFolder))
        {
            touchedFolders.Add(Path.GetFullPath(destinationFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        foreach (string sourcePath in sourcePaths)
        {
            string? sourceDir = Path.GetDirectoryName(sourcePath);
            if (!string.IsNullOrEmpty(sourceDir))
            {
                touchedFolders.Add(Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }

        var rootMappings = new List<(long RootId, string FolderPath)>();
        foreach (string folder in touchedFolders)
        {
            var matchedRoot = RootFolders
                .OrderByDescending(root => root.FolderPath.Length)
                .FirstOrDefault(root =>
                {
                    string rootNorm = Path.GetFullPath(root.FolderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    return string.Equals(folder, rootNorm, StringComparison.OrdinalIgnoreCase) ||
                           folder.StartsWith(rootNorm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                });

            if (matchedRoot is not null)
            {
                rootMappings.Add((matchedRoot.Id, folder));
            }
        }

        if (rootMappings.Count == 0) return;

        await Task.Run(() =>
        {
            foreach (var (rootId, folderPath) in rootMappings)
            {
                try
                {
                    _scanner.SyncFolder(rootId, folderPath);
                }
                catch
                {
                    // Leave for next scan if transiently locked
                }
            }
        });

        RefreshAllViews();
    }

    public void ClearThumbnailCache() => _thumbnailService.ClearCache();

    public (int VisibleItems, int LoadedThumbnails, int CachedThumbnails, long CachedThumbBytes, int ActiveThumbJobs) GetDiagnosticCounts()
    {
        int loadedThumbnails = 0;
        foreach (var item in MediaItems)
        {
            if (item.Thumbnail is not null) loadedThumbnails++;
        }

        var (cachedCount, cachedBytes, activeJobs) = _thumbnailService.GetCacheStats();
        return (MediaItems.Count, loadedThumbnails, cachedCount, cachedBytes, activeJobs);
    }

    public void ToggleGroupExpanded(MediaGroup group, bool deferCollapseBody = false)
    {
        bool nextExpanded = !group.IsExpanded;
        group.IsExpanded = nextExpanded;
        if (nextExpanded || !deferCollapseBody)
        {
            group.IsBodyVisible = nextExpanded;
        }
        PersistCollapsedGroups();
        NotifyGroupExpansionStateChanged();
    }

    public void ToggleAllGroupsExpanded(bool deferCollapseBody = false)
    {
        if (GroupedMediaItems.Count == 0) return;

        bool shouldExpand = !AnyGroupExpanded;
        foreach (var group in GroupedMediaItems)
        {
            group.IsExpanded = shouldExpand;
            if (shouldExpand || !deferCollapseBody)
            {
                group.IsBodyVisible = shouldExpand;
            }
        }

        PersistCollapsedGroups();
        NotifyGroupExpansionStateChanged();
    }

    private void NotifyGroupExpansionStateChanged()
    {
        OnPropertyChanged(nameof(HasGroupedMediaItems));
        OnPropertyChanged(nameof(AnyGroupExpanded));
        OnPropertyChanged(nameof(ToggleAllGroupsGlyph));
        OnPropertyChanged(nameof(ToggleAllGroupsTooltip));
    }

    public string GetCollapsedGroupsSetting() =>
        string.Join('\u001F', GroupedMediaItems.Where(group => !group.IsExpanded).Select(group => group.FolderPath));

    private void PersistCollapsedGroups()
    {
        string serialized = GetCollapsedGroupsSetting();
        if (string.Equals(Settings.LastCollapsedGroups, serialized, StringComparison.Ordinal)) return;
        Settings.LastCollapsedGroups = serialized;
        ScheduleSettingsSave();
    }

    /// <param name="keepCollapsed">Re-collapse the groups the user had collapsed (matched by group key). Used after edits;
    /// a new view or grouping mode starts with every group expanded.</param>
    private void RebuildGroupedMedia(bool keepCollapsed = false)
    {
        if (_gridRefreshSuspended) return;

        HashSet<string>? collapsedKeys = null;
        if (_pendingRestoredCollapsedGroups is { Count: > 0 })
        {
            collapsedKeys = _pendingRestoredCollapsedGroups;
            _pendingRestoredCollapsedGroups = null;
        }
        else if (keepCollapsed)
        {
            collapsedKeys = GroupedMediaItems.Where(group => !group.IsExpanded).Select(group => group.FolderPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        GroupedMediaItems.Clear();
        foreach (var group in BuildGroups())
        {
            GroupedMediaItems.Add(group);
        }
        if (collapsedKeys is { Count: > 0 })
        {
            foreach (var group in GroupedMediaItems.Where(group => collapsedKeys.Contains(group.FolderPath)))
            {
                group.SetExpandedImmediate(false);
            }
        }
        else if (!keepCollapsed && !string.IsNullOrEmpty(Settings.LastCollapsedGroups))
        {
            Settings.LastCollapsedGroups = string.Empty;
            ScheduleSettingsSave();
        }
        NotifyGroupExpansionStateChanged();
    }

    /// <summary>The groups the current grouping mode makes of <see cref="MediaItems"/>: new objects, in display order. None when not grouped.</summary>
    private List<MediaGroup> BuildGroups()
    {
        var built = new List<MediaGroup>();
        if (!IsGrouped) return built;
        switch (GroupByMode)
        {
            case 1: // Dimension (4K desktop scale with XL / L / M / S badges)
            {
                var groups = MediaItems
                    .GroupBy(GetDimensionBucket)
                    .OrderBy(group => group.Key.Order);

                foreach (var group in groups)
                {
                    built.Add(new MediaGroup(group.Key.Label, group.Key.Label, string.Empty, TileSizing, group, group.Key.Badge));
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
                    built.Add(new MediaGroup(group.Key.Label, group.Key.Label, string.Empty, TileSizing, group, group.Key.Badge));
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
                    built.Add(new MediaGroup(group.Key.Label, group.Key.Label, group.Key.Glyph, TileSizing, group));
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
                    built.Add(new MediaGroup(entry.FullPath, entry.DisplayPath, "\uE8B7", TileSizing, entry.Items));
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
                    string label = StarsGroupLabel(group.Key);
                    built.Add(new MediaGroup(label, label, "\uE734", TileSizing, group));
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
                    built.Add(new MediaGroup(pair.Key, pair.Key, TagGroupGlyph, TileSizing, pair.Value));
                }

                if (untagged.Count > 0)
                {
                    built.Add(new MediaGroup(UntaggedGroupLabel, UntaggedGroupLabel, TagGroupGlyph, TileSizing, untagged));
                }
                break;
            }
        }

        return built;
    }

    /// <summary>
    /// Brings <see cref="GroupedMediaItems"/> in line with <see cref="MediaItems"/> without replacing the groups: the ones
    /// that are still there keep their place (and their collapsed state), and only the items that came or went are added or
    /// removed. A rebuild gives the page brand-new group elements to measure; with groups of very different sizes it then
    /// estimates the ones it has not seen yet, and the scroll position lands somewhere else — a long jump after something
    /// as small as one tagged file leaving the view.
    /// </summary>
    private void SyncGroupedMedia()
    {
        var fresh = BuildGroups();
        if (_pendingRestoredCollapsedGroups is { Count: > 0 })
        {
            var restored = _pendingRestoredCollapsedGroups;
            _pendingRestoredCollapsedGroups = null;
            foreach (var group in fresh.Where(group => restored.Contains(group.FolderPath)))
            {
                group.SetExpandedImmediate(false);
            }
        }
        var freshByKey = new Dictionary<string, MediaGroup>(fresh.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var group in fresh) freshByKey.TryAdd(group.FolderPath, group);

        for (int index = GroupedMediaItems.Count - 1; index >= 0; index--)
        {
            var current = GroupedMediaItems[index];
            if (!freshByKey.TryGetValue(current.FolderPath, out var wanted))
            {
                GroupedMediaItems.RemoveAt(index);   // nothing in it any more
            }
            else if (current.DisplayPath != wanted.DisplayPath || current.IconGlyph != wanted.IconGlyph || current.BadgeText != wanted.BadgeText)
            {
                // Same key, different title (e.g. the library gained a second folder, so paths now show their folder): replace
                // it, keeping whether the user had it collapsed.
                wanted.SetExpandedImmediate(current.IsExpanded);
                GroupedMediaItems.RemoveAt(index);
            }
        }

        var remaining = new Dictionary<string, MediaGroup>(GroupedMediaItems.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var group in GroupedMediaItems) remaining.TryAdd(group.FolderPath, group);

        for (int position = 0; position < fresh.Count; position++)
        {
            var wanted = fresh[position];
            if (!remaining.TryGetValue(wanted.FolderPath, out var current))
            {
                GroupedMediaItems.Insert(position, wanted);
                continue;
            }

            int at = GroupedMediaItems.IndexOf(current);
            if (at != position) GroupedMediaItems.Move(at, position);
            SyncItems(current.Items, wanted.Items);
        }
        NotifyGroupExpansionStateChanged();
    }

    /// <summary>Makes <paramref name="current"/> hold <paramref name="target"/>, in its order, touching only what differs.</summary>
    private static void SyncItems(BulkObservableCollection<MediaItemViewModel> current, IReadOnlyList<MediaItemViewModel> target)
    {
        var wanted = new HashSet<MediaItemViewModel>(target);
        int survivors = 0;
        foreach (var item in current)
        {
            if (wanted.Contains(item)) survivors++;
        }

        // Most of it is new (a rescan makes new items for every file): one reset is cheaper than a notification per item.
        if (survivors * 2 < Math.Max(current.Count, target.Count))
        {
            current.ReplaceAll(target);
            return;
        }

        SyncObservableItems(current, target, wanted);
    }

    private static void SyncObservableItems(
        ObservableCollection<MediaItemViewModel> current,
        IReadOnlyList<MediaItemViewModel> target,
        HashSet<MediaItemViewModel>? wanted = null)
    {
        wanted ??= new HashSet<MediaItemViewModel>(target);

        for (int index = current.Count - 1; index >= 0; index--)
        {
            if (!wanted.Contains(current[index])) current.RemoveAt(index);
        }

        var present = new HashSet<MediaItemViewModel>(current);
        for (int position = 0; position < target.Count; position++)
        {
            var item = target[position];
            if (position < current.Count && ReferenceEquals(current[position], item)) continue;

            if (!present.Contains(item))
            {
                current.Insert(position, item);
                present.Add(item);
                continue;
            }

            int at = position + 1;
            while (at < current.Count && !ReferenceEquals(current[at], item)) at++;
            if (at < current.Count) current.Move(at, position);
        }
    }
    private static (string Label, string Badge) GetFormatBucket(MediaItemViewModel item)
    {
        var ext = item.Model.Extension.TrimStart('.').ToUpperInvariant();
        return ext switch
        {
            "JPG" or "JPEG" => (Strings.FormatJpegImage, "JPG"),
            "PNG" => (Strings.FormatPngImage, "PNG"),
            "WEBP" => (Strings.FormatWebpImage, "WEBP"),
            "HEIC" or "HEIF" => (Strings.FormatHeicImage, "HEIC"),
            "AVIF" => (Strings.FormatAvifImage, "AVIF"),
            "TIFF" or "TIF" => (Strings.FormatTiffImage, "TIFF"),
            "BMP" => (Strings.FormatBmpImage, "BMP"),
            "GIF" => (Strings.FormatGifImage, "GIF"),
            "MP4" => (Strings.FormatMp4Video, "MP4"),
            "MOV" => (Strings.FormatQuickTimeVideo, "MOV"),
            "M4V" => (Strings.FormatM4vVideo, "M4V"),
            "" => (Strings.CommonOther, "?"),
            _ => (Strings.Format(Strings.FormatGenericFileFormat, ext), ext.Length <= 4 ? ext : ext[..4])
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
        if (longEdge <= 0) return (4, Strings.CommonUnknown, "?");
        if (longEdge > 4096) return (0, Strings.DimensionAbove4K, "XL");
        if (longEdge > 2560) return (1, Strings.Dimension4KUhd, "L");
        if (longEdge > 1280) return (2, Strings.DimensionHdQhd, "M");
        return (3, "≤ 720p", "S");
    }

    private static string FormatRelativeGroupPath(string folderPath, IReadOnlyList<RootFolder> roots, bool includeRootName)
    {
        var normalizedFolder = PathNormalizer.TrimFolder(folderPath);
        foreach (var root in roots)
        {
            var normalizedRoot = PathNormalizer.TrimFolder(root.FolderPath);
            if (normalizedFolder.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return root.DisplayName;
            }

            var prefix = PathNormalizer.AsPrefix(normalizedRoot);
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

    private void OnExternalChangesDetected(LibraryChanges changes)
    {
        // Folders first: a folder that was copied or moved in is synced as a whole (every file under it gets indexed),
        // and a folder that was moved away or deleted has its files dropped from the index.
        var syncedFolderPrefixes = new List<string>();
        foreach (var pair in changes.Folders)
        {
            try
            {
                _scanner.SyncFolder(pair.Value, pair.Key);
                syncedFolderPrefixes.Add(PathNormalizer.AsPrefix(pair.Key));
            }
            catch
            {
                // Leave it for the next scan.
            }
        }

        int fileChanges = 0;
        foreach (var pair in changes.Files)
        {
            // Already covered by the folder sync above.
            if (syncedFolderPrefixes.Any(prefix => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;

            fileChanges++;
            try
            {
                _scanner.ScanSingleFile(pair.Value, pair.Key);
            }
            catch
            {
                // Skip locked files during external writes
            }
        }

        int totalChanges = fileChanges + changes.Folders.Count;
        _thumbnailService.ClearCache();
        _dispatcher.TryEnqueue(() =>
        {
            RefreshAllViews();
            StatusMessage = Strings.Format(Strings.StatusSyncedExternalChangesFormat, totalChanges, totalChanges == 1 ? Strings.WordChangeSingular : Strings.WordChangePlural);
        });
    }

    public IMetadataService MetadataService => _metadataService;
    public LibraryDatabase Database => _database;

    public IReadOnlyList<CompareFolderPair> GetCompareHistory()
    {
        if (string.IsNullOrWhiteSpace(Settings.CompareFolderHistory)) return [];

        var pairs = new List<CompareFolderPair>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Settings.CompareFolderHistory.Split('\u001E', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split('\u001F');
            if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
            {
                string srcKey = CanonicalizeComparePool(parts[0]);
                string dstKey = CanonicalizeComparePool(parts[1]);
                if (seen.Add($"{srcKey}\u001F{dstKey}"))
                {
                    pairs.Add(new CompareFolderPair(srcKey, dstKey));
                }
            }
        }
        return pairs;
    }

    public void AddCompareHistory(string sourceFolder, string destinationFolder)
    {
        if (string.IsNullOrWhiteSpace(sourceFolder) || string.IsNullOrWhiteSpace(destinationFolder)) return;

        string canonicalSrc = CanonicalizeComparePool(sourceFolder);
        string canonicalDst = CanonicalizeComparePool(destinationFolder);
        if (string.IsNullOrEmpty(canonicalSrc) || string.IsNullOrEmpty(canonicalDst)) return;

        var existing = GetCompareHistory()
            .Where(p => !(string.Equals(p.SourceFolder, canonicalSrc, StringComparison.OrdinalIgnoreCase) &&
                          string.Equals(p.DestinationFolder, canonicalDst, StringComparison.OrdinalIgnoreCase)))
            .Take(14)
            .ToList();

        existing.Insert(0, new CompareFolderPair(canonicalSrc, canonicalDst));
        Settings.CompareFolderHistory = string.Join('\u001E', existing.Select(p => $"{p.SourceFolder}\u001F{p.DestinationFolder}"));
        _database.SaveSettings(Settings);
    }

    private static string CanonicalizeComparePool(string rawPool)
    {
        var normalized = rawPool
            .Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Select(p =>
            {
                string trimmed = p.Trim();
                try
                {
                    string full = Path.GetFullPath(trimmed);
                    string root = Path.GetPathRoot(full) ?? string.Empty;
                    return full.Length > root.Length
                        ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        : full;
                }
                catch
                {
                    return trimmed;
                }
            })
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

        return string.Join("|", normalized);
    }

    public void RemoveCompareHistory(CompareFolderPair pair)
    {
        string canonicalSrc = CanonicalizeComparePool(pair.SourceFolder);
        string canonicalDst = CanonicalizeComparePool(pair.DestinationFolder);
        var remaining = GetCompareHistory()
            .Where(p => !(string.Equals(p.SourceFolder, canonicalSrc, StringComparison.OrdinalIgnoreCase) &&
                          string.Equals(p.DestinationFolder, canonicalDst, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Settings.CompareFolderHistory = remaining.Count == 0
            ? string.Empty
            : string.Join('\u001E', remaining.Select(p => $"{p.SourceFolder}\u001F{p.DestinationFolder}"));
        _database.SaveSettings(Settings);
    }

    public void ClearCompareHistory()
    {
        if (string.IsNullOrEmpty(Settings.CompareFolderHistory)) return;
        Settings.CompareFolderHistory = string.Empty;
        _database.SaveSettings(Settings);
    }

    public void SyncComparedFilesInLibrary(IReadOnlyList<string> overwrittenFilePaths)
    {
        if (overwrittenFilePaths.Count == 0) return;

        _ = Task.Run(() =>
        {
            var roots = _database.GetRootFolders();
            if (roots.Count == 0) return;

            bool anySynced = false;
            foreach (var filePath in overwrittenFilePaths)
            {
                var root = roots.FirstOrDefault(r => PathNormalizer.IsSameOrInside(r.FolderPath, filePath));
                if (root is null) continue;

                _watcher.SuppressPathBriefly(filePath);
                try
                {
                    _scanner.ScanSingleFile(root.Id, filePath);
                    anySynced = true;
                }
                catch
                {
                    // Skip files that are temporarily locked.
                }
            }

            if (anySynced)
            {
                _thumbnailService.ClearCache();
                _dispatcher.TryEnqueue(RefreshAllViews);
            }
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
        _searchDebounceTimer.Stop();
        FlushPendingSettingsSave();
        _scanCts?.Cancel();
        _watcher.Dispose();
        _database.Dispose();
        DisposeTemporaryDatabaseFile();
    }
}
