using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using TagShelf.App.Resources;
using TagShelf.App.Shell;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;

namespace TagShelf.App.ViewModels;

public enum CompareResultTab
{
    Differences,
    Ambiguous,
    MissingInSource,
    FoundElsewhere,
    Same
}

public sealed record CompareTagPill(string Name, bool IsUniqueToSide);

public abstract class CompareRowBase : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
        }
    }

    public abstract string ThumbnailFilePath { get; }
    public abstract bool ThumbnailIsCloudOnly { get; }
    public abstract bool ThumbnailIsVideo { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class CompareDifferenceRowViewModel : CompareRowBase
{
    private bool _isCopying;
    private ImageSource? _sourceThumbnail;
    private ImageSource? _destinationThumbnail;

    public CompareDifferenceRowViewModel(CompareDifferenceItem model)
    {
        Model = model;

        var onlySource = new HashSet<string>(model.OnlyInSourceTags, StringComparer.OrdinalIgnoreCase);
        var onlyDest = new HashSet<string>(model.OnlyInDestinationTags, StringComparer.OrdinalIgnoreCase);

        SourceTags = model.Source.Tags
            .Select(tag => new CompareTagPill(tag, onlySource.Contains(tag)))
            .ToList();
        DestinationTags = model.Destination.Tags
            .Select(tag => new CompareTagPill(tag, onlyDest.Contains(tag)))
            .ToList();
    }

    public CompareDifferenceItem Model { get; }
    public string FileName => Model.Destination.FileName;
    public string SourceRelativePath => Model.Source.RelativePath;
    public string DestinationRelativePath => Model.Destination.RelativePath;
    public string SourceRatingText => FormatRating(Model.Source.Rating);
    public string DestinationRatingText => FormatRating(Model.Destination.Rating);
    public bool IsSourceRatingHigher => Model.RatingDiffers && Model.Source.Rating > Model.Destination.Rating;
    public bool IsDestinationRatingHigher => Model.RatingDiffers && Model.Destination.Rating > Model.Source.Rating;
    public string SourceDimensionsAndSize => FormatDimensionsAndSize(Model.Source.Width, Model.Source.Height, Model.Source.FileSizeBytes);
    public string DestinationDimensionsAndSize => FormatDimensionsAndSize(Model.Destination.Width, Model.Destination.Height, Model.Destination.FileSizeBytes);
    public IReadOnlyList<CompareTagPill> SourceTags { get; }
    public IReadOnlyList<CompareTagPill> DestinationTags { get; }
    public bool HasNoSourceTags => SourceTags.Count == 0;
    public bool HasNoDestinationTags => DestinationTags.Count == 0;
    public bool IsAmbiguousSourceMatch => Model.IsAmbiguousSourceMatch;
    public string AmbiguousBadgeText => Strings.Format(Strings.CompareAmbiguousBadgeFormat, Model.SourceMatchCount);

    public ImageSource? SourceThumbnail
    {
        get => _sourceThumbnail;
        set
        {
            if (ReferenceEquals(_sourceThumbnail, value)) return;
            _sourceThumbnail = value;
            OnPropertyChanged();
        }
    }

    public ImageSource? DestinationThumbnail
    {
        get => _destinationThumbnail;
        set
        {
            if (ReferenceEquals(_destinationThumbnail, value)) return;
            _destinationThumbnail = value;
            OnPropertyChanged();
        }
    }

    public bool IsCopying
    {
        get => _isCopying;
        set
        {
            if (_isCopying == value) return;
            _isCopying = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCopy));
        }
    }

    public bool CanCopy => !IsCopying;

    public override string ThumbnailFilePath => Model.Destination.FilePath;
    public override bool ThumbnailIsCloudOnly => Model.Destination.IsCloudOnly;
    public override bool ThumbnailIsVideo => Model.Destination.Kind == MediaKind.Video;

    internal static string FormatRating(int rating)
    {
        if (rating <= 0) return Strings.CompareUnrated;
        int clamped = Math.Clamp(rating, 1, 5);
        return new string('★', clamped) + new string('☆', 5 - clamped);
    }

    internal static string FormatDimensionsAndSize(int width, int height, long bytes)
    {
        string size = bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
            < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.#} MB",
            _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB"
        };
        return width > 0 && height > 0 ? $"{width} × {height} · {size}" : size;
    }
}

public sealed class CompareSameRowViewModel : CompareRowBase
{
    public CompareSameRowViewModel(CompareSameItem model)
    {
        Model = model;
    }

    public CompareSameItem Model { get; }
    public string FileName => Model.Destination.FileName;
    public string RelativePath => Model.Destination.RelativePath;
    public string SubfolderPath => Path.GetDirectoryName(Model.Destination.RelativePath) ?? string.Empty;
    public bool HasSubfolderPath => !string.IsNullOrEmpty(SubfolderPath);
    public string RatingText => CompareDifferenceRowViewModel.FormatRating(Model.Destination.Rating);
    public string DimensionsAndSize => CompareDifferenceRowViewModel.FormatDimensionsAndSize(Model.Destination.Width, Model.Destination.Height, Model.Destination.FileSizeBytes);
    public IReadOnlyList<string> Tags => Model.Destination.Tags;
    public bool HasNoTags => Tags.Count == 0;
    public bool IsAmbiguousSourceMatch => Model.IsAmbiguousSourceMatch;
    public string AmbiguousBadgeText => Strings.Format(Strings.CompareAmbiguousBadgeFormat, Model.SourceMatchCount);

    public override string ThumbnailFilePath => Model.Destination.FilePath;
    public override bool ThumbnailIsCloudOnly => Model.Destination.IsCloudOnly;
    public override bool ThumbnailIsVideo => Model.Destination.Kind == MediaKind.Video;
}

public sealed class CompareNotFoundRowViewModel : CompareRowBase
{
    private CompareNotFoundItem _model;
    private string? _overrideSearchFolder;
    private IReadOnlyList<PhotoMatchResult>? _cachedMatches;

    public CompareNotFoundRowViewModel(CompareNotFoundItem model)
    {
        _model = model;
    }

    public CompareNotFoundItem Model => _model;
    public string FileName => _model.Destination.FileName;
    public string RelativePath => _model.Destination.RelativePath;
    public string SubfolderPath => Path.GetDirectoryName(_model.Destination.RelativePath) ?? string.Empty;
    public bool HasSubfolderPath => !string.IsNullOrEmpty(SubfolderPath);
    public string RatingText => CompareDifferenceRowViewModel.FormatRating(_model.Destination.Rating);
    public string DimensionsAndSize => CompareDifferenceRowViewModel.FormatDimensionsAndSize(_model.Destination.Width, _model.Destination.Height, _model.Destination.FileSizeBytes);
    public IReadOnlyList<string> Tags => _model.Destination.Tags;
    public bool HasNoTags => Tags.Count == 0;
    public bool IsPhoto => _model.Destination.Kind == MediaKind.Photo;

    public void UpdateDestination(CompareFileEntry updated)
    {
        _model = new CompareNotFoundItem(updated);
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(RelativePath));
    }

    public string? OverrideSearchFolder
    {
        get => _overrideSearchFolder;
        set
        {
            if (string.Equals(_overrideSearchFolder, value, StringComparison.Ordinal)) return;
            _overrideSearchFolder = value;
            _cachedMatches = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasOverrideFolder));
            OnPropertyChanged(nameof(OverrideFolderDisplay));
            OnPropertyChanged(nameof(FindButtonText));
        }
    }

    public IReadOnlyList<PhotoMatchResult>? CachedMatches
    {
        get => _cachedMatches;
        set
        {
            _cachedMatches = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FindButtonText));
            OnPropertyChanged(nameof(HasPendingSelection));
        }
    }

    public bool HasPendingSelection => CachedMatches is { Count: > 1 };

    public string FindButtonText => CachedMatches switch
    {
        { Count: > 1 } list => $"Select ({list.Count})",
        { Count: 0 } => "No match",
        _ => Strings.CompareFindButton
    };

    public bool HasOverrideFolder => !string.IsNullOrWhiteSpace(OverrideSearchFolder);
    public string OverrideFolderDisplay => HasOverrideFolder
        ? Path.GetFileName(OverrideSearchFolder!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } name
            ? name
            : OverrideSearchFolder!
        : string.Empty;

    public override string ThumbnailFilePath => Model.Destination.FilePath;
    public override bool ThumbnailIsCloudOnly => Model.Destination.IsCloudOnly;
    public override bool ThumbnailIsVideo => Model.Destination.Kind == MediaKind.Video;
}

public sealed class CompareFoundElsewhereRowViewModel : CompareRowBase
{
    public CompareFoundElsewhereRowViewModel(
        CompareFileEntry destination,
        PhotoMatchResult matchedSource)
    {
        Destination = destination;
        MatchedSource = matchedSource;

        var sourceEntry = new CompareFileEntry(
            matchedSource.FilePath,
            matchedSource.RelativePath,
            matchedSource.FileName,
            MediaKind.Photo,
            matchedSource.FileSizeBytes,
            matchedSource.Width,
            matchedSource.Height,
            matchedSource.LastWriteTimeUtc,
            IsCloudOnly: false,
            matchedSource.Rating,
            matchedSource.Tags,
            matchedSource.Version);

        var sourceTagSet = new HashSet<string>(sourceEntry.Tags, StringComparer.OrdinalIgnoreCase);
        var destTagSet = new HashSet<string>(destination.Tags, StringComparer.OrdinalIgnoreCase);
        var onlyInSource = sourceEntry.Tags.Where(t => !destTagSet.Contains(t)).ToList();
        var onlyInDest = destination.Tags.Where(t => !sourceTagSet.Contains(t)).ToList();
        var commonTags = sourceEntry.Tags.Where(t => destTagSet.Contains(t)).ToList();
        bool ratingDiffers = sourceEntry.Rating != destination.Rating;

        Diff = new CompareDifferenceRowViewModel(new CompareDifferenceItem(
            sourceEntry,
            destination,
            onlyInSource,
            onlyInDest,
            commonTags,
            ratingDiffers,
            IsAmbiguousSourceMatch: false,
            SourceMatchCount: 1));
    }

    public CompareFileEntry Destination { get; }
    public PhotoMatchResult MatchedSource { get; }
    public CompareDifferenceRowViewModel Diff { get; }
    public string FileName => Destination.FileName;
    public string SimilarityText => $"{MatchedSource.SimilarityPercent:0.#}% match";
    public bool HasDifference =>
        Diff.Model.RatingDiffers ||
        Diff.Model.OnlyInSourceTags.Count > 0 ||
        Diff.Model.OnlyInDestinationTags.Count > 0;

    public override string ThumbnailFilePath => Destination.FilePath;
    public override bool ThumbnailIsCloudOnly => Destination.IsCloudOnly;
    public override bool ThumbnailIsVideo => Destination.Kind == MediaKind.Video;
}

public sealed class CompareViewModel : INotifyPropertyChanged
{
    private const int ThumbnailPixelSize = 96;

    private readonly FolderCompareService _compareService;
    private readonly PhotoFinderService _photoFinderService;
    private readonly LibraryDatabase? _database;
    private readonly ResultThumbnailService _thumbnailService;
    private readonly Action<IReadOnlyList<string>> _syncLibraryFiles;
    private readonly Func<IReadOnlyList<CompareFolderPair>> _getHistory;
    private readonly Action<string, string> _addHistory;
    private readonly Action<CompareFolderPair> _removeHistory;
    private readonly Action _clearHistory;

    private string[] _comparedSources = [];
    private string[] _comparedDestinations = [];
    private bool PoolsMatchResults =>
        SourceFolders.SequenceEqual(_comparedSources, StringComparer.OrdinalIgnoreCase) &&
        DestinationFolders.SequenceEqual(_comparedDestinations, StringComparer.OrdinalIgnoreCase);

    private string _unreadableWarningText = string.Empty;
    private CancellationTokenSource? _compareCts;

    private string _sourceFolderPath = string.Empty;
    private string _destinationFolderPath = string.Empty;
    private string _notFoundSearchRootPath = string.Empty;
    private bool _isComparing;
    private bool _isFindingNotFound;
    private bool _isBulkCopying;
    private bool _hasResult;
    private double _progressValue;
    private double _findAllProgressValue;
    private string _statusText = Strings.CompareEmptyState;
    private string _findAllStatusText = string.Empty;
    private string _cloudOnlyWarningText = string.Empty;
    private string _ambiguousWarningText = string.Empty;
    private string? _errorMessage;
    private CompareResultTab _activeTab = CompareResultTab.Differences;
    private int _selectedNotFoundCount;

    public CompareViewModel(
        IMetadataService metadataService,
        LibraryDatabase? database,
        DispatcherQueue dispatcher,
        Action<IReadOnlyList<string>> syncLibraryFiles,
        Func<IReadOnlyList<CompareFolderPair>> getHistory,
        Action<string, string> addHistory,
        Action<CompareFolderPair> removeHistory,
        Action clearHistory)
    {
        _compareService = new FolderCompareService(metadataService, database);
        _photoFinderService = new PhotoFinderService(metadataService, database);
        _database = database;
        _thumbnailService = new ResultThumbnailService(dispatcher, preferLocalPhoto: true);
        _syncLibraryFiles = syncLibraryFiles;
        _getHistory = getHistory;
        _addHistory = addHistory;
        _removeHistory = removeHistory;
        _clearHistory = clearHistory;
    }

    public IReadOnlyList<CompareFolderPair> GetHistoryPairs() => _getHistory();

    public void RemoveHistoryPair(CompareFolderPair pair) => _removeHistory(pair);

    public void SelectHistoryPair(CompareFolderPair pair)
    {
        ClearSourceFolders();
        foreach (var src in pair.SourceFolder.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            AddSourceFolder(src);
        }

        ClearDestinationFolders();
        foreach (var dst in pair.DestinationFolder.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            AddDestinationFolder(dst);
        }
    }

    public void ClearHistory() => _clearHistory();

    public ObservableCollection<CompareDifferenceRowViewModel> Differences { get; } = [];
    public ObservableCollection<CompareDifferenceRowViewModel> AmbiguousRows { get; } = [];
    public ObservableCollection<CompareSameRowViewModel> SameFiles { get; } = [];
    public ObservableCollection<CompareNotFoundRowViewModel> NotFoundFiles { get; } = [];
    public ObservableCollection<CompareFoundElsewhereRowViewModel> FoundElsewhereDifferences { get; } = [];
    public ObservableCollection<CompareFoundElsewhereRowViewModel> FoundElsewhereSame { get; } = [];
    public ObservableCollection<string> SourceFolders { get; } = [];
    public ObservableCollection<string> DestinationFolders { get; } = [];
    public ObservableCollection<string> NotFoundSearchFolders { get; } = [];

    public bool HasSourceFolders => SourceFolders.Count > 0;
    public bool HasNoSourceFolders => SourceFolders.Count == 0;
    public bool HasDestinationFolders => DestinationFolders.Count > 0;
    public bool HasNoDestinationFolders => DestinationFolders.Count == 0;

    public CompareResultTab ActiveTab
    {
        get => _activeTab;
        set
        {
            if (_activeTab == value) return;
            _activeTab = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsDifferencesTab));
            OnPropertyChanged(nameof(IsAmbiguousTab));
            OnPropertyChanged(nameof(IsMissingTab));
            OnPropertyChanged(nameof(IsFoundElsewhereTab));
            OnPropertyChanged(nameof(IsSameTab));
        }
    }

    public bool IsDifferencesTab => ActiveTab == CompareResultTab.Differences;
    public bool IsAmbiguousTab => ActiveTab == CompareResultTab.Ambiguous;
    public bool IsMissingTab => ActiveTab == CompareResultTab.MissingInSource;
    public bool IsFoundElsewhereTab => ActiveTab == CompareResultTab.FoundElsewhere;
    public bool IsSameTab => ActiveTab == CompareResultTab.Same;

    public int SelectedNotFoundCount
    {
        get => _selectedNotFoundCount;
        set
        {
            if (_selectedNotFoundCount == value) return;
            _selectedNotFoundCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedNotFound));
            OnPropertyChanged(nameof(SelectedNotFoundSummary));
            OnPropertyChanged(nameof(FindActionButtonText));
        }
    }

    public bool HasSelectedNotFound => SelectedNotFoundCount > 0;
    public string SelectedNotFoundSummary => $"{SelectedNotFoundCount:N0} selected";
    public string FindActionButtonText => HasSelectedNotFound ? Strings.CompareFindSelectedButton : Strings.CompareFindAllButton;

    public void AddSourceFolder(string folderPath) => AddPoolFolder(SourceFolders, folderPath, isSource: true);
    public void RemoveSourceFolder(string folderPath) => RemovePoolFolder(SourceFolders, folderPath, isSource: true);
    public void ClearSourceFolders() => ClearPoolFolders(SourceFolders, isSource: true);

    public void AddDestinationFolder(string folderPath) => AddPoolFolder(DestinationFolders, folderPath, isSource: false);
    public void RemoveDestinationFolder(string folderPath) => RemovePoolFolder(DestinationFolders, folderPath, isSource: false);
    public void ClearDestinationFolders() => ClearPoolFolders(DestinationFolders, isSource: false);

    private void AddPoolFolder(ObservableCollection<string> pool, string folderPath, bool isSource)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        string full = Path.GetFullPath(folderPath);
        if (!pool.Any(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase)))
        {
            pool.Add(full);
            UpdatePoolDisplay(pool, isSource);
        }
    }

    private void RemovePoolFolder(ObservableCollection<string> pool, string folderPath, bool isSource)
    {
        var existing = pool.FirstOrDefault(f => string.Equals(f, folderPath, StringComparison.OrdinalIgnoreCase));
        if (existing is null) return;
        pool.Remove(existing);
        UpdatePoolDisplay(pool, isSource);
    }

    private void ClearPoolFolders(ObservableCollection<string> pool, bool isSource)
    {
        if (pool.Count == 0) return;
        pool.Clear();
        UpdatePoolDisplay(pool, isSource);
    }

    private void UpdatePoolDisplay(ObservableCollection<string> pool, bool isSource)
    {
        string summary = pool.Count switch
        {
            0 => string.Empty,
            1 => pool[0],
            _ => $"{pool.Count:N0} folders selected"
        };

        if (isSource)
        {
            SourceFolderPath = summary;
            OnPropertyChanged(nameof(HasSourceFolders));
            OnPropertyChanged(nameof(HasNoSourceFolders));
        }
        else
        {
            DestinationFolderPath = summary;
            OnPropertyChanged(nameof(HasDestinationFolders));
            OnPropertyChanged(nameof(HasNoDestinationFolders));
        }
        OnPropertyChanged(nameof(CanCompare));
        OnPropertyChanged(nameof(CanBulkCopy));
    }

    public string NotFoundSearchRootPath
    {
        get => _notFoundSearchRootPath;
        set
        {
            if (string.Equals(_notFoundSearchRootPath, value, StringComparison.Ordinal)) return;
            _notFoundSearchRootPath = value;
            OnPropertyChanged();
        }
    }

    public void AddNotFoundSearchFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        string full = Path.GetFullPath(folderPath);
        if (!NotFoundSearchFolders.Any(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase)))
        {
            NotFoundSearchFolders.Add(full);
            UpdateNotFoundSearchRootDisplay();
        }
    }

    public void RemoveNotFoundSearchFolder(string folderPath)
    {
        var existing = NotFoundSearchFolders.FirstOrDefault(f => string.Equals(f, folderPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            NotFoundSearchFolders.Remove(existing);
            UpdateNotFoundSearchRootDisplay();
        }
    }

    public void ClearNotFoundSearchFolders()
    {
        NotFoundSearchFolders.Clear();
        UpdateNotFoundSearchRootDisplay();
    }

    private void UpdateNotFoundSearchRootDisplay()
    {
        NotFoundSearchRootPath = NotFoundSearchFolders.Count switch
        {
            0 => string.Empty,
            1 => NotFoundSearchFolders[0],
            _ => $"{NotFoundSearchFolders.Count} folders selected"
        };
        OnPropertyChanged(nameof(HasNotFoundSearchFolders));
    }

    public string SourceFolderPath
    {
        get => _sourceFolderPath;
        set
        {
            if (string.Equals(_sourceFolderPath, value, StringComparison.Ordinal)) return;
            _sourceFolderPath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCompare));
        }
    }

    public string DestinationFolderPath
    {
        get => _destinationFolderPath;
        set
        {
            if (string.Equals(_destinationFolderPath, value, StringComparison.Ordinal)) return;
            _destinationFolderPath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCompare));
        }
    }

    public bool CanCompare =>
        !IsComparing &&
        !IsBulkCopying &&
        !IsCopyingRow &&
        SourceFolders.Count > 0 &&
        DestinationFolders.Count > 0 &&
        !(SourceFolders.Count == 1 &&
          DestinationFolders.Count == 1 &&
          string.Equals(SourceFolders[0], DestinationFolders[0], StringComparison.OrdinalIgnoreCase));

    public bool IsComparing
    {
        get => _isComparing;
        private set
        {
            if (_isComparing == value) return;
            _isComparing = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCompare));
        }
    }

    public bool IsBulkCopying
    {
        get => _isBulkCopying;
        private set
        {
            if (_isBulkCopying == value) return;
            _isBulkCopying = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCompare));
            OnPropertyChanged(nameof(CanBulkCopy));
        }
    }

    public bool IsFindingNotFound
    {
        get => _isFindingNotFound;
        private set
        {
            if (_isFindingNotFound == value) return;
            _isFindingNotFound = value;
            OnPropertyChanged();
        }
    }

    public double FindAllProgressValue
    {
        get => _findAllProgressValue;
        private set
        {
            if (Math.Abs(_findAllProgressValue - value) < 0.1) return;
            _findAllProgressValue = value;
            OnPropertyChanged();
        }
    }

    public string FindAllStatusText
    {
        get => _findAllStatusText;
        private set
        {
            if (string.Equals(_findAllStatusText, value, StringComparison.Ordinal)) return;
            _findAllStatusText = value;
            OnPropertyChanged();
        }
    }

    public bool HasNotFoundSearchFolders => NotFoundSearchFolders.Count > 0;

    public bool HasResult
    {
        get => _hasResult;
        private set
        {
            if (_hasResult == value) return;
            _hasResult = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowEmptyState));
        }
    }

    public bool ShowEmptyState => !HasResult && !IsComparing;

    public double ProgressValue
    {
        get => _progressValue;
        private set
        {
            if (Math.Abs(_progressValue - value) < 0.1) return;
            _progressValue = value;
            OnPropertyChanged();
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (string.Equals(_statusText, value, StringComparison.Ordinal)) return;
            _statusText = value;
            OnPropertyChanged();
        }
    }

    public string CloudOnlyWarningText
    {
        get => _cloudOnlyWarningText;
        private set
        {
            if (string.Equals(_cloudOnlyWarningText, value, StringComparison.Ordinal)) return;
            _cloudOnlyWarningText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCloudOnlyWarning));
        }
    }

    public bool HasCloudOnlyWarning => !string.IsNullOrEmpty(CloudOnlyWarningText);

    public string UnreadableWarningText
    {
        get => _unreadableWarningText;
        private set
        {
            if (string.Equals(_unreadableWarningText, value, StringComparison.Ordinal)) return;
            _unreadableWarningText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasUnreadableWarning));
        }
    }

    public bool HasUnreadableWarning => !string.IsNullOrEmpty(UnreadableWarningText);

    public string AmbiguousWarningText
    {
        get => _ambiguousWarningText;
        private set
        {
            if (string.Equals(_ambiguousWarningText, value, StringComparison.Ordinal)) return;
            _ambiguousWarningText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasAmbiguousWarning));
        }
    }

    public bool HasAmbiguousWarning => !string.IsNullOrEmpty(AmbiguousWarningText);

    public string? ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (string.Equals(_errorMessage, value, StringComparison.Ordinal)) return;
            _errorMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public string DifferencesHeader => Strings.Format(Strings.CompareSectionDifferencesFormat, Differences.Count);
    public string AmbiguousHeader => Strings.Format(Strings.CompareSectionAmbiguousFormat, AmbiguousRows.Count);
    public string SameHeader => Strings.Format(Strings.CompareSectionSameFormat, SameFiles.Count);
    public string NotFoundHeader => Strings.Format(Strings.CompareSectionNotFoundFormat, NotFoundFiles.Count);
    public string FoundElsewhereHeader => Strings.Format(Strings.CompareSectionFoundElsewhereFormat, FoundElsewhereDifferences.Count + FoundElsewhereSame.Count);
    public string FoundElsewhereDiffHeader => Strings.Format(Strings.CompareSectionDifferencesFormat, FoundElsewhereDifferences.Count);
    public string FoundElsewhereSameHeader => Strings.Format(Strings.CompareSectionSameFormat, FoundElsewhereSame.Count);
    public bool HasDifferences => Differences.Count > 0;
    public bool HasAmbiguousRows => AmbiguousRows.Count > 0;
    public bool HasSameFiles => SameFiles.Count > 0;
    public bool HasNotFoundFiles => NotFoundFiles.Count > 0;
    public bool HasFoundElsewhereFiles => FoundElsewhereDifferences.Count > 0 || FoundElsewhereSame.Count > 0;
    private bool IsCopyingRow { get; set; }
    public bool CanBulkCopy => Differences.Count > 0 && !IsBulkCopying && !IsComparing && !IsCopyingRow && PoolsMatchResults;

    public void SwapFolders()
    {
        var src = SourceFolders.ToList();
        var dst = DestinationFolders.ToList();
        ClearSourceFolders();
        foreach (var path in dst) AddSourceFolder(path);
        ClearDestinationFolders();
        foreach (var path in src) AddDestinationFolder(path);
    }

    public async Task RunCompareAsync()
    {
        if (!CanCompare) return;

        _compareCts?.Cancel();
        _compareCts?.Dispose();
        _compareCts = new CancellationTokenSource();
        var token = _compareCts.Token;

        _thumbnailService.Clear();

        ErrorMessage = null;
        CloudOnlyWarningText = string.Empty;
        UnreadableWarningText = string.Empty;
        AmbiguousWarningText = string.Empty;
        IsComparing = true;
        ProgressValue = 0;
        StatusText = "Scanning folders…";

        try
        {
            _addHistory(string.Join("|", SourceFolders), string.Join("|", DestinationFolders));

            var progress = new Progress<CompareProgress>(p =>
            {
                if (p.TotalFiles > 0)
                {
                    ProgressValue = (double)p.ProcessedFiles / p.TotalFiles * 100.0;
                    StatusText = $"{p.ProcessedFiles:N0} / {p.TotalFiles:N0} — {p.StatusText}";
                }
            });

            var sourceFolders = SourceFolders.ToArray();
            var destinationFolders = DestinationFolders.ToArray();
            var result = await _compareService.CompareAsync(sourceFolders, destinationFolders, progress, token);
            token.ThrowIfCancellationRequested();

            _comparedSources = sourceFolders;
            _comparedDestinations = destinationFolders;
            Differences.Clear();
            AmbiguousRows.Clear();
            SameFiles.Clear();
            NotFoundFiles.Clear();
            FoundElsewhereDifferences.Clear();
            FoundElsewhereSame.Clear();

            if (NotFoundSearchFolders.Count == 0 && SourceFolders.Count > 0)
            {
                foreach (var src in SourceFolders)
                {
                    AddNotFoundSearchFolder(src);
                }
            }

            foreach (var diff in result.Differences)
                Differences.Add(new CompareDifferenceRowViewModel(diff));

            foreach (var amb in result.AmbiguousMatches)
            {
                foreach (var srcMatch in amb.SourceMatches)
                {
                    var sourceTagSet = new HashSet<string>(srcMatch.Tags, StringComparer.OrdinalIgnoreCase);
                    var destTagSet = new HashSet<string>(amb.Destination.Tags, StringComparer.OrdinalIgnoreCase);
                    var diffItem = new CompareDifferenceItem(
                        srcMatch,
                        amb.Destination,
                        srcMatch.Tags.Where(t => !destTagSet.Contains(t)).ToList(),
                        amb.Destination.Tags.Where(t => !sourceTagSet.Contains(t)).ToList(),
                        srcMatch.Tags.Where(t => destTagSet.Contains(t)).ToList(),
                        srcMatch.Rating != amb.Destination.Rating,
                        IsAmbiguousSourceMatch: true,
                        SourceMatchCount: amb.SourceMatches.Count);
                    AmbiguousRows.Add(new CompareDifferenceRowViewModel(diffItem));
                }
            }

            foreach (var same in result.Same)
                SameFiles.Add(new CompareSameRowViewModel(same));

            foreach (var notFound in result.NotFound)
                NotFoundFiles.Add(new CompareNotFoundRowViewModel(notFound));

            HasResult = true;
            ProgressValue = 100;
            UpdateSummaryLine(result.CacheHitCount);

            ActiveTab = Differences.Count > 0
                ? CompareResultTab.Differences
                : AmbiguousRows.Count > 0
                    ? CompareResultTab.Ambiguous
                    : NotFoundFiles.Count > 0
                        ? CompareResultTab.MissingInSource
                        : CompareResultTab.Differences;

            if (result.CloudOnlyFileCount > 0)
                CloudOnlyWarningText = Strings.Format(Strings.CompareCloudWarningFormat, result.CloudOnlyFileCount);

            if (result.UnreadableFileCount > 0)
                UnreadableWarningText = Strings.Format(Strings.CompareUnreadableWarningFormat, result.UnreadableFileCount);

            NotifySectionCountsChanged();

        }
        catch (OperationCanceledException)
        {
            // Cancelled by a newer compare or window close.
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusText = ex.Message;
        }
        finally
        {
            IsComparing = false;
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(CanBulkCopy));
        }
    }

    public async Task CopyRowAsync(CompareDifferenceRowViewModel row, bool sourceToDestination)
    {
        if (IsCopyingRow || IsBulkCopying || IsComparing || !Differences.Concat(AmbiguousRows).Contains(row)) return;
        if (!PoolsMatchResults)
        {
            ErrorMessage = Strings.CompareFoldersChanged;
            return;
        }
        row.IsCopying = true;
        IsCopyingRow = true;
        OnPropertyChanged(nameof(CanCompare));
        OnPropertyChanged(nameof(CanBulkCopy));
        ErrorMessage = null;

        try
        {
            var transfer = CreateOverwrite(row.Model, sourceToDestination);
            await Task.Run(transfer.Copy);

            string toPath = transfer.DestinationPath;
            _database?.DeleteCompareMetadataCache(new[] { toPath });
            _syncLibraryFiles(new[] { toPath });
            MoveDifferenceToSame(row, sourceToDestination);
            InvalidateConflictingRows(toPath);
            InvalidateResultThumbnails();
            NotifySectionCountsChanged();
            StatusText = $"Copied {row.FileName} ({(sourceToDestination ? "Source → Dest" : "Dest → Source")}).";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to copy '{row.FileName}': {ex.Message}";
        }
        finally
        {
            row.IsCopying = false;
            IsCopyingRow = false;
            OnPropertyChanged(nameof(CanCompare));
            OnPropertyChanged(nameof(CanBulkCopy));
        }
    }

    public async Task CopyFoundElsewhereRowAsync(CompareFoundElsewhereRowViewModel row, bool sourceToDestination)
    {
        if (IsCopyingRow || IsBulkCopying || IsComparing || !FoundElsewhereDifferences.Contains(row)) return;
        if (!PoolsMatchResults)
        {
            ErrorMessage = Strings.CompareFoldersChanged;
            return;
        }
        row.Diff.IsCopying = true;
        IsCopyingRow = true;
        OnPropertyChanged(nameof(CanCompare));
        OnPropertyChanged(nameof(CanBulkCopy));
        ErrorMessage = null;

        try
        {
            var transfer = CreateOverwrite(row.Diff.Model, sourceToDestination);
            await Task.Run(transfer.Copy);
            string toPath = transfer.DestinationPath;
            _database?.DeleteCompareMetadataCache(new[] { toPath });
            _syncLibraryFiles(new[] { toPath });

            FoundElsewhereDifferences.Remove(row);
            FoundElsewhereSame.Remove(row);
            InvalidateConflictingRows(toPath);

            var winningEntry = sourceToDestination ? row.Diff.Model.Source : row.Diff.Model.Destination;
            var updatedSource = row.Diff.Model.Source with { Rating = winningEntry.Rating, Tags = winningEntry.Tags };
            var updatedDest = row.Diff.Model.Destination with { Rating = winningEntry.Rating, Tags = winningEntry.Tags };
            var updatedMatch = row.MatchedSource with
            {
                Rating = winningEntry.Rating,
                Tags = winningEntry.Tags
            };

            FoundElsewhereSame.Insert(0, new CompareFoundElsewhereRowViewModel(
                updatedDest,
                updatedMatch));

            InvalidateResultThumbnails();
            NotifySectionCountsChanged();
            StatusText = $"Copied {row.FileName} ({(sourceToDestination ? "Source → Dest" : "Dest → Source")}).";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to copy '{row.FileName}': {ex.Message}";
        }
        finally
        {
            row.Diff.IsCopying = false;
            IsCopyingRow = false;
            OnPropertyChanged(nameof(CanCompare));
            OnPropertyChanged(nameof(CanBulkCopy));
        }
    }

    public async Task CopyAllAsync(IReadOnlyList<CompareDifferenceRowViewModel> snapshot, bool sourceToDestination)
    {
        if (!CanBulkCopy || !Differences.SequenceEqual(snapshot)) return;
        IsBulkCopying = true;
        ErrorMessage = null;

        var overwrittenPaths = new List<string>(snapshot.Count);
        var succeededRows = new List<CompareDifferenceRowViewModel>(snapshot.Count);

        try
        {
            var transfers = snapshot.Select(row => CreateOverwrite(row.Model, sourceToDestination)).ToList();
            await Task.Run(() => CompareFileTransfer.ValidateBatch(transfers));
            for (int index = 0; index < snapshot.Count; index++)
            {
                var row = snapshot[index];
                var transfer = transfers[index];
                row.IsCopying = true;
                try
                {
                    await Task.Run(transfer.Copy);
                    overwrittenPaths.Add(transfer.DestinationPath);
                    succeededRows.Add(row);
                }
                catch (Exception ex)
                {
                    ErrorMessage = $"Failed to copy '{row.FileName}': {ex.Message}";
                }
                finally
                {
                    row.IsCopying = false;
                }
            }

            foreach (var row in succeededRows)
            {
                MoveDifferenceToSame(row, sourceToDestination);
            }

            if (overwrittenPaths.Count > 0)
            {
                _database?.DeleteCompareMetadataCache(overwrittenPaths);
                _syncLibraryFiles(overwrittenPaths);
                InvalidateResultThumbnails();
            }

            NotifySectionCountsChanged();
            StatusText = $"Copied {succeededRows.Count:N0} of {snapshot.Count:N0} file(s).";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBulkCopying = false;
        }
    }

    internal event Action? ResultThumbnailsInvalidated;

    private void InvalidateResultThumbnails()
    {
        _thumbnailService.Clear();
        ResultThumbnailsInvalidated?.Invoke();
    }

    public void Cleanup()
    {
        _compareCts?.Cancel();
        _compareCts?.Dispose();
        _compareCts = null;

        _thumbnailService.Clear();
    }

    private void MoveDifferenceToSame(CompareDifferenceRowViewModel row, bool sourceToDestination)
    {
        Differences.Remove(row);
        AmbiguousRows.Remove(row);

        var winningEntry = sourceToDestination ? row.Model.Source : row.Model.Destination;
        var updatedSource = row.Model.Source with { Rating = winningEntry.Rating, Tags = winningEntry.Tags };
        var updatedDest = row.Model.Destination with { Rating = winningEntry.Rating, Tags = winningEntry.Tags };
        var sameModel = new CompareSameItem(
            updatedSource,
            updatedDest,
            row.Model.IsAmbiguousSourceMatch,
            row.Model.SourceMatchCount);

        SameFiles.Insert(0, new CompareSameRowViewModel(sameModel));
    }

    private static CompareFileTransfer CreateOverwrite(CompareDifferenceItem pair, bool sourceToDestination)
    {
        var source = sourceToDestination ? pair.Source : pair.Destination;
        var target = sourceToDestination ? pair.Destination : pair.Source;
        if (!target.Version.HasValue) throw new IOException("The target could not be verified. Run Compare again.");
        return new CompareFileTransfer(source.FilePath, source.Version, target.FilePath, target.Version);
    }

    private void InvalidateConflictingRows(string changedPath)
    {
        foreach (var item in Differences.Concat(AmbiguousRows).ToList())
        {
            if (HasEndpoint(item.Model, changedPath))
            {
                Differences.Remove(item);
                AmbiguousRows.Remove(item);
            }
        }
        foreach (var item in FoundElsewhereDifferences.ToList())
        {
            if (HasEndpoint(item.Diff.Model, changedPath)) FoundElsewhereDifferences.Remove(item);
        }
    }

    private static bool HasEndpoint(CompareDifferenceItem pair, string path)
        => string.Equals(pair.Source.FilePath, path, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(pair.Destination.FilePath, path, StringComparison.OrdinalIgnoreCase);

    internal async Task<(ImageSource? Left, ImageSource? Right)> LoadThumbnailsAsync(CompareRowBase row, CancellationToken token)
    {
        var diff = (row as CompareFoundElsewhereRowViewModel)?.Diff ?? row as CompareDifferenceRowViewModel;
        if (diff is null)
        {
            var thumbnail = await LoadThumbnailForPathAsync(row.ThumbnailFilePath, row.ThumbnailIsCloudOnly, row.ThumbnailIsVideo, token)
                .ConfigureAwait(false);
            return (thumbnail, null);
        }

        var source = diff.Model.Source;
        var destination = diff.Model.Destination;
        var left = LoadThumbnailForPathAsync(source.FilePath, source.IsCloudOnly, source.Kind == MediaKind.Video, token);
        var right = LoadThumbnailForPathAsync(destination.FilePath, destination.IsCloudOnly, destination.Kind == MediaKind.Video, token);
        var thumbnails = await Task.WhenAll(left, right).ConfigureAwait(false);
        return (thumbnails[0], thumbnails[1]);
    }

    internal static void SetThumbnails(CompareRowBase row, (ImageSource? Left, ImageSource? Right) thumbnails)
    {
        var diff = (row as CompareFoundElsewhereRowViewModel)?.Diff ?? row as CompareDifferenceRowViewModel;
        if (diff is null)
        {
            row.Thumbnail = thumbnails.Left;
        }
        else
        {
            diff.SourceThumbnail = thumbnails.Left;
            diff.DestinationThumbnail = thumbnails.Right;
        }
    }

    public Task<PhotoBatchFindSummary> FindMatchesForNotFoundRowAsync(
        CompareNotFoundRowViewModel row,
        IReadOnlyList<string> searchFolders,
        IProgress<PhotoFindProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return _photoFinderService.FindBatchMatchesAsync(new[] { row.Model.Destination.FilePath }, searchFolders, progress, cancellationToken);
    }

    public async Task<(int AutoMoved, int NeedsSelection, int NotMatched)> FindAllNotFoundAsync(
        IReadOnlyList<string> defaultSearchFolders,
        IReadOnlyList<CompareNotFoundRowViewModel>? targetRows = null,
        CancellationToken cancellationToken = default)
    {
        var sourceRows = targetRows is { Count: > 0 } ? targetRows : NotFoundFiles.ToList();
        var photoRows = sourceRows.Where(r => r.IsPhoto).ToList();
        if (photoRows.Count == 0) return (0, 0, 0);

        IsFindingNotFound = true;
        FindAllProgressValue = 0;
        FindAllStatusText = $"Searching {photoRows.Count:N0} photo(s)…";
        ErrorMessage = null;
        int autoMoved = 0;
        int needsSelection = 0;
        int notMatched = 0;

        try
        {
            var groups = photoRows.GroupBy(
                r => string.IsNullOrWhiteSpace(r.OverrideSearchFolder) ? string.Empty : Path.GetFullPath(r.OverrideSearchFolder!),
                StringComparer.OrdinalIgnoreCase);

            foreach (var group in groups)
            {
                var folders = string.IsNullOrEmpty(group.Key)
                    ? defaultSearchFolders
                    : new[] { group.Key };
                if (folders.Count == 0) continue;

                var rowsInGroup = group.ToList();
                var targetPaths = rowsInGroup.Select(r => r.Model.Destination.FilePath).ToList();

                var progress = new Progress<PhotoFindProgress>(p =>
                {
                    if (p.TotalFiles > 0)
                    {
                        FindAllProgressValue = (double)p.ProcessedFiles / p.TotalFiles * 100.0;
                        FindAllStatusText = $"Finding {targetPaths.Count:N0} photo(s): {p.ProcessedFiles:N0} / {p.TotalFiles:N0} — {p.CurrentFileName}";
                    }
                });

                var summary = await _photoFinderService.FindBatchMatchesAsync(targetPaths, folders, progress, cancellationToken);

                foreach (var row in rowsInGroup)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string fullTarget = Path.GetFullPath(row.Model.Destination.FilePath);
                    var matches = summary.MatchesByTargetPath.TryGetValue(fullTarget, out var found) ? found : [];
                    if (matches.Count == 1)
                    {
                        MoveNotFoundToFoundElsewhere(row, matches[0]);
                        autoMoved++;
                    }
                    else if (matches.Count > 1)
                    {
                        row.CachedMatches = matches;
                        needsSelection++;
                    }
                    else
                    {
                        row.CachedMatches = [];
                        notMatched++;
                    }
                }
            }

            FindAllStatusText = $"Find All complete: {autoMoved:N0} matched, {needsSelection:N0} need selection, {notMatched:N0} not found.";
            return (autoMoved, needsSelection, notMatched);
        }
        finally
        {
            IsFindingNotFound = false;
            FindAllProgressValue = 100;
        }
    }

    public Task<ImageSource?> LoadThumbnailForPathAsync(string filePath, bool isCloudOnly, bool isVideo, CancellationToken cancellationToken = default)
    {
        return _thumbnailService.GetAsync(filePath, ThumbnailPixelSize, isCloudOnly, isVideo, cancellationToken);
    }

    public void MoveNotFoundToFoundElsewhere(
        CompareNotFoundRowViewModel row,
        PhotoMatchResult match)
    {
        if (!NotFoundFiles.Remove(row)) return;
        var vm = new CompareFoundElsewhereRowViewModel(
            row.Model.Destination,
            match);

        if (vm.HasDifference)
        {
            FoundElsewhereDifferences.Insert(0, vm);
        }
        else
        {
            FoundElsewhereSame.Insert(0, vm);
        }
        NotifySectionCountsChanged();
    }

    public async Task RenameNotFoundRowAsync(CompareNotFoundRowViewModel row, string newFileName)
    {
        string trimmed = newFileName.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ArgumentException("Filename cannot be empty.", nameof(newFileName));

        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Filename contains invalid characters.", nameof(newFileName));

        if (!PoolsMatchResults) throw new IOException(Strings.CompareFoldersChanged);
        string currentPath = row.Model.Destination.FilePath;
        string directory = Path.GetDirectoryName(currentPath)
            ?? throw new InvalidOperationException("Cannot determine parent folder.");
        string currentExt = Path.GetExtension(currentPath);
        if (!Path.HasExtension(trimmed))
        {
            trimmed += currentExt;
        }

        string newPath = Path.Combine(directory, trimmed);
        if (string.Equals(currentPath, newPath, StringComparison.Ordinal)) return;

        if (!string.Equals(currentPath, newPath, StringComparison.OrdinalIgnoreCase) && File.Exists(newPath))
            throw new IOException($"A file named '{trimmed}' already exists in this folder.");

        await Task.Run(() =>
        {
            if (row.Model.Destination.Version != FileVersion.Capture(currentPath))
                throw new IOException(Strings.CompareFoldersChanged);
            File.Move(currentPath, newPath);
        });

        string newRelative = DestinationFolders.Count == 1
            ? Path.GetRelativePath(DestinationFolders[0], newPath)
            : trimmed;

        row.UpdateDestination(row.Model.Destination with
        {
            FilePath = newPath,
            FileName = Path.GetFileName(newPath),
            RelativePath = newRelative,
            Version = FileVersion.Capture(newPath)
        });

        _database?.DeleteCompareMetadataCache(new[] { currentPath, newPath });
        _syncLibraryFiles(new[] { newPath });
        StatusText = $"Renamed to '{Path.GetFileName(newPath)}'.";
    }

    public async Task DeleteNotFoundRowAsync(CompareNotFoundRowViewModel row)
    {
        string filePath = row.Model.Destination.FilePath;
        await Task.Run(() =>
        {
            if (File.Exists(filePath))
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    filePath,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
        });

        NotFoundFiles.Remove(row);
        NotifySectionCountsChanged();
        StatusText = $"Moved '{row.FileName}' to Recycle Bin.";
    }

    private CompareFileTransfer CreateMissingFileTransfer(CompareNotFoundRowViewModel row)
    {
        if (!PoolsMatchResults) throw new IOException(Strings.CompareFoldersChanged);
        if (SourceFolders.Count == 0 || !Directory.Exists(SourceFolders[0]))
            throw new DirectoryNotFoundException("Source folder is not selected.");

        var entry = row.Model.Destination;
        var target = Path.GetFullPath(Path.Combine(SourceFolders[0], entry.RelativePath));
        if (!PathNormalizer.IsSameOrInside(SourceFolders[0], target))
            throw new IOException("The target is outside the selected source folder.");

        return new CompareFileTransfer(entry.FilePath, entry.Version, target, DestinationVersion: null);
    }

    public async Task CopyNotFoundRowToSourceAsync(CompareNotFoundRowViewModel row)
    {
        var transfer = CreateMissingFileTransfer(row);
        await Task.Run(transfer.Copy);

        _database?.DeleteCompareMetadataCache(new[] { transfer.DestinationPath });
        _syncLibraryFiles(new[] { transfer.DestinationPath });

        NotFoundFiles.Remove(row);
        var sourceEntry = row.Model.Destination with { FilePath = transfer.DestinationPath };
        SameFiles.Insert(0, new CompareSameRowViewModel(
            new CompareSameItem(sourceEntry, row.Model.Destination, IsAmbiguousSourceMatch: false, SourceMatchCount: 1)));
        NotifySectionCountsChanged();
        StatusText = $"Copied '{row.FileName}' to source.";
    }

    public async Task MoveNotFoundRowToSourceAsync(CompareNotFoundRowViewModel row)
    {
        var transfer = CreateMissingFileTransfer(row);
        await Task.Run(transfer.MoveNew);

        _database?.DeleteCompareMetadataCache(new[] { transfer.SourcePath, transfer.DestinationPath });
        _syncLibraryFiles(new[] { transfer.SourcePath, transfer.DestinationPath });

        NotFoundFiles.Remove(row);
        NotifySectionCountsChanged();
        StatusText = $"Moved '{row.FileName}' to source.";
    }

    public async Task CopyNotFoundRowsToSourceAsync(IReadOnlyList<CompareNotFoundRowViewModel> rows)
    {
        if (rows.Count == 0) return;
        var transfers = rows.Select(CreateMissingFileTransfer).ToList();
        await Task.Run(() => CompareFileTransfer.ValidateBatch(transfers));
        foreach (var row in rows.ToList())
        {
            await CopyNotFoundRowToSourceAsync(row);
        }
        UpdateSummaryLine();
    }

    public async Task MoveNotFoundRowsToSourceAsync(IReadOnlyList<CompareNotFoundRowViewModel> rows)
    {
        if (rows.Count == 0) return;
        var transfers = rows.Select(CreateMissingFileTransfer).ToList();
        await Task.Run(() => CompareFileTransfer.ValidateBatch(transfers));
        foreach (var row in rows.ToList())
        {
            await MoveNotFoundRowToSourceAsync(row);
        }
        UpdateSummaryLine();
    }

    public async Task DeleteNotFoundRowsAsync(IReadOnlyList<CompareNotFoundRowViewModel> rows)
    {
        if (rows.Count == 0) return;
        foreach (var row in rows.ToList())
        {
            await DeleteNotFoundRowAsync(row);
        }
        UpdateSummaryLine();
    }

    public void UpdateSummaryLine(int cacheHitCount = 0)
    {
        var parts = new List<string>
        {
            $"{Differences.Count:N0} {(Differences.Count == 1 ? "difference" : "differences")}",
            $"{NotFoundFiles.Count:N0} missing in source",
            $"{SameFiles.Count:N0} identical"
        };
        if (AmbiguousRows.Count > 0)
        {
            parts.Insert(1, $"{AmbiguousRows.Count:N0} multi-match");
        }
        if (FoundElsewhereDifferences.Count + FoundElsewhereSame.Count > 0)
        {
            parts.Add($"{FoundElsewhereDifferences.Count + FoundElsewhereSame.Count:N0} found elsewhere");
        }
        string line = string.Join(" • ", parts);
        StatusText = cacheHitCount > 0 ? $"{line} ({cacheHitCount:N0} cached)" : line;
    }

    private void NotifySectionCountsChanged()
    {
        OnPropertyChanged(nameof(DifferencesHeader));
        OnPropertyChanged(nameof(AmbiguousHeader));
        OnPropertyChanged(nameof(SameHeader));
        OnPropertyChanged(nameof(NotFoundHeader));
        OnPropertyChanged(nameof(FoundElsewhereHeader));
        OnPropertyChanged(nameof(FoundElsewhereDiffHeader));
        OnPropertyChanged(nameof(FoundElsewhereSameHeader));
        OnPropertyChanged(nameof(HasDifferences));
        OnPropertyChanged(nameof(HasAmbiguousRows));
        OnPropertyChanged(nameof(HasSameFiles));
        OnPropertyChanged(nameof(HasNotFoundFiles));
        OnPropertyChanged(nameof(HasFoundElsewhereFiles));
        OnPropertyChanged(nameof(CanBulkCopy));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
