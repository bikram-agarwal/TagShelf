using TagShelf.Core.Models;

namespace TagShelf.Core.Storage;

/// <summary>
/// The in-memory twin of the ORDER BY clauses in <see cref="LibraryDatabase.QueryMedia"/>. After an edit changes a file's
/// size or modified time the app uses it to put just those items back in order, because re-running the query would
/// recreate every item (thumbnails, scroll position, group state). Keep the two in step — the tests compare them on real
/// query results.
/// </summary>
public static class MediaOrdering
{
    /// <summary>Sort fields whose value is stored on the file itself, so a metadata write can change it.</summary>
    public static bool DependsOnFileStamp(MediaSortField field) =>
        field is MediaSortField.Created or MediaSortField.Modified or MediaSortField.Size;

    public static IComparer<MediaItem> CreateComparer(MediaSortField field, bool descending) =>
        Comparer<MediaItem>.Create((a, b) => Compare(a, b, field, descending));

    public static int Compare(MediaItem a, MediaItem b, MediaSortField field, bool descending)
    {
        if (field == MediaSortField.Name)
        {
            int byName = CompareNames(a.FileName, b.FileName);
            return descending ? -byName : byName;
        }

        int byKey = field switch
        {
            MediaSortField.Created => CreatedTicks(a).CompareTo(CreatedTicks(b)),
            MediaSortField.Modified => a.LastWriteTimeUtc.Ticks.CompareTo(b.LastWriteTimeUtc.Ticks),
            MediaSortField.Dimension => ((long)a.Width * a.Height).CompareTo((long)b.Width * b.Height),
            MediaSortField.Duration => a.DurationSeconds.CompareTo(b.DurationSeconds),
            MediaSortField.Size => a.FileSizeBytes.CompareTo(b.FileSizeBytes),
            _ => 0
        };

        // Like the SQL, ties always fall back to the name, ascending, whatever the direction.
        return byKey != 0 ? (descending ? -byKey : byKey) : CompareNames(a.FileName, b.FileName);
    }

    // "Created" falls back to the modified time for files that have no creation time.
    private static long CreatedTicks(MediaItem item) =>
        item.CreationTimeUtc.Ticks > 0 ? item.CreationTimeUtc.Ticks : item.LastWriteTimeUtc.Ticks;

    /// <summary>SQLite's NOCASE: only A–Z fold to lower case; everything else compares by code point.</summary>
    private static int CompareNames(string a, string b)
    {
        int length = Math.Min(a.Length, b.Length);
        for (int index = 0; index < length; index++)
        {
            char left = FoldAscii(a[index]);
            char right = FoldAscii(b[index]);
            if (left != right) return left < right ? -1 : 1;
        }
        return a.Length.CompareTo(b.Length);
    }

    private static char FoldAscii(char value) => value is >= 'A' and <= 'Z' ? (char)(value + ('a' - 'A')) : value;
}
