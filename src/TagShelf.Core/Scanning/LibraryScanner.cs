using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Storage;

namespace TagShelf.Core.Scanning;

public sealed class LibraryScanner
{
    private readonly LibraryDatabase _database;
    private readonly IMetadataService _metadataService;

    public LibraryScanner(LibraryDatabase database, IMetadataService metadataService)
    {
        _database = database;
        _metadataService = metadataService;
    }

    public async Task ScanAllRootsAsync(IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var roots = _database.GetRootFolders();
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ScanRootAsync(root, progress, cancellationToken);
        }
    }

    public Task ScanRootAsync(RootFolder root, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ScanRootSync(root, progress, cancellationToken), cancellationToken);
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
            Tags = metadata.Tags.ToList()
        };

        _database.UpsertMediaBatch([item]);
    }

    private void ScanRootSync(RootFolder root, IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root.FolderPath))
        {
            return;
        }

        var existingStamps = _database.GetIndexedFileStamps(root.Id);
        var discoveredFiles = new List<FileInfo>();

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden
        };

        foreach (var filePath in Directory.EnumerateFiles(root.FolderPath, "*", enumerationOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extension = Path.GetExtension(filePath);
            if (!SupportedMediaFormats.IsSupported(extension)) continue;

            try
            {
                discoveredFiles.Add(new FileInfo(filePath));
            }
            catch
            {
                // Skip transient or inaccessible entries
            }
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toRead = new List<FileInfo>();

        foreach (var info in discoveredFiles)
        {
            seenPaths.Add(info.FullName);
            bool isCloudOnly = OneDriveHelper.IsCloudOnlyPlaceholder(info.Attributes);

            if (existingStamps.TryGetValue(info.FullName, out var stamp) &&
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
        var batch = new List<MediaItem>(200);

        progress?.Report(new ScanProgress(processed, discoveredFiles.Count, addedOrUpdated, removedPaths.Count, root.DisplayName));

        foreach (var info in toRead)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool isCloudOnly = OneDriveHelper.IsCloudOnlyPlaceholder(info.Attributes);

            MediaMetadata metadata;
            try
            {
                metadata = _metadataService.ReadMetadata(info.FullName, isCloudOnly);
            }
            catch
            {
                metadata = new MediaMetadata([], null, 0, 0, 0);
            }

            var extension = info.Extension.ToLowerInvariant();
            batch.Add(new MediaItem
            {
                RootFolderId = root.Id,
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
                Tags = metadata.Tags.ToList()
            });

            processed++;
            addedOrUpdated++;

            if (batch.Count >= 200)
            {
                _database.UpsertMediaBatch(batch);
                batch.Clear();
                progress?.Report(new ScanProgress(processed, discoveredFiles.Count, addedOrUpdated, removedPaths.Count, root.DisplayName));
            }
        }

        if (batch.Count > 0)
        {
            _database.UpsertMediaBatch(batch);
            batch.Clear();
        }

        _database.UpdateRootLastScanned(root.Id, DateTime.UtcNow);
        progress?.Report(new ScanProgress(discoveredFiles.Count, discoveredFiles.Count, addedOrUpdated, removedPaths.Count, root.DisplayName));
    }
}
