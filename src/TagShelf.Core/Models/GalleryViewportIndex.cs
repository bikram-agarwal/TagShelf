using Windows.Foundation;

namespace TagShelf.Core.Models;

/// <summary>Indexes the layout's vertically ordered rows or columns for viewport intersection.</summary>
internal sealed class GalleryViewportIndex
{
    private readonly Rect[] _boxes;
    private readonly List<int>[]? _columns;

    public GalleryViewportIndex(Rect[] boxes, bool masonry)
    {
        _boxes = boxes;
        if (!masonry) return;

        // Masonry tiles in the same column are disjoint and already in top-to-bottom order.
        var columnsByX = new Dictionary<double, List<int>>();
        for (int index = 0; index < boxes.Length; index++)
        {
            if (!columnsByX.TryGetValue(boxes[index].X, out var column))
            {
                column = [];
                columnsByX.Add(boxes[index].X, column);
            }
            column.Add(index);
        }
        _columns = columnsByX.Values.ToArray();
    }

    public void CollectVisible(double top, double bottom, List<int> visible)
    {
        visible.Clear();
        if (_columns is null)
        {
            CollectStrip(null, _boxes.Length, top, bottom, visible);
            return;
        }

        foreach (var column in _columns) CollectStrip(column, column.Count, top, bottom, visible);
        visible.Sort(); // Keep WinUI's realization order in item order, across columns.
    }

    private void CollectStrip(List<int>? column, int count, double top, double bottom, List<int> visible)
    {
        int first = 0;
        int end = count;
        while (first < end)
        {
            int middle = first + (end - first) / 2;
            int index = column is null ? middle : column[middle];
            if (_boxes[index].Bottom < top) first = middle + 1;
            else end = middle;
        }

        for (int position = first; position < count; position++)
        {
            int index = column is null ? position : column[position];
            if (_boxes[index].Top > bottom) break;
            visible.Add(index);
        }
    }
}
