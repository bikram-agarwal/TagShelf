using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace TagShelf.App.Shell;

/// <summary>
/// Simple variable-width wrapping panel so tag chips always size to their full natural width
/// without clipping long tag names or "(2/3)" multi-select badges.
/// </summary>
public sealed class WrapPanel : Panel
{
    public double HorizontalSpacing { get; set; } = 6;
    public double VerticalSpacing { get; set; } = 6;

    protected override Size MeasureOverride(Size availableSize)
    {
        double maxWidth = double.IsInfinity(availableSize.Width) ? double.MaxValue : availableSize.Width;
        double currentX = 0;
        double currentY = 0;
        double lineHeight = 0;
        double maxLineWidth = 0;

        foreach (var child in Children)
        {
            child.Measure(new Size(maxWidth, double.PositiveInfinity));
            var desired = child.DesiredSize;

            if (currentX > 0 && currentX + desired.Width > maxWidth)
            {
                maxLineWidth = Math.Max(maxLineWidth, currentX - HorizontalSpacing);
                currentX = 0;
                currentY += lineHeight + VerticalSpacing;
                lineHeight = 0;
            }

            currentX += desired.Width + HorizontalSpacing;
            lineHeight = Math.Max(lineHeight, desired.Height);
        }

        maxLineWidth = Math.Ceiling(Math.Max(maxLineWidth, Math.Max(0, currentX - HorizontalSpacing)));
        double totalHeight = Math.Ceiling(currentY + lineHeight);
        return new Size(maxLineWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double currentX = 0;
        double currentY = 0;
        double lineHeight = 0;

        foreach (var child in Children)
        {
            var desired = child.DesiredSize;
            if (currentX > 0 && currentX + desired.Width > finalSize.Width + 1.0)
            {
                currentX = 0;
                currentY += lineHeight + VerticalSpacing;
                lineHeight = 0;
            }

            double offsetY = Math.Max(0, (lineHeight - desired.Height) / 2);
            child.Arrange(new Rect(currentX, currentY + offsetY, desired.Width, desired.Height));
            currentX += desired.Width + HorizontalSpacing;
            lineHeight = Math.Max(lineHeight, desired.Height);
        }

        return finalSize;
    }
}
