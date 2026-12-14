using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace TagShelf.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class IntGreaterThanZeroToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is int count && count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public static class ThemeBrushHelper
{
    public static ElementTheme CurrentTheme { get; set; } = ElementTheme.Dark;

    public static Brush ResolveBrush(string resourceKey)
    {
        if (Resolve(resourceKey) is Brush brush)
        {
            return brush;
        }
        return new SolidColorBrush(CurrentTheme == ElementTheme.Light
            ? Microsoft.UI.Colors.Black
            : Microsoft.UI.Colors.White);
    }

    public static object? Resolve(string resourceKey)
    {
        bool isLight = CurrentTheme == ElementTheme.Light;
        string primaryKey = isLight ? "Light" : "Dark";
        string secondaryKey = isLight ? "Light" : "Default";

        var found = FindInThemeDictionaries(Application.Current.Resources, primaryKey, resourceKey)
            ?? FindInThemeDictionaries(Application.Current.Resources, secondaryKey, resourceKey);
        if (found is not null)
        {
            return found;
        }

        // Exact Fluent 2 Light/Dark fallbacks
        return resourceKey switch
        {
            "TextFillColorPrimaryBrush" => new SolidColorBrush(isLight
                ? Windows.UI.Color.FromArgb(0xE4, 0x00, 0x00, 0x00)
                : Microsoft.UI.Colors.White),
            "TextFillColorSecondaryBrush" => new SolidColorBrush(isLight
                ? Windows.UI.Color.FromArgb(0x9E, 0x00, 0x00, 0x00)
                : Windows.UI.Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF)),
            "TextOnAccentFillColorPrimaryBrush" => new SolidColorBrush(isLight
                ? Microsoft.UI.Colors.White
                : Microsoft.UI.Colors.Black),
            "CardBackgroundFillColorDefaultBrush" => new SolidColorBrush(isLight
                ? Windows.UI.Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF)),
            "CardStrokeColorDefaultBrush" => new SolidColorBrush(isLight
                ? Windows.UI.Color.FromArgb(0x0F, 0x00, 0x00, 0x00)
                : Windows.UI.Color.FromArgb(0x19, 0x00, 0x00, 0x00)),
            "DividerStrokeColorDefaultBrush" => new SolidColorBrush(isLight
                ? Windows.UI.Color.FromArgb(0x0F, 0x00, 0x00, 0x00)
                : Windows.UI.Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF)),
            "SubtleFillColorSecondaryBrush" => new SolidColorBrush(isLight
                ? Windows.UI.Color.FromArgb(0x09, 0x00, 0x00, 0x00)
                : Windows.UI.Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF)),
            _ => Application.Current.Resources.TryGetValue(resourceKey, out var fallback) ? fallback : null
        };
    }

    private static object? FindInThemeDictionaries(ResourceDictionary dict, string themeKey, string resourceKey)
    {
        if (dict.ThemeDictionaries.TryGetValue(themeKey, out var themeObj) &&
            themeObj is ResourceDictionary themeDict &&
            themeDict.TryGetValue(resourceKey, out var value))
        {
            return value;
        }

        foreach (var merged in dict.MergedDictionaries)
        {
            var nested = FindInThemeDictionaries(merged, themeKey, resourceKey);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}

public sealed class BoolToSelectedBackgroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is bool isSelected && isSelected)
        {
            if (ThemeBrushHelper.Resolve("AccentFillColorDefaultBrush") is { } brush)
            {
                return brush;
            }
        }
        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class BoolToSelectedForegroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is bool isSelected && isSelected)
        {
            if (ThemeBrushHelper.Resolve("TextOnAccentFillColorPrimaryBrush") is Brush accentText)
            {
                return accentText;
            }
            return new SolidColorBrush(ThemeBrushHelper.CurrentTheme == ElementTheme.Light
                ? Microsoft.UI.Colors.White
                : Microsoft.UI.Colors.Black);
        }

        if (ThemeBrushHelper.Resolve("TextFillColorPrimaryBrush") is Brush normalText)
        {
            return normalText;
        }
        return new SolidColorBrush(ThemeBrushHelper.CurrentTheme == ElementTheme.Light
            ? Microsoft.UI.Colors.Black
            : Microsoft.UI.Colors.White);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class DiffHighlightBackgroundConverter : IValueConverter
{
    public bool UseSubtleWhenFalse { get; set; }

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is bool isHighlighted && isHighlighted)
        {
            if (ThemeBrushHelper.Resolve("AccentFillColorDefaultBrush") is SolidColorBrush accentBrush)
            {
                var c = accentBrush.Color;
                return new SolidColorBrush(Windows.UI.Color.FromArgb(38, c.R, c.G, c.B)); // ~15% accent tint
            }
            return new SolidColorBrush(Windows.UI.Color.FromArgb(38, 0, 120, 212));
        }

        if (UseSubtleWhenFalse && ThemeBrushHelper.Resolve("SubtleFillColorSecondaryBrush") is { } subtle)
        {
            return subtle;
        }
        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class DiffHighlightBorderBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is bool isHighlighted && isHighlighted)
        {
            if (ThemeBrushHelper.Resolve("AccentFillColorDefaultBrush") is SolidColorBrush accentBrush)
            {
                var c = accentBrush.Color;
                return new SolidColorBrush(Windows.UI.Color.FromArgb(145, c.R, c.G, c.B));
            }
            return new SolidColorBrush(Windows.UI.Color.FromArgb(145, 0, 120, 212));
        }
        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
