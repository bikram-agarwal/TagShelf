using System.Diagnostics;
using TagShelf.Core.Diagnostics;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Storage;

namespace TagShelf.Core.Scanning;

/// <summary>What a scan did to the index. <see cref="IndexChanged"/> is false for a scan that found everything as it was.</summary>
public readonly record struct ScanResult(int AddedOrUpdated, int Removed)
{
    public bool IndexChanged => AddedOrUpdated > 0 || Removed > 0;
    public static ScanResult operator +(ScanResult a, ScanResult b) => new(a.AddedOrUpdated + b.AddedOrUpdated, a.Removed + b.Removed);
}

public sealed class LibraryScanner
{
    private const int BatchSize = 200;

    private static readonly int MetadataReadParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    private readonly LibraryDatabase _database;
    private readonly IMetadataService _metadataService;

    public LibraryScanner(LibraryDatabase database, IMetadataService metadataService)
    {
        _database = database;
        _metadataService = metadataService;
    }

    public async Task<ScanResult> ScanAllRootsAsync(IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var total = default(ScanResult);
        var roots = _database.GetRootFolders();
        DiagnosticLog.Info("Scanner", $"Starting scan across {roots.Count} root folder(s).");
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rootResult = await ScanRootAsync(root, progress, cancellationToken);
            total += rootResult;
            DiagnosticLog.Verbose("Scanner", $"Root #{root.Id} scan finished: +{rootResult.AddedOrUpdated} updated, -{rootResult.Removed} removed.");
        }
        stopwatch.Stop();
        DiagnosticLog.Info("Scanner", $"Scan completed in {stopwatch.ElapsedMilliseconds} ms: +{total.AddedOrUpdated} added/updated, -{total.Removed} removed.");
        return total;
    }

    public Task<ScanResult> ScanRootAsync(RootFolder root, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ScanTreeSync(root, root.FolderPath, progress, cancellationToken), cancellationToken);
    }

    public void ScanSingleFile(long rootFolderId, string filePath)
    {
        if (!File.Exists(filePath))
        {
            _database.DeleteMediaByPaths([filePath]);
            return;
        }

        var extension = Path.GetExtension(filePath);
        if (!SupportedMediaFormats.IsSupported(extension)) return;

        var info = new FileInfo(filePath);
        bool isCloudOnly = OneDriveHelper.IsCloudOnlyPlaceholder(info.Attributes);
        var metadata = _metadataService.ReadMetadata(filePath, isCloudOnly);
        var (fileIssue, fileIssueDetail) = MediaFileHealthService.Inspect(filePath, isCloudOnly);

        var item = new MediaItem
        {
            RootFolderId = rootFolderId,
            FilePath = info.FullName,
            FileName = info.Name,
            Extension = extension.ToLowerInvariant(),
            Kind = SupportedMediaFormats.GetKind(extension),
            FileSizeBytes = info.Length,
            CreationTimeUtc = info.CreationTimeUtc,
            LastWriteTimeUtc = info.LastWriteTimeUtc,
            DateTakenUtc = metadata.DateTakenUtc,
            Width = metadata.Width,
            Height = metadata.Height,
            DurationSeconds = metadata.DurationSeconds,
            IsCloudOnly = isCloudOnly,
            Rating = metadata.Rating,
            Tags = metadata.Tags.ToList(),
            FileIssue = fileIssue,
            FileIssueDetail = fileIssueDetail
        };

        _database.UpsertMediaBatch([item]);
    }

    /// <summary>
    /// Brings the index in line with one folder inside a root after the folder itself was created, renamed, moved or
    /// deleted (a file watcher reports those as a single folder event, not as events for the files inside).
    /// </summary>
    public void SyncFolder(long rootFolderId, string folderPath)
    {
        // A removed root has nothing to sync. A root whose folder is missing (an unplugged drive, say) is left exactly
        // as it is, the same way a full scan treats it, so a temporary absence never empties the library.
        var rootPath = _database.GetRootFolderPath(rootFolderId);
        if (rootPath is null || !Directory.Exists(rootPath)) return;

        if (!IsInside(rootPath, folderPath)) return;

        if (!Directory.Exists(folderPath))
        {
            // Deleted, or moved/renamed away: whatever was indexed underneath is gone from here.
            _database.DeleteMediaUnderFolder(folderPath);
            return;
        }

        ScanTreeSync(new RootFolder { Id = rootFolderId, FolderPath = rootPath }, folderPath, progress: null, CancellationToken.None);
    }

    private static bool IsInside(string rootPath, string path) => PathNormalizer.IsSameOrInside(rootPath, path);

    /// <summary>
    /// Reads one file's metadata and turns it into an index row. Null when the file is open in another process right now:
    /// indexing it as "no tags, 0x0" would stamp those blanks with its current size and date, so later scans would treat
    /// them as up to date and never read the real values. It is left out (or at its previous entry) and the next scan
    /// picks it up.
    /// </summary>
    private MediaItem? ReadItem(long rootFolderId, FileInfo info)
    {
        bool isCloudOnly = OneDriveHelper.IsCloudOnlyPlaceholder(info.Attributes);

        MediaMetadata metadata;
        try
        {
            metadata = _metadataService.ReadMetadata(info.FullName, isCloudOnly);
        }
        catch (FileInUseException)
        {
            return null;
        }
        catch
        {
            metadata = new MediaMetadata([], null, 0, 0, 0);
        }

        var extension = info.Extension.ToLowerInvariant();
        var (fileIssue, fileIssueDetail) = MediaFileHealthService.Inspect(info.FullName, isCloudOnly);
        return new MediaItem
        {
            RootFolderId = rootFolderId,
            FilePath = info.FullName,
            FileName = info.Name,
            Extension = extension,
            Kind = SupportedMediaFormats.GetKind(extension),
            FileSizeBytes = info.Length,
            CreationTimeUtc = info.CreationTimeUtc,
            LastWriteTimeUtc = info.LastWriteTimeUtc,
            DateTakenUtc = metadata.DateTakenUtc,
            Width = metadata.Width,
            Height = metadata.Height,
            DurationSeconds = metadata.DurationSeconds,
            IsCloudOnly = isCloudOnly,
            Rating = metadata.Rating,
            Tags = metadata.Tags.ToList(),
            FileIssue = fileIssue,
            FileIssueDetail = fileIssueDetail
        };
    }

    /// <summary>
    /// Indexes everything under <paramref name="scanPath"/> (the root itself for a full scan, or a folder inside it):
    /// adds new files, re-reads changed ones, and drops index rows for files that no longer exist there.
    /// </summary>
    private ScanResult ScanTreeSync(RootFolder root, string scanPath, IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(scanPath))
        {
            return default;
        }

        bool isFullRoot = string.Equals(
            PathNormalizer.TrimFolder(scanPath),
            PathNormalizer.TrimFolder(root.FolderPath),
            StringComparison.OrdinalIgnoreCase);

        var existingStamps = _database.GetIndexedFileStamps(root.Id);
        if (!isFullRoot)
        {
            // Only this folder's rows may be compared with what is on disk; everything else must be left alone.
            var folderPrefix = PathNormalizer.AsPrefix(scanPath);
            foreach (var path in existingStamps.Keys.Where(key => !key.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                existingStamps.Remove(path);
            }
        }

        var discoveredFiles = new List<FileInfo>();

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden
        };

        // DirectoryInfo.EnumerateFiles hands back FileInfo objects already filled from the directory listing, so size,
        // dates and attributes cost nothing more. (Directory.EnumerateFiles + new FileInfo(path) looked every file up
        // a second time.)
        foreach (var info in new DirectoryInfo(scanPath).EnumerateFiles("*", enumerationOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SupportedMediaFormats.IsSupported(info.Extension)) continue;
            discoveredFiles.Add(info);
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toRead = new List<FileInfo>();

        foreach (var info in discoveredFiles)
        {
            seenPaths.Add(info.FullName);
            bool isCloudOnly = OneDriveHelper.IsCloudOnlyPlaceholder(info.Attributes);

            if (existingStamps.TryGetValue(info.FullName, out var stamp) &&
                string.Equals(stamp.FilePath, info.FullName, StringComparison.Ordinal) &&
                stamp.SizeBytes == info.Length &&
                stamp.LastWriteTicks == info.LastWriteTimeUtc.Ticks &&
                stamp.IsCloudOnly == isCloudOnly)
            {
                continue; // Unchanged — skip metadata read
            }

            toRead.Add(info);
        }

        var removedPaths = existingStamps.Keys.Where(path => !seenPaths.Contains(path)).ToList();
        if (removedPaths.Count > 0)
        {
            _database.DeleteMediaByPaths(removedPaths);
        }

        int processed = discoveredFiles.Count - toRead.Count;
        int addedOrUpdated = 0;

        progress?.Report(new ScanProgress(processed, discoveredFiles.Count, addedOrUpdated, removedPaths.Count, root.DisplayName));

        // Reading a file's properties is mostly waiting (disk, a cloud placeholder, a slow share), so a few files are read
        // at once. The rows of one batch are kept in directory order and stored together.
        var readOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = MetadataReadParallelism,
            CancellationToken = cancellationToken
        };

        for (int start = 0; start < toRead.Count; start += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int count = Math.Min(BatchSize, toRead.Count - start);
            var read = new MediaItem?[count];
            int batchStart = start;
            Parallel.For(0, count, readOptions, index => read[index] = ReadItem(root.Id, toRead[batchStart + index]));

            var batch = read.OfType<MediaItem>().ToList();
            processed += count;
            addedOrUpdated += batch.Count;

            // False means the root was removed while this scan was running: there is nothing left to scan into.
            if (batch.Count > 0 && !_database.UpsertMediaBatch(batch)) return new ScanResult(addedOrUpdated, removedPaths.Count);
            progress?.Report(new ScanProgress(processed, discoveredFiles.Count, addedOrUpdated, removedPaths.Count, root.DisplayName));
        }

        if (isFullRoot)
        {
            _database.UpdateRootLastScanned(root.Id, DateTime.UtcNow);
        }
        progress?.Report(new ScanProgress(discoveredFiles.Count, discoveredFiles.Count, addedOrUpdated, removedPaths.Count, root.DisplayName));
        return new ScanResult(addedOrUpdated, removedPaths.Count);
    }
}
