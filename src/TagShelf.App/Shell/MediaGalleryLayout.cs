using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TagShelf.App.ViewModels;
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

    protected override void InitializeForContextCore(VirtualizingLayoutContext context)
    {
        context.LayoutState = new LayoutState();
    }

    protected override void UninitializeForContextCore(VirtualizingLayoutContext context)
    {
        context.LayoutState = null;
    }

    protected override void OnItemsChangedCore(VirtualizingLayoutContext context, object source, NotifyCollectionChangedEventArgs args)
    {
        if (context.LayoutState is LayoutState state)
        {
            state.IsDirty = true;
            state.Realized.Clear();
        }
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        int itemCount = context.ItemCount;
        var state = context.LayoutState as LayoutState ?? new LayoutState();
        context.LayoutState = state;
        state.Realized.Clear();

        if (itemCount == 0)
        {
            state.Boxes = [];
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

            state.LastWidth = containerWidth;
            state.LastItemCount = itemCount;
            state.LastMode = mode;
            state.LastTargetSize = targetSize;
            state.LastSpacing = spacing;
            state.IsDirty = false;
        }

        // Guard against an uninitialized/infinite RealizationRect on first measure pass so we NEVER
        // realize the entire library synchronously (which would hang the UI thread on large libraries).
        var realizationRect = context.RealizationRect;
        double minY;
        double maxY;
        if (realizationRect.Height > 0 && !double.IsInfinity(realizationRect.Height) && !double.IsNaN(realizationRect.Height))
        {
            double clampedHeight = Math.Min(realizationRect.Height, 4000);
            minY = realizationRect.Top - 250;
            maxY = realizationRect.Top + clampedHeight + 250;
        }
        else if (realizationRect.Height == 0 && (realizationRect.Top < -1 || realizationRect.Top > state.ContainerHeight + 1))
        {
            // Empty off-screen realization rect for a non-visible group: realize nothing.
            return new Size(containerWidth, Math.Max(0, state.ContainerHeight));
        }
        else
        {
            minY = 0;
            maxY = 1200;
        }

        // Default ElementRealizationOptions.None lets WinUI's ItemsRepeater automatically recycle
        // any elements not requested in this measure pass — zero orphaned or piled-up tiles.
        for (int idx = 0; idx < state.Boxes.Length; idx++)
        {
            var box = state.Boxes[idx];
            if (box.Bottom < minY || box.Top > maxY) continue;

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
