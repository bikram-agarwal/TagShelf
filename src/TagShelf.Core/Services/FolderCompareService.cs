using System.Collections.Concurrent;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Storage;

namespace TagShelf.Core.Services;

public sealed record CompareFileEntry(
    string FilePath,
    string RelativePath,
    string FileName,
    MediaKind Kind,
    long FileSizeBytes,
    int Width,
    int Height,
    DateTime LastWriteTimeUtc,
    bool IsCloudOnly,
    int Rating,
    IReadOnlyList<string> Tags,
    FileVersion? Version = null)
{
    internal bool MetadataUnreadable { get; init; }
}

public sealed record CompareDifferenceItem(
    CompareFileEntry Source,
    CompareFileEntry Destination,
    IReadOnlyList<string> OnlyInSourceTags,
    IReadOnlyList<string> OnlyInDestinationTags,
    IReadOnlyList<string> CommonTags,
    bool RatingDiffers,
    bool IsAmbiguousSourceMatch,
    int SourceMatchCount);

public sealed record CompareSameItem(
    CompareFileEntry Source,
    CompareFileEntry Destination,
    bool IsAmbiguousSourceMatch,
    int SourceMatchCount);

public sealed record CompareNotFoundItem(
    CompareFileEntry Destination);

public sealed record CompareAmbiguousItem(
    CompareFileEntry Destination,
    IReadOnlyList<CompareFileEntry> SourceMatches);

public readonly record struct CompareProgress(
    int ProcessedFiles,
    int TotalFiles,
    string StatusText);

public sealed record FolderCompareResult(
    string SourceFolder,
    string DestinationFolder,
    IReadOnlyList<CompareDifferenceItem> Differences,
    IReadOnlyList<CompareSameItem> Same,
    IReadOnlyList<CompareNotFoundItem> NotFound,
    IReadOnlyList<CompareAmbiguousItem> AmbiguousMatches,
    int CloudOnlyFileCount,
    int CacheHitCount = 0)
{
    public int UnreadableFileCount { get; init; }
}

/// <summary>
/// Recursively compares supported media files in a destination folder against a source folder
/// by filename, comparing star ratings and tags.
/// </summary>
public sealed class FolderCompareService
{
    private static readonly int ReadParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    private readonly IMetadataService _metadataService;
    private readonly LibraryDatabase? _database;

    public FolderCompareService(IMetadataService metadataService, LibraryDatabase? database = null)
    {
        _metadataService = metadataService;
        _database = database;
    }

    public Task<FolderCompareResult> CompareAsync(
        string sourceFolder,
        string destinationFolder,
        IProgress<CompareProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return CompareAsync([sourceFolder], [destinationFolder], progress, cancellationToken);
    }

    public Task<FolderCompareResult> CompareAsync(
        IReadOnlyList<string> sourceFolders,
        IReadOnlyList<string> destinationFolders,
        IProgress<CompareProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => CompareSync(sourceFolders, destinationFolders, progress, cancellationToken), cancellationToken);
    }

    public FolderCompareResult CompareSync(
        string sourceFolder,
        string destinationFolder,
        IProgress<CompareProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return CompareSync([sourceFolder], [destinationFolder], progress, cancellationToken);
    }

    public FolderCompareResult CompareSync(
        IReadOnlyList<string> sourceFolders,
        IReadOnlyList<string> destinationFolders,
        IProgress<CompareProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedSources = NormalizePoolFolders(sourceFolders, "Source");
        var normalizedDestinations = NormalizePoolFolders(destinationFolders, "Destination");

        var sourceFiles = EnumerateSupportedFilesAcrossPool(normalizedSources, cancellationToken);
        var destinationFiles = EnumerateSupportedFilesAcrossPool(normalizedDestinations, cancellationToken);
        int totalFiles = sourceFiles.Count + destinationFiles.Count;
        int processed = 0;
        int cacheHits = 0;

        var cache = _database?.LoadCompareMetadataCache() ?? new Dictionary<string, CachedCompareMetadata>(StringComparer.OrdinalIgnoreCase);
        var newCacheEntries = new ConcurrentBag<CachedCompareMetadata>();

        List<CompareFileEntry> sourceEntries;
        List<CompareFileEntry> destinationEntries;
        try
        {
            sourceEntries = ReadEntries(normalizedSources.Count > 1, sourceFiles, totalFiles, ref processed, ref cacheHits, cache, newCacheEntries, progress, cancellationToken);
            destinationEntries = ReadEntries(normalizedDestinations.Count > 1, destinationFiles, totalFiles, ref processed, ref cacheHits, cache, newCacheEntries, progress, cancellationToken);
        }
        finally
        {
            if (_database is not null && !newCacheEntries.IsEmpty)
            {
                _database.UpsertCompareMetadataCache(newCacheEntries.ToList());
            }
        }

        var sourceByFileName = new Dictionary<string, List<CompareFileEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in sourceEntries)
        {
            if (!sourceByFileName.TryGetValue(entry.FileName, out var list))
            {
                list = [];
                sourceByFileName[entry.FileName] = list;
            }
            list.Add(entry);
        }

        var destinationCounts = destinationEntries
            .GroupBy(entry => entry.FileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        var differences = new List<CompareDifferenceItem>();
        var same = new List<CompareSameItem>();
        var notFound = new List<CompareNotFoundItem>();
        var ambiguous = new List<CompareAmbiguousItem>();

        int cloudOnlyCount = sourceEntries.Count(entry => entry.IsCloudOnly)
            + destinationEntries.Count(entry => entry.IsCloudOnly);

        int unreadableCount = sourceEntries.Concat(destinationEntries)
            .Where(entry => entry.MetadataUnreadable)
            .DistinctBy(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase)
            .Count();

        foreach (var destEntry in destinationEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (destEntry.MetadataUnreadable) continue;

            if (!sourceByFileName.TryGetValue(destEntry.FileName, out var matches) || matches.Count == 0)
            {
                notFound.Add(new CompareNotFoundItem(destEntry));
                continue;
            }

            // A failed read must not hide an ambiguous match or turn it into a copy target.
            if (matches.Any(match => match.MetadataUnreadable)) continue;
            if (matches.Count > 1 || destinationCounts[destEntry.FileName] > 1)
            {
                var orderedMatches = matches
                    .OrderByDescending(m => string.Equals(m.RelativePath, destEntry.RelativePath, StringComparison.OrdinalIgnoreCase))
                    .ThenBy(m => m.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                ambiguous.Add(new CompareAmbiguousItem(destEntry, orderedMatches));
                continue;
            }

            CompareFileEntry sourceEntry = matches[0];

            var sourceTagSet = new HashSet<string>(sourceEntry.Tags, StringComparer.OrdinalIgnoreCase);
            var destTagSet = new HashSet<string>(destEntry.Tags, StringComparer.OrdinalIgnoreCase);

            var onlyInSource = sourceEntry.Tags.Where(t => !destTagSet.Contains(t)).ToList();
            var onlyInDestination = destEntry.Tags.Where(t => !sourceTagSet.Contains(t)).ToList();
            var commonTags = sourceEntry.Tags.Where(t => destTagSet.Contains(t)).ToList();
            bool ratingDiffers = sourceEntry.Rating != destEntry.Rating;

            if (ratingDiffers || onlyInSource.Count > 0 || onlyInDestination.Count > 0)
            {
                differences.Add(new CompareDifferenceItem(
                    sourceEntry,
                    destEntry,
                    onlyInSource,
                    onlyInDestination,
                    commonTags,
                    ratingDiffers,
                    IsAmbiguousSourceMatch: false,
                    SourceMatchCount: 1));
            }
            else
            {
                same.Add(new CompareSameItem(
                    sourceEntry,
                    destEntry,
                    IsAmbiguousSourceMatch: false,
                    SourceMatchCount: 1));
            }
        }

        differences.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Destination.RelativePath, b.Destination.RelativePath));
        same.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Destination.RelativePath, b.Destination.RelativePath));
        notFound.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Destination.RelativePath, b.Destination.RelativePath));
        ambiguous.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Destination.RelativePath, b.Destination.RelativePath));

        return new FolderCompareResult(
            string.Join(" | ", normalizedSources),
            string.Join(" | ", normalizedDestinations),
            differences,
            same,
            notFound,
            ambiguous,
            cloudOnlyCount,
            cacheHits)
        {
            UnreadableFileCount = unreadableCount
        };
    }

    public static IReadOnlyList<string> NormalizeTags(IEnumerable<string> tags)
    {
        return tags
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Select(tag => tag.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> NormalizePoolFolders(IReadOnlyList<string> folders, string label)
    {
        if (folders.Count == 0)
            throw new ArgumentException($"At least one {label.ToLowerInvariant()} folder is required.");

        var normalized = folders
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalized.Count == 0)
            throw new ArgumentException($"At least one {label.ToLowerInvariant()} folder is required.");

        foreach (var folder in normalized)
        {
            if (!Directory.Exists(folder))
                throw new DirectoryNotFoundException($"{label} folder not found: {folder}");
        }

        return normalized;
    }

    private static List<(FileInfo Info, string RootFolder)> EnumerateSupportedFilesAcrossPool(
        IReadOnlyList<string> rootFolders,
        CancellationToken cancellationToken)
    {
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<(FileInfo Info, string RootFolder)>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var rootFolder in rootFolders)
        {
            foreach (var filePath in Directory.EnumerateFiles(rootFolder, "*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!SupportedMediaFormats.IsSupported(Path.GetExtension(filePath))) continue;
                try
                {
                    var info = new FileInfo(filePath);
                    if (seenPaths.Add(info.FullName))
                    {
                        results.Add((info, rootFolder));
                    }
                }
                catch
                {
                    // Skip files that disappeared or became inaccessible during enumeration.
                }
            }
        }

        return results;
    }

    private List<CompareFileEntry> ReadEntries(
        bool includeRootNameInRelativePath,
        List<(FileInfo Info, string RootFolder)> files,
        int totalFiles,
        ref int processedCounter,
        ref int cacheHitsCounter,
        Dictionary<string, CachedCompareMetadata> cache,
        ConcurrentBag<CachedCompareMetadata> newCacheEntries,
        IProgress<CompareProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (files.Count == 0) return [];

        var entries = new CompareFileEntry[files.Count];
        int localProcessed = processedCounter;
        int localCacheHits = cacheHitsCounter;

        Parallel.For(
            0,
            files.Count,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = ReadParallelism,
                CancellationToken = cancellationToken
            },
            index =>
            {
                var (info, rootFolder) = files[index];
                bool isCloudOnly = OneDriveHelper.IsCloudOnlyPlaceholder(info.Attributes);
                var version = FileVersion.TryCapture(info.FullName);

                int width;
                int height;
                int rating;
                IReadOnlyList<string> tags;
                bool unreadable = false;

                if (cache.TryGetValue(info.FullName, out var cached) &&
                    cached.FileSizeBytes == info.Length &&
                    cached.LastWriteTimeUtcTicks == info.LastWriteTimeUtc.Ticks &&
                    cached.IsCloudOnly == isCloudOnly)
                {
                    width = cached.Width;
                    height = cached.Height;
                    rating = cached.Rating;
                    tags = cached.Tags;
                    Interlocked.Increment(ref localCacheHits);
                }
                else
                {
                    MediaMetadata metadata;
                    try
                    {
                        metadata = _metadataService.ReadMetadata(info.FullName, isCloudOnly);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        metadata = new MediaMetadata([], null, 0, 0, 0) { IsReadable = false };
                    }

                    unreadable = !metadata.IsReadable;
                    width = metadata.Width;
                    height = metadata.Height;
                    rating = metadata.Rating;
                    tags = NormalizeTags(metadata.Tags);

                    if (!unreadable)
                    {
                        newCacheEntries.Add(new CachedCompareMetadata(
                            info.FullName,
                            info.Length,
                            info.LastWriteTimeUtc.Ticks,
                            isCloudOnly,
                            width,
                            height,
                            rating,
                            tags));
                    }
                }

                string ext = info.Extension.ToLowerInvariant();
                string relativePath = Path.GetRelativePath(rootFolder, info.FullName);
                if (includeRootNameInRelativePath)
                {
                    string rootName = Path.GetFileName(rootFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (!string.IsNullOrEmpty(rootName))
                    {
                        relativePath = Path.Combine(rootName, relativePath);
                    }
                }

                entries[index] = new CompareFileEntry(
                    info.FullName,
                    relativePath,
                    info.Name,
                    SupportedMediaFormats.GetKind(ext),
                    info.Length,
                    width,
                    height,
                    info.LastWriteTimeUtc,
                    isCloudOnly,
                    rating,
                    tags,
                    version)
                {
                    MetadataUnreadable = unreadable
                };

                int done = Interlocked.Increment(ref localProcessed);
                if (done % 10 == 0 || done == totalFiles)
                {
                    progress?.Report(new CompareProgress(done, totalFiles, info.Name));
                }
            });

        processedCounter = localProcessed;
        cacheHitsCounter = localCacheHits;
        return entries.ToList();
    }
}
