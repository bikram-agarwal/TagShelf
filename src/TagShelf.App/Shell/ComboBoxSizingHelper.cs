using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Foundation.Collections;

namespace TagShelf.App.Shell;

/// <summary>
/// Dynamically computes a <see cref="ComboBox"/>'s <see cref="FrameworkElement.MinWidth"/>
/// from the rendered width of its widest option plus the control's horizontal chrome
/// (padding, borders, and dropdown chevron column), avoiding hardcoded minimum widths.
/// </summary>
public static class ComboBoxSizingHelper
{
    private const double DefaultDropDownGlyphColumnWidth = 32.0;
    private const double RoundingBuffer = 2.0;

    private static readonly ConditionalWeakTable<ComboBox, VectorChangedEventHandler<object>> ItemChangedHandlers = new();

    public static readonly DependencyProperty AutoMinWidthProperty =
        DependencyProperty.RegisterAttached(
            "AutoMinWidth",
            typeof(bool),
            typeof(ComboBoxSizingHelper),
            new PropertyMetadata(false, OnAutoMinWidthChanged));

    public static bool GetAutoMinWidth(ComboBox element) =>
        (bool)element.GetValue(AutoMinWidthProperty);

    public static void SetAutoMinWidth(ComboBox element, bool value) =>
        element.SetValue(AutoMinWidthProperty, value);

    private static void OnAutoMinWidthChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is not ComboBox comboBox)
        {
            return;
        }

        bool enabled = args.NewValue is true;
        if (enabled)
        {
            comboBox.Loaded += OnComboBoxLoaded;
            comboBox.Unloaded += OnComboBoxUnloaded;

            if (comboBox.IsLoaded)
            {
                AttachItemsChanged(comboBox);
                UpdateMinWidth(comboBox);
            }
        }
        else
        {
            comboBox.Loaded -= OnComboBoxLoaded;
            comboBox.Unloaded -= OnComboBoxUnloaded;
            DetachItemsChanged(comboBox);
            comboBox.ClearValue(FrameworkElement.MinWidthProperty);
        }
    }

    private static void OnComboBoxLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not ComboBox comboBox)
        {
            return;
        }

        AttachItemsChanged(comboBox);
        UpdateMinWidth(comboBox);
    }

    private static void OnComboBoxUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is ComboBox comboBox)
        {
            DetachItemsChanged(comboBox);
        }
    }

    private static void AttachItemsChanged(ComboBox comboBox)
    {
        if (ItemChangedHandlers.TryGetValue(comboBox, out _))
        {
            return;
        }

        VectorChangedEventHandler<object> handler = (_, _) => UpdateMinWidth(comboBox);
        ItemChangedHandlers.Add(comboBox, handler);
        comboBox.Items.VectorChanged += handler;
    }

    private static void DetachItemsChanged(ComboBox comboBox)
    {
        if (ItemChangedHandlers.TryGetValue(comboBox, out var handler))
        {
            comboBox.Items.VectorChanged -= handler;
            ItemChangedHandlers.Remove(comboBox);
        }
    }

    public static void UpdateMinWidth(ComboBox comboBox)
    {
        if (comboBox.HorizontalAlignment == HorizontalAlignment.Stretch)
        {
            return;
        }

        comboBox.ApplyTemplate();

        double maxContentWidth = 0;
        TextBlock? measureBlock = null;
        var unconstrainedSize = new Size(double.PositiveInfinity, double.PositiveInfinity);

        void MeasureText(string? candidateText)
        {
            if (string.IsNullOrEmpty(candidateText))
            {
                return;
            }

            measureBlock ??= new TextBlock
            {
                FontFamily = comboBox.FontFamily,
                FontSize = comboBox.FontSize,
                FontWeight = comboBox.FontWeight,
                FontStyle = comboBox.FontStyle,
                FontStretch = comboBox.FontStretch,
                CharacterSpacing = comboBox.CharacterSpacing,
                TextWrapping = TextWrapping.NoWrap
            };

            measureBlock.Text = candidateText;
            measureBlock.Measure(unconstrainedSize);
            if (measureBlock.DesiredSize.Width > maxContentWidth)
            {
                maxContentWidth = measureBlock.DesiredSize.Width;
            }
        }

        MeasureText(comboBox.PlaceholderText);

        foreach (object? item in comboBox.Items)
        {
            object? itemContent = item is ComboBoxItem comboItem ? comboItem.Content : item;
            if (itemContent is string text)
            {
                MeasureText(text);
            }
            else if (itemContent is UIElement contentElement)
            {
                double elementWidth = contentElement.ActualSize.X;
                if (elementWidth <= 0)
                {
                    contentElement.Measure(unconstrainedSize);
                    elementWidth = contentElement.DesiredSize.Width;
                }

                if (elementWidth > maxContentWidth)
                {
                    maxContentWidth = elementWidth;
                }
            }
            else if (itemContent is not null)
            {
                MeasureText(itemContent.ToString());
            }
        }

        if (maxContentWidth <= 0)
        {
            return;
        }

        double horizontalPadding = comboBox.Padding.Left + comboBox.Padding.Right;
        double horizontalBorder = comboBox.BorderThickness.Left + comboBox.BorderThickness.Right;
        double dropDownGlyphColumnWidth = ResolveDropDownGlyphColumnWidth(comboBox);
        double targetMinWidth = Math.Ceiling(
            maxContentWidth + horizontalPadding + horizontalBorder + dropDownGlyphColumnWidth + RoundingBuffer);

        if (double.IsNaN(comboBox.MinWidth) || Math.Abs(comboBox.MinWidth - targetMinWidth) > 0.5)
        {
            comboBox.MinWidth = targetMinWidth;
        }
    }

    private static double ResolveDropDownGlyphColumnWidth(ComboBox comboBox)
    {
        if (VisualTreeHelper.GetChildrenCount(comboBox) > 0
            && VisualTreeHelper.GetChild(comboBox, 0) is Grid layoutRoot
            && layoutRoot.ColumnDefinitions.Count >= 2)
        {
            ColumnDefinition glyphColumn = layoutRoot.ColumnDefinitions[1];
            if (glyphColumn.ActualWidth > 0)
            {
                return glyphColumn.ActualWidth;
            }

            if (glyphColumn.Width.IsAbsolute && glyphColumn.Width.Value > 0)
            {
                return glyphColumn.Width.Value;
            }
        }

        return DefaultDropDownGlyphColumnWidth;
    }
}
