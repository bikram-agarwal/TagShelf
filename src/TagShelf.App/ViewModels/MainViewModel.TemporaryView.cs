using TagShelf.App.Resources;
using TagShelf.App.Shell;
using TagShelf.Core.Diagnostics;
using TagShelf.Core.Models;
using TagShelf.Core.Storage;

namespace TagShelf.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly TemporaryWindowSession? _temporarySession;
    private readonly string? _tempDatabasePath;

    /// <summary>True when this window is a temporary Explorer session backed by a disposable SQLite database.</summary>
    public bool IsTemporaryView => _temporarySession is not null;

    public bool IsTemporaryFolderView => _temporarySession is { IsFolderMode: true };
    public bool IsTemporaryFilesView => _temporarySession is { IsFilesMode: true };
    public string? TemporaryFolderPath => _temporarySession?.FolderPath;
    public TemporaryWindowSession? TemporarySession => _temporarySession;

    public bool ShowWelcomeEmptyState => !HasRoots && !IsTemporaryView;

    public string TemporaryBannerTitle
    {
        get
        {
            if (_temporarySession is null) return string.Empty;
            if (_temporarySession.IsFolderMode && !string.IsNullOrEmpty(_temporarySession.FolderPath))
            {
                string folderName = Path.GetFileName(_temporarySession.FolderPath);
                if (string.IsNullOrWhiteSpace(folderName)) folderName = _temporarySession.FolderPath;
                return Strings.Format(Strings.TempViewFolderBannerTitleFormat, folderName);
            }

            if (MediaItems.Count == 1)
            {
                return Strings.Format(Strings.TempViewSingleFileBannerTitleFormat, MediaItems[0].FileName);
            }

            int count = MediaItems.Count > 0 ? MediaItems.Count : (_temporarySession.FilePaths?.Count ?? 0);
            return Strings.Format(Strings.TempViewMultiFileBannerTitleFormat, count);
        }
    }

    public string TemporaryBannerSubtitle => _temporarySession is null
        ? string.Empty
        : (_temporarySession.IsFilesMode ? Strings.TempViewFilesBannerSubtitle : Strings.TempViewFolderBannerSubtitle);

    public string TemporaryBannerGlyph => _temporarySession is { IsFilesMode: true } ? "\uE70F" : "\uE8B7";

    /// <summary>
    /// Initializes a temporary Explorer window using the real <see cref="LibraryDatabase"/>,
    /// <see cref="LibraryScanner"/>, and <see cref="LibraryWatcher"/> pipeline against the disposable session DB.
    /// </summary>
    private async Task InitializeTemporarySessionAsync()
    {
        if (_temporarySession is null) return;

        if (_temporarySession.IsFolderMode && !string.IsNullOrEmpty(_temporarySession.FolderPath))
        {
            string folderPath = _temporarySession.FolderPath;
            if (!Directory.Exists(folderPath))
            {
                StatusMessage = Strings.TempViewNoSupportedFiles;
                return;
            }

            await AddRootFolderAsync(folderPath);
            SelectFolder(folderPath, combine: false);
            NotifyTemporaryBannerChanged();
            DiagnosticLog.Info("Shell", $"Temporary folder window ready ({TotalMediaCount} item(s)).");
            return;
        }

        if (_temporarySession.IsFilesMode && _temporarySession.FilePaths is { Count: > 0 })
        {
            await LoadTemporaryFilesIntoSessionDbAsync(_temporarySession.FilePaths);
            NotifyTemporaryBannerChanged();
        }
    }

    private async Task LoadTemporaryFilesIntoSessionDbAsync(IReadOnlyList<string> filePaths)
    {
        var session = BeginScan(Strings.StatusScanningFolders);
        try
        {
            var items = await _scanner.ReadFilesAdHocAsync(filePaths, session.Token);
            if (!IsCurrentScan(session)) return;

            if (items.Count == 0)
            {
                StatusMessage = Strings.TempViewNoSupportedFiles;
                RefreshAllViews();
                return;
            }

            // Register each distinct parent folder as a root in the disposable DB (for FK + sidebar),
            // but intentionally do NOT run ScanAllRootsAsync or start LibraryWatcher so sibling files stay excluded.
            var rootIdByFolder = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                string parentDir = PathNormalizer.TrimFolder(Path.GetDirectoryName(item.FilePath) ?? string.Empty);
                if (string.IsNullOrEmpty(parentDir)) continue;
                if (!rootIdByFolder.TryGetValue(parentDir, out long rootId))
                {
                    var root = _database.AddRootFolder(parentDir);
                    rootId = root.Id;
                    rootIdByFolder[parentDir] = rootId;
                }
                item.RootFolderId = rootId;
            }

            long editVersion = _database.MetadataEditVersion;
            _database.TryUpsertScannedMedia(items, editVersion);

            ReloadRootsFromDatabase();
            _watcher.UpdateRoots([], enabled: false); // Keep quick-edit file windows strictly scoped to the selected files.
            RefreshAllViews();

            string unit = items.Count == 1 ? Strings.WordFileSingular : Strings.WordFilePlural;
            StatusMessage = Strings.Format(Strings.TempViewOpenedFilesFormat, items.Count, unit);
            DiagnosticLog.Info("Shell", $"Temporary quick-edit window ready ({items.Count} file(s)).");
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            EndScan(session);
        }
    }

    private void NotifyTemporaryBannerChanged()
    {
        OnPropertyChanged(nameof(TemporaryBannerTitle));
        OnPropertyChanged(nameof(TemporaryBannerSubtitle));
        OnPropertyChanged(nameof(TemporaryBannerGlyph));
    }

    private void DisposeTemporaryDatabaseFile()
    {
        if (!string.IsNullOrEmpty(_tempDatabasePath))
        {
            TemporaryWindowSession.DeleteTempDatabaseFiles(_tempDatabasePath);
        }
    }

    /// <summary>
    /// Ensures each file path that resides inside a configured library root is present in the index
    /// (e.g. a newly created file right-clicked from Explorer before a background scan ran).
    /// </summary>
    public async Task EnsureFilesIndexedInLibraryAsync(IReadOnlyList<string> filePaths)
    {
        if (filePaths is null || filePaths.Count == 0 || RootFolders.Count == 0) return;

        var missing = new List<(long RootId, string FilePath)>();
        foreach (string rawPath in filePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !File.Exists(rawPath)) continue;
            string fullPath = Path.GetFullPath(rawPath);
            if (MediaItems.Any(m => m.FilePath.Equals(fullPath, StringComparison.OrdinalIgnoreCase))) continue;

            string? dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(dir)) continue;
            string normalizedDir = PathNormalizer.TrimFolder(dir);

            var root = RootFolders.FirstOrDefault(r =>
            {
                string rootPath = PathNormalizer.TrimFolder(r.FolderPath);
                return normalizedDir.Equals(rootPath, StringComparison.OrdinalIgnoreCase) ||
                       normalizedDir.StartsWith(rootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            });
            if (root is not null)
            {
                missing.Add((root.Id, fullPath));
            }
        }

        if (missing.Count == 0) return;

        await Task.Run(() =>
        {
            foreach (var (rootId, path) in missing)
            {
                _scanner.ScanSingleFile(rootId, path);
            }
        });

        RefreshAllViews();
    }
}
