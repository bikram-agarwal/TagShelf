using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Scanning;
using TagShelf.Core.Storage;

namespace TagShelf.Core.Services;

public sealed record TagWriteResult(
    int SucceededCount,
    IReadOnlyList<(string FilePath, string Error)> Failures,
    IReadOnlyList<FileTagSnapshot>? AppliedTags = null,
    IReadOnlyList<FileRatingSnapshot>? AppliedRatings = null);

/// <summary>
/// Handles instant auto-save tag & rating writes to disk + SQLite index updates + Undo/Redo history.
/// </summary>
public sealed class TagEditService
{
    private readonly LibraryDatabase _database;
    private readonly IMetadataService _metadataService;
    private readonly LibraryWatcher? _watcher;
    private readonly Func<bool> _preserveDateModifiedProvider;

    private readonly Stack<MetadataEditAction> _undoStack = new();
    private readonly Stack<MetadataEditAction> _redoStack = new();

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public string? NextUndoDescription => _undoStack.Count > 0 ? _undoStack.Peek().Description : null;
    public string? NextRedoDescription => _redoStack.Count > 0 ? _redoStack.Peek().Description : null;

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

        var changes = new List<FileRatingSnapshot>();
        foreach (var item in items)
        {
            if (item.Rating == clamped) continue;
            changes.Add(new FileRatingSnapshot(item.FilePath, item.Rating, clamped));
        }

        var label = clamped == 0 ? "Clear rating" : $"Set rating to {clamped}★";
        var description = items.Count == 1 ? label : $"{label} on {changes.Count} files";

        return ApplyActionAsync(new MetadataEditAction(description, RatingChanges: changes), recordForUndo: true, cancellationToken);
    }

    public Task<TagWriteResult> RenameTagGloballyAsync(string oldTag, string newTag, CancellationToken cancellationToken = default)
    {
        var cleanOld = oldTag.Trim();
        var cleanNew = newTag.Trim();
        if (cleanOld.Length == 0 || cleanNew.Length == 0 || cleanOld.Equals(cleanNew, StringComparison.Ordinal))
        {
            return Task.FromResult(new TagWriteResult(0, []));
        }

        var affectedItems = _database.QueryMedia(requiredTags: [cleanOld]);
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
        return ApplyActionAsync(new MetadataEditAction(description, TagChanges: changes), recordForUndo: true, cancellationToken);
    }

    public Task<TagWriteResult> DeleteTagGloballyAsync(string tagToDelete, CancellationToken cancellationToken = default)
    {
        var cleanTag = tagToDelete.Trim();
        if (cleanTag.Length == 0)
        {
            return Task.FromResult(new TagWriteResult(0, []));
        }

        var affectedItems = _database.QueryMedia(requiredTags: [cleanTag]);
        var changes = new List<FileTagSnapshot>(affectedItems.Count);

        foreach (var item in affectedItems)
        {
            var next = item.Tags
                .Where(existing => !existing.Equals(cleanTag, StringComparison.OrdinalIgnoreCase))
                .ToList();

            changes.Add(new FileTagSnapshot(item.FilePath, item.Tags.ToArray(), next));
        }

        var description = $"Delete tag '{cleanTag}' ({changes.Count} files)";
        return ApplyActionAsync(new MetadataEditAction(description, TagChanges: changes), recordForUndo: true, cancellationToken);
    }

    public async Task<TagWriteResult> UndoAsync(CancellationToken cancellationToken = default)
    {
        if (_undoStack.Count == 0) return new TagWriteResult(0, []);

        var action = _undoStack.Pop();
        var reversedTags = action.TagChanges?
            .Select(change => new FileTagSnapshot(change.FilePath, change.NewTags, change.PreviousTags))
            .ToList();
        var reversedRatings = action.RatingChanges?
            .Select(change => new FileRatingSnapshot(change.FilePath, change.NewRating, change.PreviousRating))
            .ToList();

        var result = await ApplyActionAsync(
            new MetadataEditAction(action.Description, reversedTags, reversedRatings),
            recordForUndo: false,
            cancellationToken);

        if (result.SucceededCount > 0)
        {
            _redoStack.Push(action);
        }
        return result;
    }

    public async Task<TagWriteResult> RedoAsync(CancellationToken cancellationToken = default)
    {
        if (_redoStack.Count == 0) return new TagWriteResult(0, []);

        var action = _redoStack.Pop();
        var result = await ApplyActionAsync(action, recordForUndo: false, cancellationToken);
        if (result.SucceededCount > 0)
        {
            _undoStack.Push(action);
        }
        return result;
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
                        _database.UpdateFileTags(change.FilePath, change.NewTags, fileInfo.Length, fileInfo.LastWriteTimeUtc);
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
                        _database.UpdateFileRating(change.FilePath, change.NewRating, fileInfo.Length, fileInfo.LastWriteTimeUtc);
                        succeededRatings.Add(change);
                    }
                    catch (Exception ex)
                    {
                        failures.Add((change.FilePath, ex.Message));
                    }
                }
            }

            int succeeded = succeededTags.Count + succeededRatings.Count;
            if (recordForUndo && succeeded > 0)
            {
                _undoStack.Push(new MetadataEditAction(
                    action.Description,
                    succeededTags.Count > 0 ? succeededTags : null,
                    succeededRatings.Count > 0 ? succeededRatings : null));
                _redoStack.Clear();
            }

            return new TagWriteResult(succeeded, failures, succeededTags, succeededRatings);
        }, cancellationToken);
    }
}
