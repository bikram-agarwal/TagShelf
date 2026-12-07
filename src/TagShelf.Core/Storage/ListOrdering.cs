namespace TagShelf.Core.Storage;

public static class ListOrdering
{
    /// <summary>
    /// Puts <paramref name="list"/> in ascending <paramref name="rank"/> order while touching as few items as possible.
    /// Items that are already in order relative to each other (the longest increasing run of ranks) stay where they are;
    /// only the others are removed and re-inserted. On an ObservableCollection that means one remove and one insert per
    /// displaced item instead of a reset, so the UI keeps its realised items, thumbnails and scroll position.
    /// </summary>
    public static void ReorderInPlace<T>(IList<T> list, Func<T, int> rank)
    {
        int count = list.Count;
        if (count < 2) return;

        var ranks = new int[count];
        bool alreadySorted = true;
        for (int index = 0; index < count; index++)
        {
            ranks[index] = rank(list[index]);
            if (index > 0 && ranks[index - 1] >= ranks[index]) alreadySorted = false;
        }
        if (alreadySorted) return;

        bool[] stays = LongestIncreasingRun(ranks);

        var displaced = new List<(T Item, int Rank)>();
        for (int index = count - 1; index >= 0; index--)
        {
            if (stays[index]) continue;
            displaced.Add((list[index], ranks[index]));
            list.RemoveAt(index);
        }
        displaced.Sort((left, right) => left.Rank.CompareTo(right.Rank));

        // The survivors are in rank order, and so are the displaced items: walk both once.
        int position = 0;
        foreach (var (item, itemRank) in displaced)
        {
            while (position < list.Count && rank(list[position]) < itemRank) position++;
            list.Insert(position, item);
            position++;
        }
    }

    /// <summary>Marks one longest strictly increasing subsequence of <paramref name="values"/> (O(n log n)).</summary>
    private static bool[] LongestIncreasingRun(int[] values)
    {
        int count = values.Length;
        var tails = new int[count];     // tails[k] = index of the smallest last value of any increasing run of length k + 1
        var previous = new int[count];
        int length = 0;

        for (int index = 0; index < count; index++)
        {
            int low = 0, high = length;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (values[tails[middle]] < values[index]) low = middle + 1;
                else high = middle;
            }

            previous[index] = low > 0 ? tails[low - 1] : -1;
            tails[low] = index;
            if (low == length) length++;
        }

        var marks = new bool[count];
        for (int index = tails[length - 1]; index >= 0; index = previous[index])
        {
            marks[index] = true;
        }
        return marks;
    }
}
