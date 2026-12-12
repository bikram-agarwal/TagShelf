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
    IReadOnlyDictionary<string, FileStamp>? UpdatedFiles = null);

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
    private readonly Stack<MetadataEditAction> _undoStack = new();
    private readonly Stack<MetadataEditAction> _redoStack = new();

    public bool CanUndo { get { lock (_historyLock) return _undoStack.Count > 0; } }
    public bool CanRedo { get { lock (_historyLock) return _redoStack.Count > 0; } }
    public string? NextUndoDescription { get { lock (_historyLock) return _undoStack.Count > 0 ? _undoStack.Peek().Description : null; } }
    public string? NextRedoDescription { get { lock (_historyLock) return _redoStack.Count > 0 ? _redoStack.Peek().Description : null; } }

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

        return ApplyActionAsync(new MetadataEditAction(description, TagChanges: changes), recordForUndo: true, cancellationToken);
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

        return ApplyActionAsync(new MetadataEditAction(description, TagChanges: changes), recordForUndo: true, cancellationToken);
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

        return ApplyActionAsync(new MetadataEditAction(description, TagChanges: changes), recordForUndo: true, cancellationToken);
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

        return ApplyActionAsync(new MetadataEditAction(description, RatingChanges: changes), recordForUndo: true, cancellationToken);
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

        return ApplyActionAsync(
            new MetadataEditAction(Strings.UndoDescriptionTagAndRating, TagChanges: tagChanges, RatingChanges: ratingChanges),
            recordForUndo: true,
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
        return await ApplyActionAsync(new MetadataEditAction(description, TagChanges: changes), recordForUndo: true, cancellationToken);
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
        return await ApplyActionAsync(new MetadataEditAction(description, TagChanges: changes), recordForUndo: true, cancellationToken);
    }

    public async Task<TagWriteResult> UndoAsync(CancellationToken cancellationToken = default)
    {
        MetadataEditAction action;
        lock (_historyLock)
        {
            if (_undoStack.Count == 0) return new TagWriteResult(0, []);
            action = _undoStack.Pop();
        }

        var reversedTags = action.TagChanges?
            .Select(change => new FileTagSnapshot(change.FilePath, change.NewTags, change.PreviousTags))
            .ToList();
        var reversedRatings = action.RatingChanges?
            .Select(change => new FileRatingSnapshot(change.FilePath, change.NewRating, change.PreviousRating))
            .ToList();

        TagWriteResult result;
        try
        {
            result = await ApplyActionAsync(
                new MetadataEditAction(action.Description, reversedTags, reversedRatings),
                recordForUndo: false,
                cancellationToken);
        }
        catch
        {
            lock (_historyLock) _undoStack.Push(action);   // nothing was undone; keep it available
            throw;
        }

        lock (_historyLock)
        {
            // If not a single file could be reverted, the action is still pending: keep it so the user can retry.
            if (result.SucceededCount > 0) _redoStack.Push(action);
            else _undoStack.Push(action);
        }
        return result;
    }

    public async Task<TagWriteResult> RedoAsync(CancellationToken cancellationToken = default)
    {
        MetadataEditAction action;
        lock (_historyLock)
        {
            if (_redoStack.Count == 0) return new TagWriteResult(0, []);
            action = _redoStack.Pop();
        }

        TagWriteResult result;
        try
        {
            result = await ApplyActionAsync(action, recordForUndo: false, cancellationToken);
        }
        catch
        {
            lock (_historyLock) _redoStack.Push(action);
            throw;
        }

        lock (_historyLock)
        {
            if (result.SucceededCount > 0) _undoStack.Push(action);
            else _redoStack.Push(action);
        }
        return result;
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

    private Task<TagWriteResult> ApplyActionAsync(MetadataEditAction action, bool recordForUndo, CancellationToken cancellationToken)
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

            try
            {
                if (action.TagChanges is { Count: > 0 })
                {
                    foreach (var change in action.TagChanges)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            _watcher?.SuppressPathBriefly(change.FilePath);
                            _metadataService.WriteTags(change.FilePath, change.NewTags, preserveTimestamp);

                            var fileInfo = new FileInfo(change.FilePath);
                            bool isCloudOnly = OneDriveHelper.IsCloudOnlyPlaceholder(fileInfo.Attributes);
                            pendingIndexEdits.Add(new IndexedFileEdit(
                                change.FilePath, change.NewTags, null, fileInfo.Length, fileInfo.LastWriteTimeUtc, isCloudOnly,
                                RespelledTags(change)));
                            updatedFiles[change.FilePath] = new FileStamp(fileInfo.Length, fileInfo.LastWriteTimeUtc, isCloudOnly);
                            succeededTags.Add(change);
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
                            _watcher?.SuppressPathBriefly(change.FilePath);
                            _metadataService.WriteRating(change.FilePath, change.NewRating, preserveTimestamp);

                            var fileInfo = new FileInfo(change.FilePath);
                            bool isCloudOnly = OneDriveHelper.IsCloudOnlyPlaceholder(fileInfo.Attributes);
                            pendingIndexEdits.Add(new IndexedFileEdit(
                                change.FilePath, null, change.NewRating, fileInfo.Length, fileInfo.LastWriteTimeUtc, isCloudOnly));
                            updatedFiles[change.FilePath] = new FileStamp(fileInfo.Length, fileInfo.LastWriteTimeUtc, isCloudOnly);
                            succeededRatings.Add(change);
                        }
                        catch (Exception ex)
                        {
                            failures.Add((change.FilePath, ex.Message));
                        }
                    }
                }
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
                        // The files were written but the index could not be told. Report them as failed rather than
                        // pretending all is well; the next scan notices the changed files and re-reads them.
                        var failedPaths = new HashSet<string>(pendingIndexEdits.Select(edit => edit.FilePath), StringComparer.OrdinalIgnoreCase);
                        succeededTags.RemoveAll(change => failedPaths.Contains(change.FilePath));
                        succeededRatings.RemoveAll(change => failedPaths.Contains(change.FilePath));
                        foreach (var path in failedPaths)
                        {
                            updatedFiles.Remove(path);
                            failures.Add((path, $"Saved to the file, but the library index could not be updated: {ex.Message}"));
                        }
                    }
                }
            }

            int succeeded = succeededTags.Count + succeededRatings.Count;
            if (recordForUndo && succeeded > 0)
            {
                lock (_historyLock)
                {
                    _undoStack.Push(new MetadataEditAction(
                        action.Description,
                        succeededTags.Count > 0 ? succeededTags : null,
                        succeededRatings.Count > 0 ? succeededRatings : null));
                    _redoStack.Clear();
                }
            }

            return new TagWriteResult(succeeded, failures, succeededTags, succeededRatings, updatedFiles);
        }, cancellationToken);
    }
}
