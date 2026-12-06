using System.Collections.Concurrent;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;

namespace TagShelf.Core.Scanning;

/// <summary>
/// Watches all configured root folders for external additions, modifications, renames, and deletions,
/// while suppressing events caused by TagShelf's own tag writes.
/// </summary>
public sealed class LibraryWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, DateTime> _suppressedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _pendingChanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _debounceTimer;

    public event Action<IReadOnlyDictionary<string, long>>? FilesChanged;

    public LibraryWatcher()
    {
        _debounceTimer = new Timer(FlushPendingChanges, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void SuppressPathBriefly(string filePath)
    {
        _suppressedPaths[filePath] = DateTime.UtcNow.AddSeconds(3);
    }

    public void UpdateRoots(IReadOnlyList<RootFolder> roots, bool enabled)
    {
        StopAll();
        if (!enabled) return;

        foreach (var root in roots)
        {
            if (!Directory.Exists(root.FolderPath)) continue;

            try
            {
                var watcher = new FileSystemWatcher(root.FolderPath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };

                long rootId = root.Id;
                watcher.Created += (_, args) => QueueChange(args.FullPath, rootId);
                watcher.Changed += (_, args) => QueueChange(args.FullPath, rootId);
                watcher.Deleted += (_, args) => QueueChange(args.FullPath, rootId);
                watcher.Renamed += (_, args) =>
                {
                    QueueChange(args.OldFullPath, rootId);
                    QueueChange(args.FullPath, rootId);
                };

                _watchers.Add(watcher);
            }
            catch
            {
                // Ignore inaccessible roots
            }
        }
    }

    private void QueueChange(string fullPath, long rootId)
    {
        if (!SupportedMediaFormats.IsSupported(Path.GetExtension(fullPath))) return;

        if (_suppressedPaths.TryGetValue(fullPath, out var expiresUtc))
        {
            if (DateTime.UtcNow <= expiresUtc) return;
            _suppressedPaths.TryRemove(fullPath, out _);
        }

        _pendingChanges[fullPath] = rootId;
        _debounceTimer.Change(600, Timeout.Infinite);
    }

    private void FlushPendingChanges(object? state)
    {
        if (_pendingChanges.IsEmpty) return;

        var snapshot = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _pendingChanges)
        {
            if (_pendingChanges.TryRemove(pair.Key, out var rootId))
            {
                snapshot[pair.Key] = rootId;
            }
        }

        if (snapshot.Count > 0)
        {
            FilesChanged?.Invoke(snapshot);
        }
    }

    public void StopAll()
    {
        foreach (var watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        _debounceTimer.Dispose();
        StopAll();
    }
}
