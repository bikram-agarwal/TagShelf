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
    private readonly INtfsUsnJournal _usnJournal;

    public LibraryScanner(LibraryDatabase database, IMetadataService metadataService)
        : this(database, metadataService, NtfsUsnJournal.Instance)
    {
    }

    internal LibraryScanner(LibraryDatabase database, IMetadataService metadataService, INtfsUsnJournal usnJournal)
    {
        _database = database;
        _metadataService = metadataService;
        _usnJournal = usnJournal;
    }

    public async Task<ScanResult> ScanAllRootsAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool forceFullScan = false)
    {
        var stopwatch = Stopwatch.StartNew();
        var total = default(ScanResult);
        var roots = _database.GetRootFolders();
        DiagnosticLog.Info("Scanner", $"Starting {(forceFullScan ? "full " : string.Empty)}scan across {roots.Count} root folder(s).");
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rootResult = await ScanRootAsync(root, progress, cancellationToken, forceFullScan);
            total += rootResult;
            DiagnosticLog.Verbose("Scanner", $"Root #{root.Id} scan finished: +{rootResult.AddedOrUpdated} updated, -{rootResult.Removed} removed.");
        }
        stopwatch.Stop();
        DiagnosticLog.Info("Scanner", $"Scan completed in {stopwatch.ElapsedMilliseconds} ms: +{total.AddedOrUpdated} added/updated, -{total.Removed} removed.");
        return total;
    }

    public Task<ScanResult> ScanRootAsync(
        RootFolder root,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool forceFullScan = false)
    {
        return Task.Run(() => ScanRootSync(root, progress, cancellationToken, forceFullScan), cancellationToken);
    }

    public void ScanSingleFile(long rootFolderId, string filePath)
    {
        if (!SupportedMediaFormats.IsSupported(Path.GetExtension(filePath))) return;

        while (true)
        {
            long editVersion = _database.MetadataEditVersion;
            var info = new FileInfo(filePath);
            if (!info.Exists)
            {
                _database.DeleteMediaByPaths([filePath]);
                return;
            }

            var item = ReadItem(rootFolderId, info, skipUnreadable: false);
            if (item is null || _database.TryUpsertScannedMedia([item], editVersion).HasValue) return;
        }
    }

    /// <summary>
    /// Reads supported media files from <paramref name="folderPath"/> directly into memory without modifying
    /// <see cref="LibraryDatabase"/>. Used by Explorer "Open in TagShelf" temporary folder browsing.
    /// </summary>
    public Task<List<MediaItem>> ScanDirectoryAdHocAsync(
        string folderPath,
        bool includeSubfolders,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var results = new List<MediaItem>();
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            {
                return results;
            }

            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = includeSubfolders,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
            };

            var fileInfos = new List<FileInfo>();
            try
            {
                foreach (string path in Directory.EnumerateFiles(folderPath, "*", enumOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!SupportedMediaFormats.IsSupported(Path.GetExtension(path))) continue;
                    try
                    {
                        var info = new FileInfo(path);
                        if (info.Exists) fileInfos.Add(info);
                    }
                    catch { }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return results;
            }

            if (fileInfos.Count == 0) return results;

            var read = new MediaItem?[fileInfos.Count];
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = MetadataReadParallelism,
                CancellationToken = cancellationToken
            };
            Parallel.For(0, fileInfos.Count, parallelOptions, index =>
            {
                read[index] = ReadItem(rootFolderId: 0, fileInfos[index], skipUnreadable: true);
            });

            foreach (var item in read)
            {
                if (item is not null) results.Add(item);
            }
            return results;
        }, cancellationToken);
    }

    /// <summary>
    /// Reads specific media files directly into memory without modifying <see cref="LibraryDatabase"/>.
    /// Used by Explorer "Edit with TagShelf" for files outside the library.
    /// </summary>
    public Task<List<MediaItem>> ReadFilesAdHocAsync(
        IReadOnlyList<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var results = new List<MediaItem>();
            if (filePaths is null || filePaths.Count == 0) return results;

            var fileInfos = new List<FileInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawPath in filePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                try
                {
                    string fullPath = Path.GetFullPath(rawPath);
                    if (!seen.Add(fullPath)) continue;
                    if (!SupportedMediaFormats.IsSupported(Path.GetExtension(fullPath))) continue;
                    var info = new FileInfo(fullPath);
                    if (info.Exists) fileInfos.Add(info);
                }
                catch { }
            }

            if (fileInfos.Count == 0) return results;

            var read = new MediaItem?[fileInfos.Count];
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = MetadataReadParallelism,
                CancellationToken = cancellationToken
            };
            Parallel.For(0, fileInfos.Count, parallelOptions, index =>
            {
                read[index] = ReadItem(rootFolderId: 0, fileInfos[index], skipUnreadable: false);
            });

            foreach (var item in read)
            {
                if (item is not null) results.Add(item);
            }
            return results;
        }, cancellationToken);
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
            _database.DeleteIndexedFoldersUnder(rootFolderId, folderPath);
            return;
        }

        ScanTreeSync(new RootFolder { Id = rootFolderId, FolderPath = rootPath }, folderPath, progress: null, CancellationToken.None, recursive: true, forceRereadPaths: null, out _);

        if (_database.GetRootUsnCheckpoint(rootFolderId).HasValue)
        {
            if (CollectDirectoryFrns(folderPath, CancellationToken.None, out var subFolders, out bool hasLink) && !hasLink)
            {
                _database.ReplaceIndexedFoldersUnder(rootFolderId, folderPath, subFolders);
            }
            else if (hasLink)
            {
                _database.ClearRootUsnCheckpoint(rootFolderId);
            }
        }
    }

    private static bool IsInside(string rootPath, string path) => PathNormalizer.IsSameOrInside(rootPath, path);

    private ScanResult ScanRootSync(RootFolder root, IProgress<ScanProgress>? progress, CancellationToken cancellationToken, bool forceFullScan)
    {
        if (!Directory.Exists(root.FolderPath))
        {
            return default;
        }

        if (!forceFullScan && TryIncrementalUsnSync(root, progress, cancellationToken, out var usnResult))
        {
            return usnResult;
        }

        // Capture the volume's USN cursor BEFORE walking the tree so any change occurring during the scan
        // will have a USN >= preScanJournal.NextUsn and be picked up on the next incremental sync.
        bool hasPreScanJournal = _usnJournal.TryQueryVolume(root.FolderPath, out var preScanJournal, out string? unavailableReason);

        var scanResult = ScanTreeSync(root, root.FolderPath, progress, cancellationToken, recursive: true, forceRereadPaths: null, out bool hadSkippedUnreadable);

        if (hadSkippedUnreadable)
        {
            // At least one file was locked and skipped; leave USN checkpoint unset so the next scan retries it.
            _database.ClearRootUsnCheckpoint(root.Id);
            DiagnosticLog.Verbose("Scanner", $"Root #{root.Id} skipped locked file(s); deferring NTFS USN checkpoint.");
        }
        else if (hasPreScanJournal)
        {
            if (CollectDirectoryFrns(root.FolderPath, cancellationToken, out var folderFrns, out bool hasJunctionOrSymlink))
            {
                if (hasJunctionOrSymlink)
                {
                    _database.ClearRootUsnCheckpoint(root.Id);
                    DiagnosticLog.Info("Scanner", $"Root #{root.Id} contains a directory junction or symlink; using standard directory scan.");
                }
                else
                {
                    _database.ReplaceIndexedFoldersForRoot(root.Id, folderFrns);
                    _database.SaveRootUsnCheckpoint(root.Id, preScanJournal.VolumeDevicePath, preScanJournal.JournalId, preScanJournal.NextUsn);
                    DiagnosticLog.Verbose("Scanner", $"Root #{root.Id} saved NTFS USN checkpoint ({folderFrns.Count} folder(s), usn={preScanJournal.NextUsn}).");
                }
            }
            else
            {
                _database.ClearRootUsnCheckpoint(root.Id);
            }
        }
        else
        {
            _database.ClearRootUsnCheckpoint(root.Id);
            DiagnosticLog.Verbose("Scanner", $"Root #{root.Id} using standard directory scan ({unavailableReason ?? "USN unavailable"}).");
        }

        return scanResult;
    }

    private bool TryIncrementalUsnSync(
        RootFolder root,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken,
        out ScanResult result)
    {
        result = default;

        var checkpoint = _database.GetRootUsnCheckpoint(root.Id);
        if (!checkpoint.HasValue)
        {
            return false;
        }

        var stopwatch = Stopwatch.StartNew();

        if (!_usnJournal.TryQueryVolume(root.FolderPath, out var currentJournal, out string? unavailableReason))
        {
            DiagnosticLog.Info("Scanner", $"Root #{root.Id} falling back to full scan ({unavailableReason ?? "USN unavailable"}).");
            return false;
        }

        var saved = checkpoint.Value;
        if (!string.Equals(saved.VolumePath, currentJournal.VolumeDevicePath, StringComparison.OrdinalIgnoreCase) ||
            saved.JournalId != currentJournal.JournalId)
        {
            DiagnosticLog.Info("Scanner", $"Root #{root.Id} falling back to full scan (USN journal ID or volume changed).");
            return false;
        }

        if (saved.LastUsn < currentJournal.FirstUsn)
        {
            DiagnosticLog.Info("Scanner", $"Root #{root.Id} falling back to full scan (USN journal wrapped past saved checkpoint).");
            return false;
        }

        var indexedFolders = _database.GetIndexedFolders(root.Id);
        if (indexedFolders.Count == 0)
        {
            return false;
        }

        if (!_usnJournal.TryGetFileReferenceNumber(root.FolderPath, isDirectory: true, out ulong currentRootFrn) ||
            !indexedFolders.ContainsKey(currentRootFrn))
        {
            DiagnosticLog.Info("Scanner", $"Root #{root.Id} falling back to full scan (root folder identity changed).");
            return false;
        }

        var readResult = _usnJournal.ReadChanges(currentJournal.VolumeDevicePath, currentJournal.JournalId, saved.LastUsn, cancellationToken);
        if (!readResult.Succeeded)
        {
            DiagnosticLog.Info("Scanner", $"Root #{root.Id} falling back to full scan ({readResult.FallbackReason ?? "USN read failed"}).");
            return false;
        }

        var fileFrnMap = _database.GetIndexedFileFrnMap(root.Id);
        var dirtySubtrees = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirtyFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var forceRereadPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var record in readResult.Records)
        {
            bool isDirectory = (record.FileAttributes & NtfsUsnJournal.FileAttributeDirectory) != 0;
            bool isDeleteOrRename = (record.Reason & (NtfsUsnJournal.UsnReasonFileDelete | NtfsUsnJournal.UsnReasonRenameOldName | NtfsUsnJournal.UsnReasonRenameNewName)) != 0;
            bool isContentOrMetadataChange = (record.Reason & NtfsUsnJournal.UsnReasonContentOrMetadataChanged) != 0;

            if (record.FileReferenceNumber == currentRootFrn && isDeleteOrRename)
            {
                DiagnosticLog.Info("Scanner", $"Root #{root.Id} falling back to full scan (root folder moved or replaced).");
                return false;
            }

            if (indexedFolders.TryGetValue(record.FileReferenceNumber, out var matchedFolderPath))
            {
                if (isDeleteOrRename)
                {
                    dirtySubtrees.Add(matchedFolderPath);
                    if (indexedFolders.TryGetValue(record.ParentFileReferenceNumber, out var parentOfMatched))
                    {
                        dirtySubtrees.Add(parentOfMatched);
                    }
                }
            }

            if (indexedFolders.TryGetValue(record.ParentFileReferenceNumber, out var parentFolderPath))
            {
                if (isDirectory)
                {
                    // A subdirectory was created, moved in, renamed, or deleted inside a tracked folder.
                    dirtySubtrees.Add(parentFolderPath);
                }
                else
                {
                    dirtyFolders.Add(parentFolderPath);
                }
            }

            if (fileFrnMap.TryGetValue(record.FileReferenceNumber, out var trackedFilePath))
            {
                string? trackedParent = Path.GetDirectoryName(trackedFilePath);
                if (!string.IsNullOrEmpty(trackedParent))
                {
                    dirtyFolders.Add(trackedParent);
                }

                if (isContentOrMetadataChange)
                {
                    forceRereadPaths.Add(trackedFilePath);
                }
            }
        }

        // Collapse nested subtrees and drop single folders already covered by a dirty subtree.
        var collapsedSubtrees = CollapseSubtrees(dirtySubtrees);
        dirtyFolders.RemoveWhere(folder => collapsedSubtrees.Any(subtree => PathNormalizer.IsSameOrInside(subtree, folder)));

        var total = default(ScanResult);
        bool hadSkippedUnreadable = false;

        foreach (var subtree in collapsedSubtrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(subtree))
            {
                int removed = _database.DeleteMediaUnderFolder(subtree);
                _database.DeleteIndexedFoldersUnder(root.Id, subtree);
                total += new ScanResult(0, removed);
            }
            else
            {
                if (CollectDirectoryFrns(subtree, cancellationToken, out var refreshedFolders, out bool hasJunctionOrSymlink))
                {
                    if (hasJunctionOrSymlink)
                    {
                        _database.ClearRootUsnCheckpoint(root.Id);
                        DiagnosticLog.Info("Scanner", $"Root #{root.Id} discovered a directory junction or symlink; falling back to full scan.");
                        return false;
                    }
                    _database.ReplaceIndexedFoldersUnder(root.Id, subtree, refreshedFolders);
                }

                total += ScanTreeSync(root, subtree, progress, cancellationToken, recursive: true, forceRereadPaths, out bool subtreeSkipped);
                hadSkippedUnreadable |= subtreeSkipped;
            }
        }

        foreach (var folder in dirtyFolders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(folder))
            {
                int removed = _database.DeleteMediaUnderFolder(folder);
                _database.DeleteIndexedFoldersUnder(root.Id, folder);
                total += new ScanResult(0, removed);
            }
            else
            {
                total += ScanTreeSync(root, folder, progress, cancellationToken, recursive: false, forceRereadPaths, out bool folderSkipped);
                hadSkippedUnreadable |= folderSkipped;
            }
        }

        if (!hadSkippedUnreadable)
        {
            long nextUsn = Math.Max(readResult.NextUsn, saved.LastUsn);
            _database.SaveRootUsnCheckpoint(root.Id, currentJournal.VolumeDevicePath, currentJournal.JournalId, nextUsn);
        }
        _database.UpdateRootLastScanned(root.Id, DateTime.UtcNow);
        progress?.Report(new ScanProgress(0, 0, total.AddedOrUpdated, total.Removed, root.DisplayName));

        stopwatch.Stop();
        DiagnosticLog.Info(
            "Scanner",
            $"Root #{root.Id} synced via NTFS USN in {stopwatch.ElapsedMilliseconds} ms " +
            $"({readResult.Records.Count} journal record(s), {collapsedSubtrees.Count} subtree(s), {dirtyFolders.Count} folder(s), +{total.AddedOrUpdated}/-{total.Removed}).");

        result = total;
        return true;
    }

    private static List<string> CollapseSubtrees(HashSet<string> subtrees)
    {
        if (subtrees.Count <= 1) return subtrees.ToList();

        // Sort shortest path first so ancestors always come before descendants.
        var ordered = subtrees.OrderBy(path => path.Length).ToList();
        var collapsed = new List<string>(ordered.Count);
        foreach (var candidate in ordered)
        {
            if (collapsed.Any(ancestor => PathNormalizer.IsSameOrInside(ancestor, candidate)))
            {
                continue;
            }
            collapsed.Add(candidate);
        }
        return collapsed;
    }

    private bool CollectDirectoryFrns(
        string startPath,
        CancellationToken cancellationToken,
        out Dictionary<ulong, string> folderFrns,
        out bool hasJunctionOrSymlink)
    {
        folderFrns = new Dictionary<ulong, string>();
        hasJunctionOrSymlink = false;

        var startInfo = new DirectoryInfo(startPath);
        if (!startInfo.Exists) return false;

        if (startInfo.LinkTarget is not null)
        {
            hasJunctionOrSymlink = true;
            return true;
        }

        if (!_usnJournal.TryGetFileReferenceNumber(startInfo.FullName, isDirectory: true, out ulong rootFrn))
        {
            return false;
        }
        folderFrns[rootFrn] = PathNormalizer.TrimFolder(startInfo.FullName);

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden
        };

        try
        {
            foreach (var subDirectory in startInfo.EnumerateDirectories("*", enumerationOptions))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (subDirectory.LinkTarget is not null)
                {
                    hasJunctionOrSymlink = true;
                    return true;
                }

                if (_usnJournal.TryGetFileReferenceNumber(subDirectory.FullName, isDirectory: true, out ulong subFrn))
                {
                    folderFrns[subFrn] = PathNormalizer.TrimFolder(subDirectory.FullName);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads one file's metadata and turns it into an index row. Null when the file is open in another process right now:
    /// indexing it as "no tags, 0x0" would stamp those blanks with its current size and date, so later scans would treat
    /// them as up to date and never read the real values. It is left out (or at its previous entry) and the next scan
    /// picks it up.
    /// </summary>
    private MediaItem? ReadItem(long rootFolderId, FileInfo info, bool skipUnreadable = true)
    {
        bool isCloudOnly = OneDriveHelper.IsCloudOnlyPlaceholder(info.Attributes);

        MediaMetadata metadata;
        try
        {
            metadata = _metadataService.ReadMetadata(info.FullName, isCloudOnly);
        }
        catch (FileInUseException) when (skipUnreadable)
        {
            return null;
        }
        catch when (skipUnreadable)
        {
            metadata = new MediaMetadata([], null, 0, 0, 0);
        }

        var extension = info.Extension.ToLowerInvariant();
        var (fileIssue, fileIssueDetail) = MediaFileHealthService.Inspect(info.FullName, isCloudOnly);
        _usnJournal.TryGetFileReferenceNumber(info.FullName, isDirectory: false, out ulong fileFrn);
        var sidecarStamp = isCloudOnly ? default : XmpSidecarService.GetSidecarStamp(info.FullName);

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
            FileIssueDetail = fileIssueDetail,
            FileFrn = fileFrn,
            SidecarSizeBytes = sidecarStamp.SizeBytes,
            SidecarLastWriteTicks = sidecarStamp.LastWriteTicks
        };
    }

    /// <summary>
    /// Indexes everything under <paramref name="scanPath"/> (the root itself for a full scan, or a folder inside it):
    /// adds new files, re-reads changed ones, and drops index rows for files that no longer exist there.
    /// </summary>
    private ScanResult ScanTreeSync(
        RootFolder root,
        string scanPath,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken,
        bool recursive,
        IReadOnlySet<string>? forceRereadPaths,
        out bool hadSkippedUnreadable)
    {
        hadSkippedUnreadable = false;
        if (!Directory.Exists(scanPath))
        {
            return default;
        }

        string trimmedScanPath = PathNormalizer.TrimFolder(scanPath);
        bool isFullRoot = recursive && string.Equals(
            trimmedScanPath,
            PathNormalizer.TrimFolder(root.FolderPath),
            StringComparison.OrdinalIgnoreCase);

        var existingStamps = isFullRoot
            ? _database.GetIndexedFileStamps(root.Id)
            : _database.GetIndexedFileStampsUnderFolder(root.Id, scanPath);

        if (!isFullRoot && !recursive)
        {
            // Single-folder non-recursive sync: keep only direct children of scanPath.
            foreach (var path in existingStamps.Keys.Where(key =>
            {
                string parent = PathNormalizer.TrimFolder(Path.GetDirectoryName(key) ?? string.Empty);
                return !string.Equals(parent, trimmedScanPath, StringComparison.OrdinalIgnoreCase);
            }).ToList())
            {
                existingStamps.Remove(path);
            }
        }

        var discoveredFiles = new List<FileInfo>();

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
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
            bool forceReread = forceRereadPaths is not null && forceRereadPaths.Contains(info.FullName);
            var sidecarStamp = isCloudOnly ? default : XmpSidecarService.GetSidecarStamp(info.FullName);

            if (!forceReread &&
                existingStamps.TryGetValue(info.FullName, out var stamp) &&
                string.Equals(stamp.FilePath, info.FullName, StringComparison.Ordinal) &&
                stamp.SizeBytes == info.Length &&
                stamp.LastWriteTicks == info.LastWriteTimeUtc.Ticks &&
                stamp.IsCloudOnly == isCloudOnly &&
                stamp.SidecarSizeBytes == sidecarStamp.SizeBytes &&
                stamp.SidecarLastWriteTicks == sidecarStamp.LastWriteTicks)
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
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long editVersion = _database.MetadataEditVersion;
                int batchSkipped = 0;
                Parallel.For(0, count, readOptions, index =>
                {
                    var info = toRead[batchStart + index];
                    info.Refresh();
                    if (!info.Exists)
                    {
                        read[index] = null;
                        return;
                    }

                    var item = ReadItem(root.Id, info);
                    read[index] = item;
                    if (item is null)
                    {
                        Interlocked.Increment(ref batchSkipped);
                    }
                });

                if (batchSkipped > 0)
                {
                    hadSkippedUnreadable = true;
                }

                var batch = read.OfType<MediaItem>().ToList();
                if (batch.Count == 0) break;
                var committed = _database.TryUpsertScannedMedia(batch, editVersion);
                if (committed is null) continue; // An edit committed while these properties were being read.
                if (!committed.Value) return new ScanResult(addedOrUpdated, removedPaths.Count);
                addedOrUpdated += batch.Count;
                break;
            }
            processed += count;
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
