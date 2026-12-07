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

    /// <summary>Natural case-insensitive comparison: numeric runs compare by value ("Name (6)" before "Name (59)"),
    /// and non-digit characters compare with ASCII case folding. Registered as SQLite's NATURAL_NOCASE collation.</summary>
    public static int CompareNames(string? left, string? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return -1;
        if (right is null) return 1;

        int leftIndex = 0;
        int rightIndex = 0;
        int zeroTieBreak = 0;

        while (leftIndex < left.Length && rightIndex < right.Length)
        {
            char leftChar = left[leftIndex];
            char rightChar = right[rightIndex];

            if (IsAsciiDigit(leftChar) && IsAsciiDigit(rightChar))
            {
                int leftStart = leftIndex;
                while (leftIndex < left.Length && IsAsciiDigit(left[leftIndex])) leftIndex++;
                int leftEnd = leftIndex;

                int rightStart = rightIndex;
                while (rightIndex < right.Length && IsAsciiDigit(right[rightIndex])) rightIndex++;
                int rightEnd = rightIndex;

                int leftSig = leftStart;
                while (leftSig < leftEnd && left[leftSig] == '0') leftSig++;
                int rightSig = rightStart;
                while (rightSig < rightEnd && right[rightSig] == '0') rightSig++;

                int leftSigLen = leftEnd - leftSig;
                int rightSigLen = rightEnd - rightSig;
                if (leftSigLen != rightSigLen) return leftSigLen < rightSigLen ? -1 : 1;

                for (int offset = 0; offset < leftSigLen; offset++)
                {
                    char leftDigit = left[leftSig + offset];
                    char rightDigit = right[rightSig + offset];
                    if (leftDigit != rightDigit) return leftDigit < rightDigit ? -1 : 1;
                }

                if (zeroTieBreak == 0)
                {
                    int leftRunLen = leftEnd - leftStart;
                    int rightRunLen = rightEnd - rightStart;
                    if (leftRunLen != rightRunLen) zeroTieBreak = leftRunLen < rightRunLen ? -1 : 1;
                }
            }
            else
            {
                char foldedLeft = FoldAscii(leftChar);
                char foldedRight = FoldAscii(rightChar);
                if (foldedLeft != foldedRight) return foldedLeft < foldedRight ? -1 : 1;
                leftIndex++;
                rightIndex++;
            }
        }

        if (leftIndex < left.Length) return 1;
        if (rightIndex < right.Length) return -1;
        return zeroTieBreak;
    }

    private static bool IsAsciiDigit(char value) => value is >= '0' and <= '9';

    private static char FoldAscii(char value) => value is >= 'A' and <= 'Z' ? (char)(value + ('a' - 'A')) : value;
}
