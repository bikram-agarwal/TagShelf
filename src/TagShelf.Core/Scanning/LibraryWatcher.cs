using System.Collections.Concurrent;
using TagShelf.Core.Diagnostics;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Storage;

namespace TagShelf.Core.Scanning;

/// <summary>
/// What the watcher noticed since the last batch. Both maps are path -> id of the root folder it belongs to.
/// </summary>
/// <param name="Files">Media files that were added, changed, renamed or deleted.</param>
/// <param name="Folders">
/// Folders (or whole roots, after the watcher lost events) whose contents must be re-synced. Moving, renaming or
/// deleting a folder is reported by the OS as one event for the folder, never as events for the files inside it.
/// Nested folders are already folded into their outermost parent.
/// </param>
public sealed record LibraryChanges(
    IReadOnlyDictionary<string, long> Files,
    IReadOnlyDictionary<string, long> Folders);

/// <summary>
/// Watches all configured root folders for external additions, modifications, renames, and deletions,
/// while suppressing events caused by TagShelf's own tag writes.
/// </summary>
public sealed class LibraryWatcher : IDisposable
{
    // The default 8 KB buffer overflows (and silently drops events) when a few hundred files land at once.
    private const int WatcherBufferBytes = 64 * 1024;
    private const int DebounceMilliseconds = 600;

    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, DateTime> _suppressedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _suppressedFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _pendingFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _pendingFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _debounceTimer;
    private int _flushing;
    private volatile bool _disposed;
    private string? _watchedSignature;

    public event Action<LibraryChanges>? ChangesDetected;

    public LibraryWatcher()
    {
        _debounceTimer = new Timer(FlushPendingChanges, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void SuppressPathBriefly(string filePath)
    {
        _suppressedPaths[filePath] = DateTime.UtcNow.AddSeconds(3);
    }

    public void SuppressFolderBriefly(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        string normalized = Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _suppressedFolders[normalized] = DateTime.UtcNow.AddSeconds(3);
    }

    public void UpdateRoots(IReadOnlyList<RootFolder> roots, bool enabled)
    {
        // Called after every scan and every settings save. Tearing down and recreating every watcher for an unchanged
        // list loses events in the gap and costs a handle per folder, so only act when what to watch actually changed
        // (including a folder that has appeared or vanished, e.g. a drive being plugged in).
        var signature = enabled
            ? string.Join('|', roots.Select(root => $"{root.Id}:{root.FolderPath}:{(Directory.Exists(root.FolderPath) ? 1 : 0)}"))
            : null;
        if (string.Equals(signature, _watchedSignature, StringComparison.Ordinal) && (!enabled || _watchers.Count > 0 || roots.Count == 0))
        {
            return;
        }

        StopAll();
        _watchedSignature = signature;   // after StopAll, which clears it
        if (!enabled) return;

        foreach (var root in roots)
        {
            if (!Directory.Exists(root.FolderPath)) continue;

            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(root.FolderPath)
                {
                    IncludeSubdirectories = true,
                    // DirectoryName is what makes moving, renaming or deleting a folder visible at all.
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = WatcherBufferBytes
                };

                long rootId = root.Id;
                string rootPath = root.FolderPath;
                watcher.Created += (_, args) => QueueChange(args.FullPath, rootId, mayBeFolder: true);
                watcher.Changed += (_, args) => QueueChange(args.FullPath, rootId, mayBeFolder: false);
                watcher.Deleted += (_, args) => QueueChange(args.FullPath, rootId, mayBeFolder: true);
                watcher.Renamed += (_, args) =>
                {
                    QueueRename(args.OldFullPath, args.FullPath, rootId);
                };
                // Buffer overflow (or a dropped network connection): events were lost, so the only safe recovery is to
                // look at the whole root again.
                watcher.Error += (_, errorArgs) =>
                {
                    DiagnosticLog.Warn("Watcher", $"FileSystemWatcher error on root #{rootId}; scheduling full root resync.", errorArgs.GetException());
                    QueueFolder(rootPath, rootId);
                };

                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex)
            {
                watcher?.Dispose();
                DiagnosticLog.Warn("Watcher", $"Could not watch root #{root.Id}.", ex);
            }
        }

        DiagnosticLog.Verbose("Watcher", $"Active file system watchers: {_watchers.Count} (enabled={enabled}).");
    }

    private void QueueRename(string oldPath, string newPath, long rootId)
    {
        if (string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
        {
            // Scan the parent so enumeration supplies the real spelling, even if a pending event used the old case.
            if (!IsSuppressed(newPath) && Path.GetDirectoryName(newPath) is string parent) QueueFolder(parent, rootId);
            return;
        }

        if (Directory.Exists(newPath))
        {
            QueueFolder(oldPath, rootId);
            QueueFolder(newPath, rootId);
            return;
        }

        QueueChange(oldPath, rootId, mayBeFolder: true);
        QueueChange(newPath, rootId, mayBeFolder: true);
    }

    private void QueueChange(string fullPath, long rootId, bool mayBeFolder)
    {
        if (_disposed) return;
        if (mayBeFolder && Directory.Exists(fullPath))
        {
            QueueFolder(fullPath, rootId);
            return;
        }

        bool isMissing = mayBeFolder && !File.Exists(fullPath);
        if (SupportedMediaFormats.IsSupported(Path.GetExtension(fullPath)))
        {
            if (IsSuppressed(fullPath)) return;

            _pendingFiles[fullPath] = rootId;
            ArmTimer();
        }
        else if (XmpSidecarService.IsSidecarPath(fullPath))
        {
            if (IsSuppressed(fullPath)) return;

            foreach (string pairedMediaPath in XmpSidecarService.FindPairedMediaPathsForSidecar(fullPath))
            {
                if (IsSuppressed(pairedMediaPath)) continue;
                _pendingFiles[pairedMediaPath] = rootId;
                ArmTimer();
            }
        }

        // A vanished path can be a directory even when its name has an extension, including a media extension.
        // Reconciling that prefix also covers move-outs, which arrive as a delete with no matching creation.
        if (isMissing) QueueFolder(fullPath, rootId);
    }

    private bool IsSuppressed(string fullPath)
    {
        var now = DateTime.UtcNow;
        if (_suppressedPaths.TryGetValue(fullPath, out var expiresUtc))
        {
            if (now <= expiresUtc) return true;
            _suppressedPaths.TryRemove(fullPath, out _);
        }

        string? parent = Path.GetDirectoryName(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrEmpty(parent) && _suppressedFolders.TryGetValue(parent, out var folderExpiresUtc))
        {
            if (now <= folderExpiresUtc) return true;
            _suppressedFolders.TryRemove(parent, out _);
        }
        return false;
    }

    private void QueueFolder(string folderPath, long rootId)
    {
        if (_disposed) return;
        _pendingFolders[folderPath] = rootId;
        ArmTimer();
    }

    private void ArmTimer()
    {
        try
        {
            _debounceTimer.Change(DebounceMilliseconds, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // Shutting down; nobody is listening any more.
        }
    }

    private void FlushPendingChanges(object? state)
    {
        if (_disposed) return;

        // A batch can take a while to process (a folder sync reads metadata). Don't run two at once;
        // come back once the running one is done.
        if (Interlocked.Exchange(ref _flushing, 1) == 1)
        {
            ArmTimer();
            return;
        }

        try
        {
            if (_pendingFiles.IsEmpty && _pendingFolders.IsEmpty) return;

            var folders = CollapseNestedFolders(DrainPending(_pendingFolders));
            var files = DrainPending(_pendingFiles);

            if (files.Count > 0 || folders.Count > 0)
            {
                DiagnosticLog.Verbose("Watcher", $"Dispatching external change batch: {files.Count} file(s), {folders.Count} folder(s).");
                try
                {
                    ChangesDetected?.Invoke(new LibraryChanges(files, folders));
                }
                catch (Exception ex)
                {
                    // This runs on a timer thread, where an escaping exception would take the whole process down.
                    // A failed sync is picked up again by the next scan.
                    DiagnosticLog.Error("Watcher", "External change handler threw an exception.", ex);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _flushing, 0);
        }
    }

    private static Dictionary<string, long> DrainPending(ConcurrentDictionary<string, long> pending)
    {
        var snapshot = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in pending)
        {
            if (pending.TryRemove(pair.Key, out var rootId))
            {
                snapshot[pair.Key] = rootId;
            }
        }
        return snapshot;
    }

    /// <summary>
    /// Drops every folder that lies inside another folder of the same batch: syncing the outer folder already covers it,
    /// and a copied folder tree otherwise produces one event (and one sync) per subfolder.
    /// </summary>
    private static Dictionary<string, long> CollapseNestedFolders(Dictionary<string, long> folders)
    {
        if (folders.Count < 2) return folders;

        var kept = new List<string>();
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        // Shortest paths first, so a parent is always seen before anything inside it.
        foreach (var path in folders.Keys.OrderBy(path => path.Length))
        {
            var withSeparator = PathNormalizer.AsPrefix(path);
            bool covered = kept.Any(parent => withSeparator.StartsWith(parent, StringComparison.OrdinalIgnoreCase));
            if (covered) continue;

            kept.Add(withSeparator);
            result[path] = folders[path];
        }

        return result;
    }

    public void StopAll()
    {
        foreach (var watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
        _watchers.Clear();
        _watchedSignature = null;
    }

    public void Dispose()
    {
        // Stop the event sources first; only then is it safe to dispose the timer they arm.
        _disposed = true;
        StopAll();
        _debounceTimer.Dispose();
    }
}
