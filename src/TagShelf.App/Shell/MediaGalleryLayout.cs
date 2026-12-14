using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TagShelf.App.ViewModels;
using TagShelf.Core.Models;
using Windows.Foundation;

namespace TagShelf.App.Shell;

/// <summary>
/// Non-virtualizing vertical stack layout for outer section containers that host nested virtualizing
/// <see cref="ItemsRepeater"/>s. Avoids WinUI 3's <see cref="StackLayout"/> height-estimation
/// <see cref="LayoutCycleException"/> when scrolling back up through variably sized groups, while
/// keeping every inner tile repeater fully virtualized.
/// </summary>
public sealed class NonVirtualizingStackLayout : NonVirtualizingLayout
{
    public double Spacing { get; set; } = 8.0;

    protected override Size MeasureOverride(NonVirtualizingLayoutContext context, Size availableSize)
    {
        double totalHeight = 0;
        double maxWidth = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        double spacing = Math.Max(0, Spacing);
        var children = context.Children;
        var childConstraint = new Size(availableSize.Width, double.PositiveInfinity);

        for (int index = 0; index < children.Count; index++)
        {
            var child = children[index];
            child.Measure(childConstraint);
            if (index > 0) totalHeight += spacing;
            totalHeight += child.DesiredSize.Height;
            if (double.IsInfinity(availableSize.Width) && child.DesiredSize.Width > maxWidth)
            {
                maxWidth = child.DesiredSize.Width;
            }
        }

        return new Size(maxWidth, totalHeight);
    }

    protected override Size ArrangeOverride(NonVirtualizingLayoutContext context, Size finalSize)
    {
        double currentY = 0;
        double spacing = Math.Max(0, Spacing);
        var children = context.Children;

        for (int index = 0; index < children.Count; index++)
        {
            var child = children[index];
            double height = child.DesiredSize.Height;
            child.Arrange(new Rect(0, currentY, finalSize.Width, height));
            currentY += height + spacing;
        }

        return new Size(finalSize.Width, Math.Max(finalSize.Height, Math.Max(0, currentY - spacing)));
    }
}

/// <summary>
/// Turns an <see cref="ItemsRepeater"/>'s <c>RealizationRect</c> into the band of a custom virtualizing layout that should
/// hold elements. Shared by <see cref="UniformVirtualizingGridLayout"/> and <see cref="MediaGalleryLayout"/>, which sit in
/// nested repeaters (one per group) where most of the repeaters are off screen at any time.
/// </summary>
internal static class RealizationBand
{
    private const double MaxBandHeight = 4000.0;
    private const double Margin = 250.0;
    private const double UnboundedHostHeight = 1200.0;

    /// <summary>
    /// False when nothing should be realized: the repeater has no viewport yet (its first measure is handed an empty rect at
    /// the origin, and it measures again once the ScrollViewer reports one), or the window lies wholly above or below the
    /// layout's own extent. Treating those like "unknown, realize the first screenful" made every group of a grouped view
    /// build a screenful of tiles at once, and kept a row of tiles alive in every group below the viewport.
    /// </summary>
    public static bool TryGet(Rect realizationRect, double layoutHeight, out double minY, out double maxY)
    {
        minY = 0.0;
        maxY = 0.0;

        // A host with no bound at all (not a ScrollViewer): never realize the whole collection in one go.
        if (double.IsNaN(realizationRect.Height) || double.IsInfinity(realizationRect.Height) || double.IsNaN(realizationRect.Top))
        {
            maxY = UnboundedHostHeight;
            return true;
        }

        if (realizationRect.Height <= 0) return false;

        // The repeater's window is its viewport plus a cache buffer on each side, so the visible rows sit in its middle.
        // Cap the height around that middle: capping from the top would cut off the visible rows in a tall window.
        double height = Math.Min(realizationRect.Height, MaxBandHeight);
        double centre = realizationRect.Top + (realizationRect.Height / 2.0);
        minY = centre - (height / 2.0) - Margin;
        maxY = centre + (height / 2.0) + Margin;
        return maxY >= 0.0 && minY <= layoutHeight;
    }
}

/// <summary>
/// What the custom virtualizing layouts do with their tiles when the repeater's items change wholesale (a Reset).
/// </summary>
internal static class RealizedTiles
{
    /// <summary>
    /// Lets go of the tiles the layout realized last. An ItemsRepeater whose ItemsSource is replaced (or set to null) only
    /// tells its layout and leaves the old tiles where they are until its next measure, and a hidden repeater is never
    /// measured: a collapsed group, or a group element sitting in the outer repeater's pool, kept every tile it had (with
    /// its thumbnail) for as long as the app ran, and a tile reused for the same index after a swap kept showing the old
    /// item. Built-in layouts recycle their elements here; so do these. A Reset of the collection itself has already
    /// cleared them in the repeater, so only tiles it still counts as realized are recycled (twice would corrupt its pool).
    /// </summary>
    public static void Recycle(VirtualizingLayoutContext context, List<(int Index, UIElement Element)> realized)
    {
        foreach (var (_, element) in realized)
        {
            if (VisualTreeHelper.GetParent(element) is ItemsRepeater repeater && repeater.GetElementIndex(element) >= 0)
            {
                context.RecycleElement(element);
            }
        }
        realized.Clear();
    }
}

/// <summary>
/// Deterministic virtualizing uniform grid layout for grouped Card/Tile sections hosted inside
/// <see cref="NonVirtualizingStackLayout"/>. Replaces WinUI 3's <see cref="UniformGridLayout"/>, whose
/// scroll-anchoring and size-estimation updates inside nested repeaters cause two-stage mouse-wheel resistance.
/// </summary>
public sealed class UniformVirtualizingGridLayout : VirtualizingLayout
{
    public static readonly DependencyProperty ItemWidthProperty =
        DependencyProperty.Register(
            nameof(ItemWidth),
            typeof(double),
            typeof(UniformVirtualizingGridLayout),
            new PropertyMetadata(180.0, OnLayoutPropertyChanged));

    public static readonly DependencyProperty ItemHeightProperty =
        DependencyProperty.Register(
            nameof(ItemHeight),
            typeof(double),
            typeof(UniformVirtualizingGridLayout),
            new PropertyMetadata(180.0, OnLayoutPropertyChanged));

    public static readonly DependencyProperty ColumnSpacingProperty =
        DependencyProperty.Register(
            nameof(ColumnSpacing),
            typeof(double),
            typeof(UniformVirtualizingGridLayout),
            new PropertyMetadata(2.0, OnLayoutPropertyChanged));

    public static readonly DependencyProperty RowSpacingProperty =
        DependencyProperty.Register(
            nameof(RowSpacing),
            typeof(double),
            typeof(UniformVirtualizingGridLayout),
            new PropertyMetadata(2.0, OnLayoutPropertyChanged));

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    public double ColumnSpacing
    {
        get => (double)GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    public double RowSpacing
    {
        get => (double)GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    private static void OnLayoutPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is UniformVirtualizingGridLayout layout)
        {
            layout.InvalidateMeasure();
        }
    }

    private sealed class UniformState
    {
        public int Columns { get; set; } = 1;
        public double CellWidth { get; set; } = 180.0;
        public double CellHeight { get; set; } = 180.0;
        public double ColumnSpacing { get; set; } = 2.0;
        public double RowSpacing { get; set; } = 2.0;
        public double ContainerHeight { get; set; }
        public List<(int Index, UIElement Element)> Realized { get; } = [];
    }

    private UniformState? _lastState;

    /// <summary>The column count computed in the most recent measure pass, or 0 if not yet measured.</summary>
    public int CurrentColumns => _lastState?.Columns ?? 0;

    protected override void InitializeForContextCore(VirtualizingLayoutContext context)
    {
        context.LayoutState = new UniformState();
    }

    protected override void UninitializeForContextCore(VirtualizingLayoutContext context)
    {
        if (ReferenceEquals(_lastState, context.LayoutState)) _lastState = null;
        context.LayoutState = null;
    }

    protected override void OnItemsChangedCore(VirtualizingLayoutContext context, object source, NotifyCollectionChangedEventArgs args)
    {
        if (context.LayoutState is UniformState state)
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) RealizedTiles.Recycle(context, state.Realized);
            else state.Realized.Clear();
        }
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        int itemCount = context.ItemCount;
        var state = context.LayoutState as UniformState ?? new UniformState();
        context.LayoutState = state;
        _lastState = state;
        state.Realized.Clear();

        if (itemCount == 0)
        {
            state.ContainerHeight = 0;
            return new Size(0, 0);
        }

        double containerWidth = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? 800.0
            : availableSize.Width;

        double cellWidth = Math.Max(40.0, ItemWidth);
        double cellHeight = Math.Max(40.0, ItemHeight);
        double colSpacing = Math.Max(0.0, ColumnSpacing);
        double rowSpacing = Math.Max(0.0, RowSpacing);
        int columns = Math.Max(1, (int)Math.Floor((containerWidth + colSpacing) / (cellWidth + colSpacing)));
        int totalRows = (itemCount + columns - 1) / columns;
        double rowPitch = cellHeight + rowSpacing;
        double totalHeight = totalRows > 0 ? (totalRows * rowPitch) - rowSpacing : 0.0;

        state.Columns = columns;
        state.CellWidth = cellWidth;
        state.CellHeight = cellHeight;
        state.ColumnSpacing = colSpacing;
        state.RowSpacing = rowSpacing;
        state.ContainerHeight = totalHeight;

        // Only the rows inside the repeater's realization window get tiles: a group that is off screen (above or below
        // the viewport), or one the repeater has not been given a viewport for yet, realizes nothing.
        if (!RealizationBand.TryGet(context.RealizationRect, totalHeight, out double minY, out double maxY))
        {
            return new Size(containerWidth, Math.Max(0.0, totalHeight));
        }

        int firstRow = Math.Max(0, (int)Math.Floor(minY / rowPitch));
        int lastRow = Math.Min(totalRows - 1, (int)Math.Floor(maxY / rowPitch));
        if (firstRow > lastRow)
        {
            return new Size(containerWidth, Math.Max(0.0, totalHeight));
        }

        int firstIndex = firstRow * columns;
        int lastIndex = Math.Min(itemCount - 1, ((lastRow + 1) * columns) - 1);
        var cellSize = new Size(cellWidth, cellHeight);

        for (int index = firstIndex; index <= lastIndex; index++)
        {
            var element = context.GetOrCreateElementAt(index);
            element.Measure(cellSize);
            state.Realized.Add((index, element));
        }

        return new Size(containerWidth, Math.Max(0.0, totalHeight));
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        if (context.LayoutState is not UniformState state || state.Realized.Count == 0)
        {
            return new Size(finalSize.Width, Math.Max(0.0, (context.LayoutState as UniformState)?.ContainerHeight ?? finalSize.Height));
        }

        double colPitch = state.CellWidth + state.ColumnSpacing;
        double rowPitch = state.CellHeight + state.RowSpacing;

        foreach (var (index, element) in state.Realized)
        {
            int row = index / state.Columns;
            int col = index % state.Columns;
            element.Arrange(new Rect(col * colPitch, row * rowPitch, state.CellWidth, state.CellHeight));
        }

        return new Size(finalSize.Width, Math.Max(0.0, state.ContainerHeight));
    }
}

/// <summary>
/// Virtualized WinUI 3 layout supporting Justified rows (mode 2) and Masonry waterfall columns (mode 3),
/// ported from Lap's calculateJustifiedLayout and calculateMasonryLayout algorithms.
/// </summary>
public sealed class MediaGalleryLayout : VirtualizingLayout
{
    public static readonly DependencyProperty LayoutModeProperty =
        DependencyProperty.Register(
            nameof(LayoutMode),
            typeof(int),
            typeof(MediaGalleryLayout),
            new PropertyMetadata(2, OnLayoutPropertyChanged));

    public static readonly DependencyProperty TargetSizeProperty =
        DependencyProperty.Register(
            nameof(TargetSize),
            typeof(double),
            typeof(MediaGalleryLayout),
            new PropertyMetadata(172.0, OnLayoutPropertyChanged));

    public static readonly DependencyProperty SpacingProperty =
        DependencyProperty.Register(
            nameof(Spacing),
            typeof(double),
            typeof(MediaGalleryLayout),
            new PropertyMetadata(8.0, OnLayoutPropertyChanged));

    public int LayoutMode
    {
        get => (int)GetValue(LayoutModeProperty);
        set => SetValue(LayoutModeProperty, value);
    }

    public double TargetSize
    {
        get => (double)GetValue(TargetSizeProperty);
        set => SetValue(TargetSizeProperty, value);
    }

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    private static void OnLayoutPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is MediaGalleryLayout layout)
        {
            layout.InvalidateMeasure();
        }
    }

    private sealed class LayoutState
    {
        public Rect[] Boxes { get; set; } = [];
        public GalleryViewportIndex? ViewportIndex { get; set; }
        public List<int> VisibleIndices { get; } = [];
        public double[]? Ratios { get; set; }
        public double ContainerHeight { get; set; }
        public double LastWidth { get; set; } = -1;
        public int LastItemCount { get; set; } = -1;
        public int LastMode { get; set; } = -1;
        public double LastTargetSize { get; set; } = -1;
        public double LastSpacing { get; set; } = -1;
        public List<(int Index, UIElement Element)> Realized { get; } = [];
        public bool IsDirty { get; set; } = true;
    }

    private LayoutState? _lastState;

    public bool TryGetItemTop(int itemIndex, out double top)
    {
        var boxes = _lastState?.Boxes;
        if (boxes is not null && (uint)itemIndex < (uint)boxes.Length)
        {
            top = boxes[itemIndex].Y;
            return true;
        }
        top = 0;
        return false;
    }

    /// <summary>Returns the horizontal center of the arranged tile at <paramref name="itemIndex"/>.</summary>
    public bool TryGetItemCenterX(int itemIndex, out double centerX)
    {
        var boxes = _lastState?.Boxes;
        if (boxes is not null && (uint)itemIndex < (uint)boxes.Length)
        {
            centerX = boxes[itemIndex].X + (boxes[itemIndex].Width * 0.5);
            return true;
        }
        centerX = 0;
        return false;
    }

    /// <summary>
    /// Finds the index of the tile visually above or below <paramref name="currentIndex"/> using the
    /// arranged item boxes (handling both variable-count Justified rows and column-based Masonry).
    /// </summary>
    public int FindVerticalNeighborIndex(int currentIndex, bool moveDown)
    {
        var state = _lastState;
        if (state is null || (uint)currentIndex >= (uint)state.Boxes.Length) return -1;

        var boxes = state.Boxes;
        var current = boxes[currentIndex];
        double currentCenterX = current.X + (current.Width * 0.5);
        int mode = state.LastMode >= 0 ? state.LastMode : LayoutMode;

        if (mode == 3)
        {
            // Masonry: each column has fixed X bounds; pick the closest item in the same column.
            int bestIndex = -1;
            double bestY = moveDown ? double.MaxValue : double.MinValue;
            for (int index = 0; index < boxes.Length; index++)
            {
                if (index == currentIndex) continue;
                var candidate = boxes[index];
                if (currentCenterX < candidate.X - 1.0 || currentCenterX > candidate.Right + 1.0) continue;

                if (moveDown)
                {
                    if (candidate.Y >= current.Bottom - 1.0 && candidate.Y < bestY)
                    {
                        bestY = candidate.Y;
                        bestIndex = index;
                    }
                }
                else
                {
                    if (candidate.Bottom <= current.Y + 1.0 && candidate.Y > bestY)
                    {
                        bestY = candidate.Y;
                        bestIndex = index;
                    }
                }
            }
            return bestIndex;
        }

        // Justified: find the nearest row strictly above/below, then pick the tile in that row
        // closest horizontally to currentCenterX (preferring one that spans currentCenterX).
        double targetRowY = moveDown ? double.MaxValue : double.MinValue;
        for (int index = 0; index < boxes.Length; index++)
        {
            var candidate = boxes[index];
            if (moveDown)
            {
                if (candidate.Y >= current.Bottom - 1.0 && candidate.Y < targetRowY)
                {
                    targetRowY = candidate.Y;
                }
            }
            else
            {
                if (candidate.Bottom <= current.Y + 1.0 && candidate.Y > targetRowY)
                {
                    targetRowY = candidate.Y;
                }
            }
        }

        if (moveDown ? targetRowY == double.MaxValue : targetRowY == double.MinValue) return -1;

        return PickClosestInRowByY(boxes, targetRowY, currentCenterX);
    }

    /// <summary>
    /// Finds the tile on the top or bottom edge of this layout closest horizontally to <paramref name="targetCenterX"/>.
    /// </summary>
    public int FindEdgeItemNearX(double targetCenterX, bool fromTop)
    {
        var state = _lastState;
        if (state is null || state.Boxes.Length == 0) return -1;

        var boxes = state.Boxes;
        int mode = state.LastMode >= 0 ? state.LastMode : LayoutMode;

        if (mode == 3)
        {
            // Masonry: pick the top-most (or bottom-most) item in the column nearest to targetCenterX.
            int bestIndex = -1;
            double bestDistance = double.MaxValue;
            double bestY = fromTop ? double.MaxValue : double.MinValue;

            for (int index = 0; index < boxes.Length; index++)
            {
                var candidate = boxes[index];
                double distance = Math.Abs((candidate.X + (candidate.Width * 0.5)) - targetCenterX);
                if (bestIndex < 0 ||
                    distance < bestDistance - 1.0 ||
                    (Math.Abs(distance - bestDistance) <= 1.0 && (fromTop ? candidate.Y < bestY : candidate.Y > bestY)))
                {
                    bestIndex = index;
                    bestDistance = distance;
                    bestY = candidate.Y;
                }
            }
            return bestIndex;
        }

        double edgeY = fromTop ? double.MaxValue : double.MinValue;
        for (int index = 0; index < boxes.Length; index++)
        {
            double itemY = boxes[index].Y;
            if (fromTop ? itemY < edgeY : itemY > edgeY)
            {
                edgeY = itemY;
            }
        }

        return PickClosestInRowByY(boxes, edgeY, targetCenterX);
    }

    private static int PickClosestInRowByY(Rect[] boxes, double rowY, double targetCenterX)
    {
        int bestIndex = -1;
        bool bestContainsX = false;
        double bestDistance = double.MaxValue;

        for (int index = 0; index < boxes.Length; index++)
        {
            var candidate = boxes[index];
            if (Math.Abs(candidate.Y - rowY) >= 4.0) continue;

            bool containsX = targetCenterX >= candidate.X && targetCenterX <= candidate.Right;
            double distance = Math.Abs((candidate.X + (candidate.Width * 0.5)) - targetCenterX);

            if (bestIndex < 0 ||
                (containsX && !bestContainsX) ||
                (containsX == bestContainsX && distance < bestDistance))
            {
                bestIndex = index;
                bestContainsX = containsX;
                bestDistance = distance;
            }
        }

        return bestIndex;
    }

    protected override void InitializeForContextCore(VirtualizingLayoutContext context)
    {
        context.LayoutState = new LayoutState();
    }

    protected override void UninitializeForContextCore(VirtualizingLayoutContext context)
    {
        if (ReferenceEquals(_lastState, context.LayoutState)) _lastState = null;
        context.LayoutState = null;
    }

    protected override void OnItemsChangedCore(VirtualizingLayoutContext context, object source, NotifyCollectionChangedEventArgs args)
    {
        if (context.LayoutState is LayoutState state)
        {
            state.IsDirty = true;
            if (args.Action == NotifyCollectionChangedAction.Reset) RealizedTiles.Recycle(context, state.Realized);
            else state.Realized.Clear();
        }
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        int itemCount = context.ItemCount;
        var state = context.LayoutState as LayoutState ?? new LayoutState();
        context.LayoutState = state;
        _lastState = state;
        state.Realized.Clear();

        if (itemCount == 0)
        {
            state.Boxes = [];
            state.ViewportIndex = null;
            state.VisibleIndices.Clear();
            state.IsDirty = true;
            state.ContainerHeight = 0;
            return new Size(0, 0);
        }

        double containerWidth = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? 800
            : availableSize.Width;

        double targetSize = Math.Clamp(TargetSize, 80, 420);
        double spacing = Math.Max(0, Spacing);
        int mode = LayoutMode;

        bool needsRecompute = state.IsDirty ||
            state.LastItemCount != itemCount ||
            state.LastMode != mode ||
            Math.Abs(state.LastWidth - containerWidth) > 0.5 ||
            Math.Abs(state.LastTargetSize - targetSize) > 0.5 ||
            Math.Abs(state.LastSpacing - spacing) > 0.5;

        if (needsRecompute)
        {
            // The aspect ratios only change with the items. A width, size or mode change (dragging the window edge or the
            // sidebar splitter fires one per frame) re-places the boxes from the ratios already read, instead of asking
            // the repeater for every item again.
            if (state.IsDirty || state.Ratios is null || state.Ratios.Length != itemCount)
            {
                var read = new double[itemCount];
                for (int idx = 0; idx < itemCount; idx++)
                {
                    read[idx] = GetAspectRatio(context.GetItemAt(idx));
                }
                state.Ratios = read;
            }
            var ratios = state.Ratios;

            if (mode == 3)
            {
                (state.Boxes, state.ContainerHeight) = ComputeMasonry(ratios, containerWidth, targetSize, spacing);
            }
            else
            {
                (state.Boxes, state.ContainerHeight) = ComputeJustified(ratios, containerWidth, targetSize, spacing);
            }

            state.ViewportIndex = new GalleryViewportIndex(state.Boxes, masonry: mode == 3);
            state.LastWidth = containerWidth;
            state.LastItemCount = itemCount;
            state.LastMode = mode;
            state.LastTargetSize = targetSize;
            state.LastSpacing = spacing;
            state.IsDirty = false;
        }

        // Only the tiles inside the repeater's realization window get elements: a group that is off screen, or one the
        // repeater has not been given a viewport for yet (its first measure), realizes nothing instead of a screenful.
        // A realization rect that is unbounded still never realizes the entire library synchronously.
        if (!RealizationBand.TryGet(context.RealizationRect, state.ContainerHeight, out double minY, out double maxY))
        {
            return new Size(containerWidth, Math.Max(0, state.ContainerHeight));
        }

        // Default ElementRealizationOptions.None lets WinUI's ItemsRepeater automatically recycle
        // any elements not requested in this measure pass — zero orphaned or piled-up tiles.
        state.ViewportIndex!.CollectVisible(minY, maxY, state.VisibleIndices);
        foreach (int idx in state.VisibleIndices)
        {
            var box = state.Boxes[idx];
            var element = context.GetOrCreateElementAt(idx);
            element.Measure(new Size(Math.Max(1, box.Width), Math.Max(1, box.Height)));
            state.Realized.Add((idx, element));
        }

        return new Size(containerWidth, Math.Max(0, state.ContainerHeight));
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        if (context.LayoutState is not LayoutState state || state.Boxes.Length == 0)
        {
            return finalSize;
        }

        foreach (var (idx, element) in state.Realized)
        {
            if (idx < state.Boxes.Length)
            {
                element.Arrange(state.Boxes[idx]);
            }
        }

        return new Size(finalSize.Width, Math.Max(0, state.ContainerHeight));
    }

    private static double GetAspectRatio(object? item)
    {
        if (item is MediaItemViewModel vm && vm.Model.Width > 0 && vm.Model.Height > 0)
        {
            double ratio = (double)vm.Model.Width / vm.Model.Height;
            return Math.Clamp(ratio, 0.35, 3.5);
        }
        return 1.0;
    }

    private static (Rect[] Boxes, double ContainerHeight) ComputeJustified(
        double[] ratios,
        double containerWidth,
        double targetHeight,
        double spacing)
    {
        var boxes = new Rect[ratios.Length];
        var currentRow = new List<int>();
        double currentRowWidth = 0;
        double currentY = 0;

        void ProcessRow(List<int> rowIndices, bool isLastRow)
        {
            if (rowIndices.Count == 0) return;

            double totalAspect = 0;
            foreach (int rowIdx in rowIndices) totalAspect += ratios[rowIdx];

            double availableWidth = Math.Max(1, containerWidth - (rowIndices.Count - 1) * spacing);
            double rowHeight = !isLastRow
                ? availableWidth / Math.Max(0.1, totalAspect)
                : targetHeight;

            // Clamp extreme single-item rows so portrait photos don't become gigantic
            rowHeight = Math.Clamp(rowHeight, targetHeight * 0.45, targetHeight * 1.85);

            double currentX = 0;
            foreach (int rowIdx in rowIndices)
            {
                double itemWidth = rowHeight * ratios[rowIdx];
                boxes[rowIdx] = new Rect(currentX, currentY, itemWidth, rowHeight);
                currentX += itemWidth + spacing;
            }

            currentY += rowHeight + spacing;
        }

        for (int idx = 0; idx < ratios.Length; idx++)
        {
            double ratio = ratios[idx];
            double scaledWidth = ratio * targetHeight;
            double spacingCost = currentRow.Count > 0 ? spacing : 0;

            if (currentRow.Count > 0 && currentRowWidth + spacingCost + scaledWidth > containerWidth)
            {
                double prevAspect = 0;
                foreach (int rowIdx in currentRow) prevAspect += ratios[rowIdx];

                double prevAvail = Math.Max(1, containerWidth - Math.Max(0, currentRow.Count - 1) * spacing);
                double heightIfBreakBefore = prevAvail / Math.Max(0.1, prevAspect);

                double newAspect = prevAspect + ratio;
                double newAvail = Math.Max(1, containerWidth - currentRow.Count * spacing);
                double heightIfBreakAfter = newAvail / Math.Max(0.1, newAspect);

                if (Math.Abs(heightIfBreakBefore - targetHeight) < Math.Abs(heightIfBreakAfter - targetHeight))
                {
                    ProcessRow(currentRow, isLastRow: false);
                    currentRow.Clear();
                    currentRow.Add(idx);
                    currentRowWidth = scaledWidth;
                }
                else
                {
                    currentRow.Add(idx);
                    ProcessRow(currentRow, isLastRow: false);
                    currentRow.Clear();
                    currentRowWidth = 0;
                }
            }
            else
            {
                currentRow.Add(idx);
                currentRowWidth += scaledWidth + spacingCost;
            }
        }

        if (currentRow.Count > 0)
        {
            ProcessRow(currentRow, isLastRow: true);
        }

        double finalHeight = currentY > 0 ? currentY - spacing : 0;
        return (boxes, finalHeight);
    }

    private static (Rect[] Boxes, double ContainerHeight) ComputeMasonry(
        double[] ratios,
        double containerWidth,
        double targetWidth,
        double spacing)
    {
        var boxes = new Rect[ratios.Length];
        int columnCount = Math.Max(1, (int)Math.Floor((containerWidth + spacing) / (targetWidth + spacing)));
        double columnWidth = Math.Max(40, (containerWidth - (columnCount - 1) * spacing) / columnCount);
        var columnHeights = new double[columnCount];

        for (int idx = 0; idx < ratios.Length; idx++)
        {
            double itemHeight = columnWidth / ratios[idx];

            int shortestCol = 0;
            for (int col = 1; col < columnCount; col++)
            {
                if (columnHeights[col] < columnHeights[shortestCol])
                {
                    shortestCol = col;
                }
            }

            double x = shortestCol * (columnWidth + spacing);
            double y = columnHeights[shortestCol];
            boxes[idx] = new Rect(x, y, columnWidth, itemHeight);
            columnHeights[shortestCol] = y + itemHeight + spacing;
        }

        double maxHeight = 0;
        for (int col = 0; col < columnCount; col++)
        {
            if (columnHeights[col] > maxHeight) maxHeight = columnHeights[col];
        }

        double finalHeight = ratios.Length > 0 && maxHeight > spacing ? maxHeight - spacing : 0;
        return (boxes, finalHeight);
    }
}
