using Microsoft.Data.Sqlite;
using System.Text;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Storage;

namespace TagShelf.Core.Services;

public sealed record RecycledFileRecord(MediaItem Snapshot, string RecycleDataPath, FileVersion Version);
public sealed record RestoredFileRecord(MediaItem Snapshot, FileVersion Version);
public sealed record RecycleDeleteResult(int RemovedCount, IReadOnlyList<RecycledFileRecord> Undoable, IReadOnlyList<string> Failures);
public sealed record RecycleRestoreResult(IReadOnlyList<RestoredFileRecord> Restored, IReadOnlyList<RecycledFileRecord> Pending, IReadOnlyList<string> Failures);

/// <summary>
/// Safe file operations (Rename on disk + Move to Windows Recycle Bin) that keep SQLite in sync.
/// </summary>
public sealed class FileOperationsService
{
    private readonly LibraryDatabase _database;
    private readonly LibraryWatcher? _watcher;

    private readonly Func<IReadOnlyList<RecycleRequest>, IReadOnlyList<ShellRecycleOutcome>> _recycle;

    public FileOperationsService(LibraryDatabase database, LibraryWatcher? watcher = null)
        : this(database, WindowsRecycleBin.Recycle, watcher)
    {
    }

    internal FileOperationsService(
        LibraryDatabase database,
        Func<IReadOnlyList<RecycleRequest>, IReadOnlyList<ShellRecycleOutcome>> recycle,
        LibraryWatcher? watcher = null)
    {
        _database = database;
        _watcher = watcher;
        _recycle = recycle;
    }

    public string RenameFile(string currentFilePath, string newFileName)
    {
        var trimmed = newFileName.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Filename cannot be empty.", nameof(newFileName));
        }

        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Filename contains invalid characters.", nameof(newFileName));
        }

        var directory = Path.GetDirectoryName(currentFilePath)
            ?? throw new InvalidOperationException("Cannot determine parent folder.");
        var currentExtension = Path.GetExtension(currentFilePath);
        if (!Path.HasExtension(trimmed))
        {
            trimmed += currentExtension;
        }

        var destinationPath = Path.Combine(directory, trimmed);
        if (destinationPath.Equals(currentFilePath, StringComparison.Ordinal))
        {
            return currentFilePath;
        }

        if (!destinationPath.Equals(currentFilePath, StringComparison.OrdinalIgnoreCase) && File.Exists(destinationPath))
        {
            throw new IOException($"A file named '{trimmed}' already exists in this folder.");
        }

        bool hasSiblingWithSameStem = XmpSidecarService.HasSiblingMediaWithSameStem(currentFilePath);
        _watcher?.SuppressPathBriefly(currentFilePath);
        _watcher?.SuppressPathBriefly(destinationPath);

        File.Move(currentFilePath, destinationPath);
        RenamePairedSidecars(currentFilePath, destinationPath, hasSiblingWithSameStem);
        _database.RenameMediaPath(
            currentFilePath,
            destinationPath,
            Path.GetFileName(destinationPath),
            Path.GetExtension(destinationPath).ToLowerInvariant());

        return destinationPath;
    }

    public string RepairWrongExtension(string oldPath)
    {
        bool hasSiblingWithSameStem = XmpSidecarService.HasSiblingMediaWithSameStem(oldPath);
        _watcher?.SuppressPathBriefly(oldPath);
        string newPath = MediaFileHealthService.RenameWrongExtension(oldPath,
            candidate => _watcher?.SuppressPathBriefly(candidate));

        try
        {
            _database.RenameMediaPath(oldPath, newPath, Path.GetFileName(newPath),
                Path.GetExtension(newPath).ToLowerInvariant(), clearFileIssue: true);
            RenamePairedSidecars(oldPath, newPath, hasSiblingWithSameStem);
        }
        catch (Exception ex)
        {
            if (string.Equals(newPath, oldPath, StringComparison.Ordinal)) throw;
            try { File.Move(newPath, oldPath); }
            catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"The file was renamed to '{newPath}', but the library could not be updated.",
                    new AggregateException(ex, rollbackError));
            }
            throw;
        }
        return newPath;
    }

    public int DeleteToRecycleBin(IReadOnlyList<string> filePaths)
    {
        var result = DeleteToRecycleBinWithRecords(filePaths.Select(path => new MediaItem { FilePath = path, FileName = Path.GetFileName(path), Extension = Path.GetExtension(path) }).ToList());
        if (result.Failures.Count > 0) throw new IOException(result.Failures[0]);
        return result.RemovedCount;
    }

    public RecycleDeleteResult DeleteToRecycleBinWithRecords(IReadOnlyList<MediaItem> items)
        => Recycle(items.Select(item => (item, Expected: (FileVersion?)null)));

    public RecycleDeleteResult RedoRecycle(IReadOnlyList<RestoredFileRecord> restored)
        => Recycle(restored.Select(record => (record.Snapshot, Expected: (FileVersion?)record.Version)));

    private RecycleDeleteResult Recycle(IEnumerable<(MediaItem Item, FileVersion? Expected)> items)
    {
        var snapshots = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        var requests = new List<RecycleRequest>();
        var failures = new List<string>();
        foreach (var (item, expected) in items)
        {
            if (!snapshots.TryAdd(item.FilePath, item)) continue;
            var version = FileVersion.TryCapture(item.FilePath);
            if (version is null || (expected.HasValue && expected.Value != version.Value))
            {
                failures.Add($"'{item.FileName}' changed, is missing, or could not be verified.");
                continue;
            }
            _watcher?.SuppressPathBriefly(item.FilePath);
            requests.Add(new RecycleRequest(item.FilePath, version.Value));
        }

        var confirmed = new List<RecycledFileRecord>();
        var removed = new List<string>();
        var requestedVersions = requests.ToDictionary(request => request.Path, request => request.Version, StringComparer.OrdinalIgnoreCase);
        foreach (var result in requests.Count == 0 ? [] : _recycle(requests))
        {
            var item = snapshots[result.Path];
            if (result.Removed)
            {
                removed.Add(result.Path);
                if (result.RecyclePath is string path && FileVersion.TryCapture(path) is FileVersion version &&
                    version.RefersToSameFile(requestedVersions[result.Path]))
                {
                    confirmed.Add(new RecycledFileRecord(item, path, version));
                    continue;
                }
            }

            failures.Add($"'{item.FileName}': {result.Error ?? "Windows did not confirm a recoverable Recycle Bin item."}");
        }

        if (removed.Count > 0)
        {
            RecyclePairedSidecars(removed);
            try { _database.DeleteMediaByPaths(removed); }
            catch (SqliteException ex) { failures.Add($"Files were removed, but the library index could not be updated: {ex.Message}"); }
        }
        return new RecycleDeleteResult(removed.Count, confirmed, failures);
    }

    private void RenamePairedSidecars(string oldMediaPath, string newMediaPath, bool hadSiblingWithSameStem)
    {
        // 1) Extension-inclusive sidecar (photo.jpg.xmp -> renamed.jpg.xmp)
        TryMoveSidecar(oldMediaPath + XmpSidecarService.SidecarExtension, newMediaPath + XmpSidecarService.SidecarExtension);

        // 2) Extension-replaced sidecar (photo.xmp -> renamed.xmp) — only if no other sibling media shares the old stem.
        if (!hadSiblingWithSameStem)
        {
            string oldStemSidecar = Path.ChangeExtension(oldMediaPath, XmpSidecarService.SidecarExtension);
            string newStemSidecar = Path.ChangeExtension(newMediaPath, XmpSidecarService.SidecarExtension);
            if (!string.Equals(oldStemSidecar, newStemSidecar, StringComparison.OrdinalIgnoreCase))
            {
                TryMoveSidecar(oldStemSidecar, newStemSidecar);
            }
        }
    }

    private void TryMoveSidecar(string sourceSidecar, string destinationSidecar)
    {
        if (!File.Exists(sourceSidecar)) return;
        if (!string.Equals(sourceSidecar, destinationSidecar, StringComparison.OrdinalIgnoreCase) && File.Exists(destinationSidecar))
        {
            return;
        }

        try
        {
            _watcher?.SuppressPathBriefly(sourceSidecar);
            _watcher?.SuppressPathBriefly(destinationSidecar);
            File.Move(sourceSidecar, destinationSidecar);
        }
        catch
        {
            // Keep the primary media rename intact even if the companion sidecar is locked.
        }
    }

    private void RecyclePairedSidecars(IReadOnlyList<string> removedMediaPaths)
    {
        var sidecarRequests = new List<RecycleRequest>();
        var queuedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string mediaPath in removedMediaPaths)
        {
            string exactSidecar = mediaPath + XmpSidecarService.SidecarExtension;
            TryQueueSidecarRecycle(exactSidecar, queuedPaths, sidecarRequests);

            if (!XmpSidecarService.HasSiblingMediaWithSameStem(mediaPath))
            {
                string stemSidecar = Path.ChangeExtension(mediaPath, XmpSidecarService.SidecarExtension);
                TryQueueSidecarRecycle(stemSidecar, queuedPaths, sidecarRequests);
            }
        }

        if (sidecarRequests.Count == 0) return;

        try
        {
            _recycle(sidecarRequests);
        }
        catch
        {
            // Media deletion already succeeded; ignore best-effort sidecar recycle errors.
        }
    }

    private void TryQueueSidecarRecycle(string sidecarPath, HashSet<string> queuedPaths, List<RecycleRequest> requests)
    {
        if (!queuedPaths.Add(sidecarPath) || !File.Exists(sidecarPath)) return;
        var version = FileVersion.TryCapture(sidecarPath);
        if (version is null) return;

        _watcher?.SuppressPathBriefly(sidecarPath);
        requests.Add(new RecycleRequest(sidecarPath, version.Value));
    }

    public RecycleRestoreResult RestoreFromRecycleBin(IReadOnlyList<RecycledFileRecord> records)
    {
        var restored = new List<RestoredFileRecord>();
        var indexed = new List<MediaItem>();
        var pending = new List<RecycledFileRecord>();
        var failures = new List<string>();

        foreach (var record in records)
        {
            string original = record.Snapshot.FilePath;
            try
            {
                if (FileVersion.TryCapture(record.RecycleDataPath) != record.Version)
                    throw new IOException("The original item is no longer available in the Recycle Bin.");

                if (File.Exists(original) || Directory.Exists(original))
                    throw new IOException("Another item already exists at the original location.");

                Directory.CreateDirectory(Path.GetDirectoryName(original)!);
                _watcher?.SuppressPathBriefly(original);
                File.Move(record.RecycleDataPath, original);
                indexed.Add(record.Snapshot);
                var restoredVersion = FileVersion.TryCapture(original);
                if (restoredVersion is FileVersion version && version.RefersToSameFile(record.Version))
                {
                    restored.Add(new RestoredFileRecord(record.Snapshot, version));
                    string recycleName = Path.GetFileName(record.RecycleDataPath);
                    if (recycleName.StartsWith("$R", StringComparison.OrdinalIgnoreCase))
                    {
                        string info = Path.Combine(Path.GetDirectoryName(record.RecycleDataPath)!, "$I" + recycleName[2..]);
                        if (TryParseRecycleInfoFile(info, out var path, out _) &&
                            string.Equals(path, original, StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(info); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                        }
                    }
                }
                else
                {
                    failures.Add($"'{record.Snapshot.FileName}': The restored file could not be verified for Redo.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pending.Add(record);
                failures.Add($"'{record.Snapshot.FileName}': {ex.Message}");
            }
        }

        if (indexed.Count > 0)
        {
            try { _database.UpsertMediaBatch(indexed); }
            catch (SqliteException ex) { failures.Add($"Files were restored, but the library index could not be updated: {ex.Message}"); }
        }
        return new RecycleRestoreResult(restored, pending, failures);
    }

    public static bool TryParseRecycleInfoFile(string infoFilePath, out string originalPath, out DateTime deletedUtc)
    {
        originalPath = string.Empty;
        deletedUtc = DateTime.MinValue;

        try
        {
            byte[] bytes = File.ReadAllBytes(infoFilePath);
            if (bytes.Length < 28) return false;

            long version = BitConverter.ToInt64(bytes, 0);
            long fileTime = BitConverter.ToInt64(bytes, 16);
            if (fileTime > 0)
            {
                deletedUtc = DateTime.FromFileTimeUtc(fileTime);
            }

            if (version == 2)
            {
                int charCount = BitConverter.ToInt32(bytes, 24);
                if (charCount <= 0) return false;
                int byteLen = Math.Min(charCount * 2, bytes.Length - 28);
                if (byteLen <= 0) return false;
                originalPath = Encoding.Unicode.GetString(bytes, 28, byteLen).TrimEnd('\0');
                return !string.IsNullOrWhiteSpace(originalPath);
            }

            if (version == 1)
            {
                int maxBytes = bytes.Length - 24;
                string raw = Encoding.Unicode.GetString(bytes, 24, maxBytes);
                int nullIdx = raw.IndexOf('\0');
                originalPath = nullIdx >= 0 ? raw[..nullIdx] : raw;
                return !string.IsNullOrWhiteSpace(originalPath);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }
}
