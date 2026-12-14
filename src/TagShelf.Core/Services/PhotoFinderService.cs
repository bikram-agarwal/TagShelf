using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Storage;
using Windows.Graphics.Imaging;

namespace TagShelf.Core.Services;

public sealed record PhotoMatchResult(
    string FilePath,
    string RelativePath,
    string FileName,
    long FileSizeBytes,
    int Width,
    int Height,
    DateTime LastWriteTimeUtc,
    int HammingDistance,
    double SimilarityPercent,
    int Rating,
    IReadOnlyList<string> Tags,
    bool IsTargetFile,
    FileVersion? Version = null);

public readonly record struct PhotoFindProgress(
    int ProcessedFiles,
    int TotalFiles,
    string CurrentFileName);

public sealed record PhotoFindSummary(
    string TargetPhotoPath,
    string RootFolder,
    IReadOnlyList<PhotoMatchResult> Matches,
    int ScannedPhotoCount,
    int CloudOnlySkippedCount,
    int CacheHitCount = 0);

public sealed record PhotoBatchFindSummary(
    IReadOnlyList<string> TargetPhotoPaths,
    IReadOnlyList<string> SearchFolders,
    IReadOnlyDictionary<string, IReadOnlyList<PhotoMatchResult>> MatchesByTargetPath,
    int ScannedPhotoCount,
    int CloudOnlySkippedCount,
    int CacheHitCount);

/// <summary>
/// Finds all instances of one or more photos across one or more folders by visual image content
/// using a strict 64-bit perceptual difference hash (dHash) + aspect ratio check, with optional
/// persistent SQLite hash caching.
/// </summary>
public sealed class PhotoFinderService
{
    public const int StrictMaxHammingDistance = 4;
    private const double MaxAspectRatioDiff = 0.05;
    private static readonly int ScanParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8);

    private readonly IMetadataService _metadataService;
    private readonly LibraryDatabase? _database;

    public PhotoFinderService(IMetadataService metadataService, LibraryDatabase? database = null)
    {
        _metadataService = metadataService;
        _database = database;
    }

    public async Task<PhotoFindSummary> FindMatchesAsync(
        string targetPhotoPath,
        string rootFolder,
        IProgress<PhotoFindProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var batch = await FindBatchMatchesAsync([targetPhotoPath], [rootFolder], progress, cancellationToken);
        string fullTarget = Path.GetFullPath(targetPhotoPath);
        string fullRoot = Path.GetFullPath(rootFolder);
        var matches = batch.MatchesByTargetPath.TryGetValue(fullTarget, out var list) ? list : [];

        return new PhotoFindSummary(
            fullTarget,
            fullRoot,
            matches,
            batch.ScannedPhotoCount,
            batch.CloudOnlySkippedCount,
            batch.CacheHitCount);
    }

    public Task<PhotoBatchFindSummary> FindBatchMatchesAsync(
        IReadOnlyList<string> targetPhotoPaths,
        IReadOnlyList<string> searchFolders,
        IProgress<PhotoFindProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Discovery, cache reads, and sorting can all complete synchronously on a warm search.
        // Start the entire search on a worker so none of them owns the caller's UI thread.
        return Task.Run(() => FindBatchMatchesCoreAsync(targetPhotoPaths, searchFolders, progress, cancellationToken), cancellationToken);
    }

    private async Task<PhotoBatchFindSummary> FindBatchMatchesCoreAsync(
        IReadOnlyList<string> targetPhotoPaths,
        IReadOnlyList<string> searchFolders,
        IProgress<PhotoFindProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (targetPhotoPaths.Count == 0)
            throw new ArgumentException("At least one target photo is required.", nameof(targetPhotoPaths));

        if (searchFolders.Count == 0)
            throw new ArgumentException("At least one search folder is required.", nameof(searchFolders));

        var normalizedFolders = searchFolders
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var folder in normalizedFolders)
        {
            if (!Directory.Exists(folder))
                throw new DirectoryNotFoundException($"Search folder not found: {folder}");
        }

        var targetFiles = new List<FileInfo>(targetPhotoPaths.Count);
        var targetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPath in targetPhotoPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawPath) || !File.Exists(rawPath))
                throw new FileNotFoundException($"Target photo not found: {rawPath}");

            string fullTarget = Path.GetFullPath(rawPath);
            if (!targetPaths.Add(fullTarget)) continue;

            string ext = Path.GetExtension(fullTarget);
            if (!SupportedMediaFormats.IsSupported(ext) || SupportedMediaFormats.GetKind(ext) != MediaKind.Photo)
                throw new NotSupportedException($"'{Path.GetFileName(fullTarget)}' is not a supported photo format.");

            targetFiles.Add(new FileInfo(fullTarget));
        }

        var candidateFiles = EnumeratePhotoFilesAcrossFolders(normalizedFolders, cancellationToken);
        var scope = targetPaths.Concat(candidateFiles
            .Where(candidate => !targetPaths.Contains(candidate.Info.FullName) &&
                !OneDriveHelper.IsCloudOnlyPlaceholder(candidate.Info.Attributes))
            .Select(candidate => candidate.Info.FullName));
        var cache = _database?.LoadPhotoHashes(scope, cancellationToken) ??
            new Dictionary<string, CachedPhotoHash>(StringComparer.OrdinalIgnoreCase);
        var newCacheEntries = new ConcurrentBag<CachedPhotoHash>();
        var targetEntries = new List<(string FullPath, PhotoFingerprint Fingerprint)>(targetFiles.Count);
        foreach (var info in targetFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fingerprint = await GetOrComputeFingerprintAsync(info, cache, newCacheEntries, cancellationToken);
            if (fingerprint.Fingerprint is null)
                throw new InvalidOperationException($"Could not decode image '{info.Name}'.");

            targetEntries.Add((info.FullName, fingerprint.Fingerprint.Value));
        }

        int totalFiles = candidateFiles.Count;
        int processed = 0;
        int cloudOnlySkipped = 0;
        int cacheHits = 0;

        var matchesByTarget = new ConcurrentDictionary<string, ConcurrentBag<PhotoMatchResult>>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targetEntries)
        {
            matchesByTarget[target.FullPath] = [];
        }

        try
        {
            await Parallel.ForEachAsync(
                candidateFiles,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = ScanParallelism,
                    CancellationToken = cancellationToken
                },
                async (item, token) =>
                {
                    var (info, matchedRoot) = item;
                    int done = Interlocked.Increment(ref processed);
                    if (done % 25 == 0 || done == totalFiles)
                    {
                        progress?.Report(new PhotoFindProgress(done, totalFiles, info.Name));
                    }

                    if (OneDriveHelper.IsCloudOnlyPlaceholder(info.Attributes))
                    {
                        Interlocked.Increment(ref cloudOnlySkipped);
                        return;
                    }

                    var version = FileVersion.TryCapture(info.FullName);
                    var (candidate, fromCache) = await GetOrComputeFingerprintAsync(info, cache, newCacheEntries, token);
                    if (fromCache) Interlocked.Increment(ref cacheHits);
                    if (candidate is null) return;

                    var matchedTargets = new List<(string TargetPath, int Distance)>();
                    foreach (var (targetPath, targetFp) in targetEntries)
                    {
                        if (Math.Abs(targetFp.AspectRatio - candidate.Value.AspectRatio) > MaxAspectRatioDiff)
                            continue;

                        int distance = BitOperations.PopCount(targetFp.Hash ^ candidate.Value.Hash);
                        if (distance <= StrictMaxHammingDistance)
                        {
                            matchedTargets.Add((targetPath, distance));
                        }
                    }

                    if (matchedTargets.Count == 0) return;

                    MediaMetadata metadata;
                    try
                    {
                        metadata = _metadataService.ReadMetadata(info.FullName, isCloudOnly: false);
                    }
                    catch
                    {
                        metadata = new MediaMetadata([], null, candidate.Value.Width, candidate.Value.Height, 0);
                    }

                    var normalizedTags = FolderCompareService.NormalizeTags(metadata.Tags);
                    string relativePath = normalizedFolders.Count == 1
                        ? Path.GetRelativePath(matchedRoot, info.FullName)
                        : info.FullName;

                    foreach (var (targetPath, distance) in matchedTargets)
                    {
                        double similarity = Math.Round((64 - distance) / 64.0 * 100.0, 1);
                        bool isTarget = string.Equals(info.FullName, targetPath, StringComparison.OrdinalIgnoreCase);

                        matchesByTarget[targetPath].Add(new PhotoMatchResult(
                            info.FullName,
                            relativePath,
                            info.Name,
                            info.Length,
                            candidate.Value.Width,
                            candidate.Value.Height,
                            info.LastWriteTimeUtc,
                            distance,
                            similarity,
                            metadata.Rating,
                            normalizedTags,
                            isTarget,
                            version));
                    }
                });
        }
        finally
        {
            if (_database is not null && !newCacheEntries.IsEmpty)
            {
                _database.UpsertPhotoHashes(newCacheEntries.ToList());
            }
        }

        var sortedByTarget = new Dictionary<string, IReadOnlyList<PhotoMatchResult>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in matchesByTarget)
        {
            sortedByTarget[pair.Key] = pair.Value
                .OrderBy(m => m.HammingDistance)
                .ThenBy(m => m.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return new PhotoBatchFindSummary(
            targetEntries.Select(t => t.FullPath).ToList(),
            normalizedFolders,
            sortedByTarget,
            totalFiles,
            cloudOnlySkipped,
            cacheHits);
    }

    private static async Task<(PhotoFingerprint? Fingerprint, bool FromCache)> GetOrComputeFingerprintAsync(
        FileInfo info,
        Dictionary<string, CachedPhotoHash> cache,
        ConcurrentBag<CachedPhotoHash> newCacheEntries,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(info.FullName, out var cached) &&
            cached.FileSizeBytes == info.Length &&
            cached.LastWriteTimeUtcTicks == info.LastWriteTimeUtc.Ticks &&
            cached.Width > 0 &&
            cached.Height > 0)
        {
            var fp = new PhotoFingerprint(cached.ImageHash, cached.Width, cached.Height, (double)cached.Width / cached.Height);
            return (fp, true);
        }

        var computed = await ComputeDHashAsync(info.FullName, cancellationToken);
        if (computed is not null)
        {
            newCacheEntries.Add(new CachedPhotoHash(
                info.FullName,
                info.Length,
                info.LastWriteTimeUtc.Ticks,
                computed.Value.Width,
                computed.Value.Height,
                computed.Value.Hash));
        }

        return (computed, false);
    }

    public readonly record struct PhotoFingerprint(ulong Hash, int Width, int Height, double AspectRatio);

    public static async Task<PhotoFingerprint?> ComputeDHashAsync(string filePath, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var fileStream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);
            using var randomAccessStream = fileStream.AsRandomAccessStream();

            var decoder = await BitmapDecoder.CreateAsync(randomAccessStream).AsTask(cancellationToken);
            int width = (int)decoder.OrientedPixelWidth;
            int height = (int)decoder.OrientedPixelHeight;
            if (width <= 0 || height <= 0) return null;

            const int hashWidth = 9;
            const int hashHeight = 8;
            var transform = new BitmapTransform
            {
                ScaledWidth = hashWidth,
                ScaledHeight = hashHeight,
                InterpolationMode = BitmapInterpolationMode.Linear
            };

            using var decoded = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(cancellationToken);

            byte[] pixels = new byte[hashWidth * hashHeight * 4];
            var buffer = pixels.AsBuffer();
            if (decoded.PixelWidth == hashWidth && decoded.PixelHeight == hashHeight)
            {
                decoded.CopyToBuffer(buffer);
            }
            else
            {
                // WinRT applies EXIF orientation after scaling. A quarter turn swaps even a square source's output dimensions.
                if (decoded.PixelWidth != hashHeight || decoded.PixelHeight != hashWidth) return null;
                transform.ScaledWidth = hashHeight;
                transform.ScaledHeight = hashWidth;
                using var rotated = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Ignore,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask(cancellationToken);
                if (rotated.PixelWidth != hashWidth || rotated.PixelHeight != hashHeight) return null;
                rotated.CopyToBuffer(buffer);
            }

            ulong hash = 0;
            int bitIndex = 0;
            for (int y = 0; y < hashHeight; y++)
            {
                int rowOffset = y * hashWidth * 4;
                for (int x = 0; x < hashWidth - 1; x++)
                {
                    int leftIdx = rowOffset + (x * 4);
                    int rightIdx = leftIdx + 4;

                    // Rec.601 luma from BGRA
                    int leftLuma = (pixels[leftIdx] * 114) + (pixels[leftIdx + 1] * 587) + (pixels[leftIdx + 2] * 299);
                    int rightLuma = (pixels[rightIdx] * 114) + (pixels[rightIdx + 1] * 587) + (pixels[rightIdx + 2] * 299);

                    if (leftLuma > rightLuma)
                    {
                        hash |= 1UL << bitIndex;
                    }
                    bitIndex++;
                }
            }

            return new PhotoFingerprint(hash, width, height, (double)width / height);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static List<(FileInfo Info, string RootFolder)> EnumeratePhotoFilesAcrossFolders(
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
            foreach (var info in new DirectoryInfo(rootFolder).EnumerateFiles("*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string ext = info.Extension;
                if (SupportedMediaFormats.PhotoExtensions.Contains(ext) && seenPaths.Add(info.FullName))
                {
                    results.Add((info, rootFolder));
                }
            }
        }

        return results;
    }
}
