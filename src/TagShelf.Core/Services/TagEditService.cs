using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Resources;
using TagShelf.Core.Scanning;
using TagShelf.Core.Storage;

namespace TagShelf.Core.Services;

/// <summary>A file's size, modified time and OneDrive online-only state as they are on disk right after a metadata write
/// (writing hydrates an online-only file, so that flag usually flips to false).</summary>
public sealed record FileStamp(long SizeBytes, DateTime LastWriteTimeUtc, bool IsCloudOnly);

/// <param name="UpdatedFiles">Per edited file (case-insensitive path), what the write left on disk — the same values the
/// index was just given. Writing tags or a rating grows the file, and changes its modified time unless that is preserved,
/// so anything showing or sorting by size / modified time has to take these over.</param>
public sealed record TagWriteResult(
    int SucceededCount,
    IReadOnlyList<(string FilePath, string Error)> Failures,
    IReadOnlyList<FileTagSnapshot>? AppliedTags = null,
    IReadOnlyList<FileRatingSnapshot>? AppliedRatings = null,
    IReadOnlyDictionary<string, FileStamp>? UpdatedFiles = null,
    bool HasPendingHistory = false,
    bool WasCancelled = false);

/// <summary>
/// Handles instant auto-save tag & rating writes to disk + SQLite index updates + Undo/Redo history.
/// </summary>
public sealed class TagEditService
{
    private readonly LibraryDatabase _database;
    private readonly IMetadataService _metadataService;
    private readonly LibraryWatcher? _watcher;
    private readonly Func<bool> _preserveDateModifiedProvider;

    // Edits finish on thread-pool threads while the UI reads these to enable/disable Undo and Redo,
    // and Stack<T> is not safe for that; every access goes through _historyLock.
    private readonly object _historyLock = new();
    private readonly SemaphoreSlim _operationsGate = new(1, 1);
    private readonly Stack<MetadataEditAction> _undoStack = new();
    private readonly Stack<MetadataEditAction> _redoStack = new();

    public bool CanUndo { get { lock (_historyLock) return _undoStack.Count > 0; } }
    public bool CanRedo { get { lock (_historyLock) return _redoStack.Count > 0; } }
    public string? NextUndoDescription { get { lock (_historyLock) return _undoStack.Count > 0 ? _undoStack.Peek().Description : null; } }
    public string? NextRedoDescription { get { lock (_historyLock) return _redoStack.Count > 0 ? _redoStack.Peek().Description : null; } }

    public void DiscardRedoHistory()
    {
        lock (_historyLock) _redoStack.Clear();
    }

    public TagEditService(
        LibraryDatabase database,
        IMetadataService metadataService,
        Func<bool> preserveDateModifiedProvider,
        LibraryWatcher? watcher = null)
    {
        _database = database;
        _metadataService = metadataService;
        _preserveDateModifiedProvider = preserveDateModifiedProvider;
        _watcher = watcher;
    }

    public Task<TagWriteResult> AddTagAsync(IReadOnlyList<MediaItem> items, string tagToAdd, CancellationToken cancellationToken = default)
    {
        var cleanTag = tagToAdd.Trim();
        if (cleanTag.Length == 0 || items.Count == 0)
        {
            return Task.FromResult(new TagWriteResult(0, []));
        }

        var changes = new List<FileTagSnapshot>();
        foreach (var item in items)
        {
            if (item.Tags.Contains(cleanTag, StringComparer.OrdinalIgnoreCase)) continue;
            var next = new List<string>(item.Tags) { cleanTag };
            changes.Add(new FileTagSnapshot(item.FilePath, item.Tags.ToArray(), next));
        }

        var description = items.Count == 1
            ? $"Add tag '{cleanTag}'"
            : $"Add tag '{cleanTag}' to {changes.Count} files";

        return ApplyNewActionAsync(new MetadataEditAction(description, TagChanges: changes), cancellationToken);
    }

    public Task<TagWriteResult> RemoveTagAsync(IReadOnlyList<MediaItem> items, string tagToRemove, CancellationToken cancellationToken = default)
    {
        var cleanTag = tagToRemove.Trim();
        if (cleanTag.Length == 0 || items.Count == 0)
        {
            return Task.FromResult(new TagWriteResult(0, []));
        }

        var changes = new List<FileTagSnapshot>();
        foreach (var item in items)
        {
            if (!item.Tags.Contains(cleanTag, StringComparer.OrdinalIgnoreCase)) continue;
            var next = item.Tags.Where(existing => !existing.Equals(cleanTag, StringComparison.OrdinalIgnoreCase)).ToList();
            changes.Add(new FileTagSnapshot(item.FilePath, item.Tags.ToArray(), next));
        }

        var description = items.Count == 1
            ? $"Remove tag '{cleanTag}'"
            : $"Remove tag '{cleanTag}' from {changes.Count} files";

        return ApplyNewActionAsync(new MetadataEditAction(description, TagChanges: changes), cancellationToken);
    }

    public Task<TagWriteResult> ApplyTagDiffAsync(
        IReadOnlyList<MediaItem> items,
        IReadOnlyList<string> tagsToAdd,
        IReadOnlyList<string> tagsToRemove,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0 || (tagsToAdd.Count == 0 && tagsToRemove.Count == 0))
        {
            return Task.FromResult(new TagWriteResult(0, []));
        }

        var changes = BuildTagDiffChanges(items, tagsToAdd, tagsToRemove);

        var description = items.Count == 1
            ? "Update tags"
            : $"Update tags on {changes.Count} files";

        return ApplyNewActionAsync(new MetadataEditAction(description, TagChanges: changes), cancellationToken);
    }

    public Task<TagWriteResult> SetRatingAsync(IReadOnlyList<MediaItem> items, int newRating, CancellationToken cancellationToken = default)
    {
        int clamped = Math.Clamp(newRating, 0, 5);
        if (items.Count == 0)
        {
            return Task.FromResult(new TagWriteResult(0, []));
        }

        var changes = BuildRatingChanges(items, clamped);

        var label = clamped == 0 ? "Clear rating" : $"Set rating to {clamped}★";
        var description = items.Count == 1 ? label : $"{label} on {changes.Count} files";

        return ApplyNewActionAsync(new MetadataEditAction(description, RatingChanges: changes), cancellationToken);
    }

    /// <summary>
    /// Tag diff and rating in ONE history entry, so a single Undo reverses both and the write touches each file once.
    /// </summary>
    public Task<TagWriteResult> ApplyTagDiffAndRatingAsync(
        IReadOnlyList<MediaItem> items,
        IReadOnlyList<string> tagsToAdd,
        IReadOnlyList<string> tagsToRemove,
        int newRating,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            return Task.FromResult(new TagWriteResult(0, []));
        }

        int clamped = Math.Clamp(newRating, 0, 5);
        var tagChanges = BuildTagDiffChanges(items, tagsToAdd, tagsToRemove);
        var ratingChanges = BuildRatingChanges(items, clamped);

        return ApplyNewActionAsync(
            new MetadataEditAction(Strings.UndoDescriptionTagAndRating, TagChanges: tagChanges, RatingChanges: ratingChanges),
            cancellationToken);
    }

    private static List<FileTagSnapshot> BuildTagDiffChanges(
        IReadOnlyList<MediaItem> items,
        IReadOnlyList<string> tagsToAdd,
        IReadOnlyList<string> tagsToRemove)
    {
        var addList = WindowsPropertyMetadataService.NormalizeTags(tagsToAdd);
        var removeSet = new HashSet<string>(
            WindowsPropertyMetadataService.NormalizeTags(tagsToRemove),
            StringComparer.OrdinalIgnoreCase);

        var changes = new List<FileTagSnapshot>();
        foreach (var item in items)
        {
            var next = item.Tags
                .Where(existing => !removeSet.Contains(existing))
                .ToList();

            foreach (var toAdd in addList)
            {
                if (!next.Contains(toAdd, StringComparer.OrdinalIgnoreCase))
                {
                    next.Add(toAdd);
                }
            }

            bool changed = next.Count != item.Tags.Count ||
                           !next.OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                                .SequenceEqual(item.Tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

            if (changed)
            {
                changes.Add(new FileTagSnapshot(item.FilePath, item.Tags.ToArray(), next));
            }
        }

        return changes;
    }

    private static List<FileRatingSnapshot> BuildRatingChanges(IReadOnlyList<MediaItem> items, int clampedRating)
    {
        var changes = new List<FileRatingSnapshot>();
        foreach (var item in items)
        {
            if (item.Rating == clampedRating) continue;
            changes.Add(new FileRatingSnapshot(item.FilePath, item.Rating, clampedRating));
        }

        return changes;
    }

    public async Task<TagWriteResult> RenameTagGloballyAsync(string oldTag, string newTag, CancellationToken cancellationToken = default)
    {
        var cleanOld = oldTag.Trim();
        var cleanNew = newTag.Trim();
        if (cleanOld.Length == 0 || cleanNew.Length == 0 || cleanOld.Equals(cleanNew, StringComparison.Ordinal))
        {
            return new TagWriteResult(0, []);
        }

        var affectedItems = await Task.Run(() => _database.QueryMedia(requiredTags: [cleanOld]), cancellationToken);
        var changes = new List<FileTagSnapshot>(affectedItems.Count);

        foreach (var item in affectedItems)
        {
            var next = item.Tags
                .Select(existing => existing.Equals(cleanOld, StringComparison.OrdinalIgnoreCase) ? cleanNew : existing)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            changes.Add(new FileTagSnapshot(item.FilePath, item.Tags.ToArray(), next));
        }

        var description = $"Rename '{cleanOld}' → '{cleanNew}' ({changes.Count} files)";
        return await ApplyNewActionAsync(new MetadataEditAction(description, TagChanges: changes), cancellationToken);
    }

    public async Task<TagWriteResult> DeleteTagGloballyAsync(string tagToDelete, CancellationToken cancellationToken = default)
    {
        var cleanTag = tagToDelete.Trim();
        if (cleanTag.Length == 0)
        {
            return new TagWriteResult(0, []);
        }

        var affectedItems = await Task.Run(() => _database.QueryMedia(requiredTags: [cleanTag]), cancellationToken);
        var changes = new List<FileTagSnapshot>(affectedItems.Count);

        foreach (var item in affectedItems)
        {
            var next = item.Tags
                .Where(existing => !existing.Equals(cleanTag, StringComparison.OrdinalIgnoreCase))
                .ToList();

            changes.Add(new FileTagSnapshot(item.FilePath, item.Tags.ToArray(), next));
        }

        var description = $"Delete tag '{cleanTag}' ({changes.Count} files)";
        return await ApplyNewActionAsync(new MetadataEditAction(description, TagChanges: changes), cancellationToken);
    }

    public Task<TagWriteResult> UndoAsync(CancellationToken cancellationToken = default)
        => ReplayAsync(undo: true, cancellationToken);

    public Task<TagWriteResult> RedoAsync(CancellationToken cancellationToken = default)
        => ReplayAsync(undo: false, cancellationToken);

    private async Task<TagWriteResult> ApplyNewActionAsync(MetadataEditAction action, CancellationToken cancellationToken)
    {
        await _operationsGate.WaitAsync(cancellationToken);
        try
        {
            var result = await ApplyActionAsync(action, cancellationToken);
            if (result.SucceededCount > 0)
            {
                lock (_historyLock)
                {
                    _undoStack.Push(new MetadataEditAction(action.Description, result.AppliedTags, result.AppliedRatings));
                    _redoStack.Clear();
                }
            }
            return result;
        }
        finally
        {
            _operationsGate.Release();
        }
    }

    private async Task<TagWriteResult> ReplayAsync(bool undo, CancellationToken cancellationToken)
    {
        await _operationsGate.WaitAsync(cancellationToken);
        var source = undo ? _undoStack : _redoStack;
        var destination = undo ? _redoStack : _undoStack;
        try
        {
            MetadataEditAction action;
            lock (_historyLock)
            {
                if (source.Count == 0) return new TagWriteResult(0, []);
                action = source.Pop();
            }

            try
            {
                var replay = undo
                    ? new MetadataEditAction(action.Description,
                        action.TagChanges?.Select(change => new FileTagSnapshot(change.FilePath, change.NewTags, change.PreviousTags)).ToList(),
                        action.RatingChanges?.Select(change => new FileRatingSnapshot(change.FilePath, change.NewRating, change.PreviousRating)).ToList())
                    : action;
                var result = await ApplyActionAsync(replay, cancellationToken);
                var appliedTags = result.AppliedTags?.Select(change => change.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var appliedRatings = result.AppliedRatings?.Select(change => change.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var pending = new MetadataEditAction(action.Description,
                    action.TagChanges?.Where(change => appliedTags?.Contains(change.FilePath) != true).ToList(),
                    action.RatingChanges?.Where(change => appliedRatings?.Contains(change.FilePath) != true).ToList());
                bool hasPending = pending.TagChanges is { Count: > 0 } || pending.RatingChanges is { Count: > 0 };

                lock (_historyLock)
                {
                    if (hasPending) source.Push(pending);
                    if (result.SucceededCount > 0)
                    {
                        destination.Push(new MetadataEditAction(action.Description,
                            action.TagChanges?.Where(change => appliedTags?.Contains(change.FilePath) == true).ToList(),
                            action.RatingChanges?.Where(change => appliedRatings?.Contains(change.FilePath) == true).ToList()));
                    }
                }
                return result with { HasPendingHistory = hasPending };
            }
            catch
            {
                lock (_historyLock) source.Push(action);
                throw;
            }
        }
        finally
        {
            _operationsGate.Release();
        }
    }

    /// <summary>The tags in the new list that were already on the file under a different capitalisation ("summer" → "Summer").</summary>
    private static IReadOnlyList<string>? RespelledTags(FileTagSnapshot change)
    {
        List<string>? respelled = null;
        foreach (var tag in change.NewTags)
        {
            bool sameWordDifferentCase = change.PreviousTags.Any(previous =>
                previous.Equals(tag, StringComparison.OrdinalIgnoreCase) && !previous.Equals(tag, StringComparison.Ordinal));
            if (sameWordDifferentCase && !change.PreviousTags.Contains(tag, StringComparer.Ordinal))
            {
                (respelled ??= []).Add(tag);
            }
        }
        return respelled;
    }

    private Task<TagWriteResult> ApplyActionAsync(MetadataEditAction action, CancellationToken cancellationToken)
    {
        int totalChanges = (action.TagChanges?.Count ?? 0) + (action.RatingChanges?.Count ?? 0);
        if (totalChanges == 0)
        {
            return Task.FromResult(new TagWriteResult(0, []));
        }

        return Task.Run(() =>
        {
            bool preserveTimestamp = _preserveDateModifiedProvider();
            var failures = new List<(string FilePath, string Error)>();
            var succeededTags = new List<FileTagSnapshot>();
            var succeededRatings = new List<FileRatingSnapshot>();
            var updatedFiles = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);

            // What each written file now looks like on disk. They go into the index in ONE transaction at the end (one
            // connection, one orphan-tag sweep) instead of one per file — and also if the batch is cancelled half way,
            // so the index never lags behind files that were already written.
            var pendingIndexEdits = new List<IndexedFileEdit>();

            bool cancelled = false;
            try
            {
                if (action.TagChanges is { Count: > 0 })
                {
                    foreach (var change in action.TagChanges)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            SuppressMediaAndSidecars(change.FilePath);
                            _metadataService.WriteTags(change.FilePath, change.NewTags, preserveTimestamp);
                            succeededTags.Add(change);

                            var fileInfo = new FileInfo(change.FilePath);
                            bool isCloudOnly = OneDriveHelper.IsCloudOnlyPlaceholder(fileInfo.Attributes);
                            var sidecarStamp = XmpSidecarService.GetSidecarStamp(change.FilePath);
                            pendingIndexEdits.Add(new IndexedFileEdit(
                                change.FilePath, change.NewTags, null, fileInfo.Length, fileInfo.LastWriteTimeUtc, isCloudOnly,
                                RespelledTags(change), sidecarStamp.SizeBytes, sidecarStamp.LastWriteTicks));
                            updatedFiles[change.FilePath] = new FileStamp(fileInfo.Length, fileInfo.LastWriteTimeUtc, isCloudOnly);
                        }
                        catch (Exception ex)
                        {
                            failures.Add((change.FilePath, ex.Message));
                        }
                    }
                }

                if (action.RatingChanges is { Count: > 0 })
                {
                    foreach (var change in action.RatingChanges)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            SuppressMediaAndSidecars(change.FilePath);
                            _metadataService.WriteRating(change.FilePath, change.NewRating, preserveTimestamp);
                            succeededRatings.Add(change);

                            var fileInfo = new FileInfo(change.FilePath);
                            bool isCloudOnly = OneDriveHelper.IsCloudOnlyPlaceholder(fileInfo.Attributes);
                            var sidecarStamp = XmpSidecarService.GetSidecarStamp(change.FilePath);
                            pendingIndexEdits.Add(new IndexedFileEdit(
                                change.FilePath, null, change.NewRating, fileInfo.Length, fileInfo.LastWriteTimeUtc, isCloudOnly,
                                SidecarSizeBytes: sidecarStamp.SizeBytes, SidecarLastWriteTicks: sidecarStamp.LastWriteTicks));
                            updatedFiles[change.FilePath] = new FileStamp(fileInfo.Length, fileInfo.LastWriteTimeUtc, isCloudOnly);
                        }
                        catch (Exception ex)
                        {
                            failures.Add((change.FilePath, ex.Message));
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
            }
            finally
            {
                if (pendingIndexEdits.Count > 0)
                {
                    try
                    {
                        _database.ApplyFileEdits(pendingIndexEdits);
                    }
                    catch (Exception ex)
                    {
                        // The on-disk writes still belong in history even if SQLite could not record them.
                        foreach (var path in updatedFiles.Keys)
                        {
                            failures.Add((path, $"Saved to the file, but the library index could not be updated: {ex.Message}"));
                        }
                    }
                }
            }

            int succeeded = succeededTags.Count + succeededRatings.Count;
            if (cancelled && succeeded == 0) cancellationToken.ThrowIfCancellationRequested();
            return new TagWriteResult(succeeded, failures, succeededTags, succeededRatings, updatedFiles, WasCancelled: cancelled);
        }, cancellationToken);
    }

    private void SuppressMediaAndSidecars(string mediaFilePath)
    {
        if (_watcher is null) return;
        _watcher.SuppressPathBriefly(mediaFilePath);
        foreach (string sidecarPath in XmpSidecarService.GetCandidateSidecarPaths(mediaFilePath))
        {
            _watcher.SuppressPathBriefly(sidecarPath);
        }
    }
}
