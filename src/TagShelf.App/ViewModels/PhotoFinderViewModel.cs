using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TagShelf.App.Resources;
using TagShelf.App.Shell;
using TagShelf.Core.Metadata;
using TagShelf.Core.Services;
using TagShelf.Core.Storage;
using Windows.Storage.Streams;

namespace TagShelf.App.ViewModels;

public sealed class PhotoFinderMatchRowViewModel : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;

    public PhotoFinderMatchRowViewModel(string targetPhotoPath, PhotoMatchResult model, bool showTargetLabel)
    {
        TargetPhotoPath = targetPhotoPath;
        TargetFileName = Path.GetFileName(targetPhotoPath);
        ShowTargetLabel = showTargetLabel;
        Model = model;
    }

    public string TargetPhotoPath { get; }
    public string TargetFileName { get; }
    public bool ShowTargetLabel { get; }
    public PhotoMatchResult Model { get; }
    public string FileName => Model.FileName;
    public string RelativePath => Model.RelativePath;
    public string SimilarityText => Model.HammingDistance == 0
        ? "100% Exact"
        : $"{Model.SimilarityPercent:0.#}% match";
    public string DimensionsAndSize => CompareDifferenceRowViewModel.FormatDimensionsAndSize(Model.Width, Model.Height, Model.FileSizeBytes);
    public string RatingText => CompareDifferenceRowViewModel.FormatRating(Model.Rating);
    public IReadOnlyList<string> Tags => Model.Tags;
    public bool IsTargetFile => Model.IsTargetFile;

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

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class PhotoFinderViewModel : INotifyPropertyChanged
{
    private const int ThumbnailPixelSize = 96;

    private readonly PhotoFinderService _finderService;
    private readonly ShellThumbnailService _thumbnailService = new();
    private readonly DispatcherQueue _dispatcher;

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _thumbnailCts;

    private string _targetPhotosSummary = string.Empty;
    private string _searchFoldersSummary = string.Empty;
    private ImageSource? _targetThumbnail;
    private bool _isSearching;
    private bool _hasResult;
    private double _progressValue;
    private string _statusText = Strings.PhotoFinderEmptyState;
    private string _cloudOnlyWarningText = string.Empty;
    private string? _errorMessage;

    public PhotoFinderViewModel(IMetadataService metadataService, LibraryDatabase? database, DispatcherQueue dispatcher)
    {
        _finderService = new PhotoFinderService(metadataService, database);
        _dispatcher = dispatcher;
    }

    public ObservableCollection<string> TargetPhotos { get; } = [];
    public ObservableCollection<string> SearchFolders { get; } = [];
    public ObservableCollection<PhotoFinderMatchRowViewModel> Matches { get; } = [];

    public string TargetPhotosSummary
    {
        get => _targetPhotosSummary;
        private set
        {
            if (string.Equals(_targetPhotosSummary, value, StringComparison.Ordinal)) return;
            _targetPhotosSummary = value;
            OnPropertyChanged();
        }
    }

    public string SearchFoldersSummary
    {
        get => _searchFoldersSummary;
        private set
        {
            if (string.Equals(_searchFoldersSummary, value, StringComparison.Ordinal)) return;
            _searchFoldersSummary = value;
            OnPropertyChanged();
        }
    }

    public bool HasTargetPhoto => TargetPhotos.Count > 0;
    public bool HasSearchFolders => SearchFolders.Count > 0;

    public ImageSource? TargetThumbnail
    {
        get => _targetThumbnail;
        private set
        {
            if (ReferenceEquals(_targetThumbnail, value)) return;
            _targetThumbnail = value;
            OnPropertyChanged();
        }
    }

    public bool CanSearch => !IsSearching && TargetPhotos.Count > 0 && SearchFolders.Count > 0;

    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (_isSearching == value) return;
            _isSearching = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSearch));
        }
    }

    public bool HasResult
    {
        get => _hasResult;
        private set
        {
            if (_hasResult == value) return;
            _hasResult = value;
            OnPropertyChanged();
        }
    }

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

    public void AddTargetPhotos(IEnumerable<string> paths)
    {
        bool addedAny = false;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string full = Path.GetFullPath(path);
            if (!TargetPhotos.Any(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase)))
            {
                TargetPhotos.Add(full);
                addedAny = true;
            }
        }

        if (addedAny)
        {
            TargetPhotosSummary = TargetPhotos.Count switch
            {
                0 => string.Empty,
                1 => TargetPhotos[0],
                _ => $"{TargetPhotos.Count:N0} photos selected"
            };
            OnPropertyChanged(nameof(HasTargetPhoto));
            OnPropertyChanged(nameof(CanSearch));
            _ = LoadTargetThumbnailAsync(TargetPhotos[0]);
        }
    }

    public void RemoveTargetPhoto(string path)
    {
        var existing = TargetPhotos.FirstOrDefault(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (existing is null) return;
        TargetPhotos.Remove(existing);
        TargetPhotosSummary = TargetPhotos.Count switch
        {
            0 => string.Empty,
            1 => TargetPhotos[0],
            _ => $"{TargetPhotos.Count:N0} photos selected"
        };
        OnPropertyChanged(nameof(HasTargetPhoto));
        OnPropertyChanged(nameof(CanSearch));
        _ = LoadTargetThumbnailAsync(TargetPhotos.FirstOrDefault() ?? string.Empty);
    }

    public void ClearTargetPhotos()
    {
        TargetPhotos.Clear();
        TargetPhotosSummary = string.Empty;
        TargetThumbnail = null;
        OnPropertyChanged(nameof(HasTargetPhoto));
        OnPropertyChanged(nameof(CanSearch));
    }

    public void AddSearchFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        string full = Path.GetFullPath(folderPath);
        if (!SearchFolders.Any(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase)))
        {
            SearchFolders.Add(full);
            SearchFoldersSummary = SearchFolders.Count switch
            {
                0 => string.Empty,
                1 => SearchFolders[0],
                _ => $"{SearchFolders.Count:N0} folders selected"
            };
            OnPropertyChanged(nameof(HasSearchFolders));
            OnPropertyChanged(nameof(CanSearch));
        }
    }

    public void RemoveSearchFolder(string folderPath)
    {
        var existing = SearchFolders.FirstOrDefault(f => string.Equals(f, folderPath, StringComparison.OrdinalIgnoreCase));
        if (existing is null) return;
        SearchFolders.Remove(existing);
        SearchFoldersSummary = SearchFolders.Count switch
        {
            0 => string.Empty,
            1 => SearchFolders[0],
            _ => $"{SearchFolders.Count:N0} folders selected"
        };
        OnPropertyChanged(nameof(HasSearchFolders));
        OnPropertyChanged(nameof(CanSearch));
    }

    public void ClearSearchFolders()
    {
        SearchFolders.Clear();
        SearchFoldersSummary = string.Empty;
        OnPropertyChanged(nameof(HasSearchFolders));
        OnPropertyChanged(nameof(CanSearch));
    }

    public async Task FindAsync()
    {
        if (!CanSearch) return;

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = new CancellationTokenSource();

        ErrorMessage = null;
        CloudOnlyWarningText = string.Empty;
        IsSearching = true;
        ProgressValue = 0;
        StatusText = "Scanning photos…";

        try
        {
            var progress = new Progress<PhotoFindProgress>(p =>
            {
                if (p.TotalFiles > 0)
                {
                    ProgressValue = (double)p.ProcessedFiles / p.TotalFiles * 100.0;
                    StatusText = $"{p.ProcessedFiles:N0} / {p.TotalFiles:N0} — {p.CurrentFileName}";
                }
            });

            var summary = await _finderService.FindBatchMatchesAsync(TargetPhotos.ToList(), SearchFolders.ToList(), progress, token);
            token.ThrowIfCancellationRequested();

            Matches.Clear();
            bool multiTarget = summary.TargetPhotoPaths.Count > 1;
            foreach (var targetPath in summary.TargetPhotoPaths)
            {
                if (!summary.MatchesByTargetPath.TryGetValue(targetPath, out var list)) continue;
                foreach (var match in list)
                {
                    Matches.Add(new PhotoFinderMatchRowViewModel(targetPath, match, multiTarget));
                }
            }

            HasResult = true;
            ProgressValue = 100;
            StatusText = summary.CacheHitCount > 0
                ? $"Found {Matches.Count:N0} match(es) across {summary.ScannedPhotoCount:N0} photo(s) ({summary.CacheHitCount:N0} from cache)."
                : $"Found {Matches.Count:N0} match(es) across {summary.ScannedPhotoCount:N0} photo(s).";

            if (summary.CloudOnlySkippedCount > 0)
            {
                CloudOnlyWarningText = Strings.Format(Strings.CompareCloudWarningFormat, summary.CloudOnlySkippedCount);
            }

            _ = LoadMatchThumbnailsAsync(Matches.ToList(), _thumbnailCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Cancelled.
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusText = ex.Message;
        }
        finally
        {
            IsSearching = false;
        }
    }

    public void EnsureThumbnailLoaded(PhotoFinderMatchRowViewModel row)
    {
        var token = _thumbnailCts?.Token ?? CancellationToken.None;
        if (token.IsCancellationRequested || row.Thumbnail is not null) return;
        _ = LoadSingleMatchThumbnailAsync(row, token);
    }

    public void Cleanup()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;

        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;

        _thumbnailService.ClearCache();
    }

    private async Task LoadTargetThumbnailAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            TargetThumbnail = null;
            return;
        }

        var image = await LoadThumbnailWithFallbackAsync(path, CancellationToken.None);
        _dispatcher.TryEnqueue(() => TargetThumbnail = image);
    }

    private async Task LoadMatchThumbnailsAsync(IReadOnlyList<PhotoFinderMatchRowViewModel> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return;

        await Parallel.ForEachAsync(
            rows,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 6,
                CancellationToken = cancellationToken
            },
            async (row, token) => await LoadSingleMatchThumbnailAsync(row, token));
    }

    private async Task LoadSingleMatchThumbnailAsync(PhotoFinderMatchRowViewModel row, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || row.Thumbnail is not null) return;
        try
        {
            var image = await LoadThumbnailWithFallbackAsync(row.Model.FilePath, cancellationToken);
            if (image is not null && !cancellationToken.IsCancellationRequested)
            {
                _dispatcher.TryEnqueue(() => row.Thumbnail = image);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled.
        }
        catch
        {
            // Ignore thumbnail load failures.
        }
    }

    private async Task<ImageSource?> LoadThumbnailWithFallbackAsync(string filePath, CancellationToken cancellationToken)
    {
        var image = await _thumbnailService.GetThumbnailAsync(
            filePath,
            ThumbnailPixelSize,
            isCloudOnly: false,
            _dispatcher,
            isVideo: false,
            cancellationToken);

        if (image is not null || cancellationToken.IsCancellationRequested) return image;

        var completion = new TaskCompletionSource<ImageSource?>();
        _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested || !File.Exists(filePath))
                {
                    completion.TrySetResult(null);
                    return;
                }

                byte[] bytes = await Task.Run(() => File.ReadAllBytes(filePath), cancellationToken);
                using var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(bytes);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }

                stream.Seek(0);
                var bitmap = new BitmapImage { DecodePixelWidth = ThumbnailPixelSize };
                await bitmap.SetSourceAsync(stream);
                completion.TrySetResult(bitmap);
            }
            catch
            {
                completion.TrySetResult(null);
            }
        });
        return await completion.Task;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
