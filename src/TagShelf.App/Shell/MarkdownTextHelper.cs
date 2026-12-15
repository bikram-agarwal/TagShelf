using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using TagShelf.App.Converters;
using Windows.UI.Text;

namespace TagShelf.App.Shell;

/// <summary>
/// Shared inline Markdown renderer used by Help, Update, and Changelog screens
/// so formatting (**bold**, *italic*, `code`, and [links](url)) stays consistent everywhere.
/// </summary>
internal static class MarkdownTextHelper
{
    private static readonly FontFamily CodeFontFamily = new("Cascadia Mono, Consolas, Courier New");

    public static void AppendFormattedInlines(
        InlineCollection inlines,
        string text,
        bool isBold = false,
        bool isItalic = false,
        double codeFontSize = 12.5,
        Func<string, string>? resolveLinkUrl = null,
        Action<string>? onOpenLink = null)
    {
        var codeBackgroundBrush = ThemeBrushHelper.ResolveBrush("SubtleFillColorSecondaryBrush");
        var codeBorderBrush = ThemeBrushHelper.ResolveBrush("ControlStrokeColorDefaultBrush");

        AppendFormattedInlinesCore(
            inlines,
            text,
            isBold,
            isItalic,
            codeFontSize,
            codeBackgroundBrush,
            codeBorderBrush,
            resolveLinkUrl,
            onOpenLink);
    }

    private static void AppendFormattedInlinesCore(
        InlineCollection inlines,
        string text,
        bool isBold,
        bool isItalic,
        double codeFontSize,
        Brush codeBackgroundBrush,
        Brush codeBorderBrush,
        Func<string, string>? resolveLinkUrl,
        Action<string>? onOpenLink)
    {
        Run MakeRun(string segment)
        {
            var run = new Run { Text = segment };
            if (isBold) run.FontWeight = FontWeights.SemiBold;
            if (isItalic) run.FontStyle = FontStyle.Italic;
            return run;
        }

        int cursor = 0;
        while (cursor < text.Length)
        {
            int nextBold = text.IndexOf("**", cursor, StringComparison.Ordinal);
            int nextCode = text.IndexOf('`', cursor);
            int nextItalic = text.IndexOf('*', cursor);
            while (nextItalic >= 0 && nextItalic + 1 < text.Length && text[nextItalic + 1] == '*')
            {
                nextItalic = text.IndexOf('*', nextItalic + 2);
            }
            int nextLink = onOpenLink is not null ? text.IndexOf('[', cursor) : -1;

            int earliest = int.MaxValue;
            int tokenKind = 0; // 1=bold, 2=code, 3=italic, 4=link
            if (nextBold >= 0 && nextBold < earliest) { earliest = nextBold; tokenKind = 1; }
            if (nextCode >= 0 && nextCode < earliest) { earliest = nextCode; tokenKind = 2; }
            if (nextItalic >= 0 && nextItalic < earliest) { earliest = nextItalic; tokenKind = 3; }
            if (nextLink >= 0 && nextLink < earliest) { earliest = nextLink; tokenKind = 4; }

            if (tokenKind == 0)
            {
                inlines.Add(MakeRun(text[cursor..]));
                break;
            }

            if (earliest > cursor)
            {
                inlines.Add(MakeRun(text[cursor..earliest]));
            }

            if (tokenKind == 1)
            {
                int close = text.IndexOf("**", earliest + 2, StringComparison.Ordinal);
                if (close > earliest + 2)
                {
                    AppendFormattedInlinesCore(
                        inlines, text[(earliest + 2)..close], isBold: true, isItalic,
                        codeFontSize, codeBackgroundBrush, codeBorderBrush, resolveLinkUrl, onOpenLink);
                    cursor = close + 2;
                    continue;
                }
            }
            else if (tokenKind == 2)
            {
                int close = text.IndexOf('`', earliest + 1);
                if (close > earliest + 1)
                {
                    var codeText = new TextBlock
                    {
                        Text = text[(earliest + 1)..close],
                        FontFamily = CodeFontFamily,
                        FontSize = codeFontSize,
                        LineHeight = 0,
                        TextLineBounds = TextLineBounds.TrimToCapHeight,
                        VerticalAlignment = VerticalAlignment.Center,
                        FontWeight = isBold ? FontWeights.SemiBold : FontWeights.Normal,
                        FontStyle = isItalic ? FontStyle.Italic : FontStyle.Normal
                    };
                    var codeBadge = new Border
                    {
                        Background = codeBackgroundBrush,
                        BorderBrush = codeBorderBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(3, 3, 3, 1),
                        Margin = new Thickness(1, 0, 1, 0),
                        RenderTransform = new TranslateTransform { Y = 4 },
                        Child = codeText
                    };
                    inlines.Add(new InlineUIContainer { Child = codeBadge });
                    cursor = close + 1;
                    continue;
                }
            }
            else if (tokenKind == 3)
            {
                int close = text.IndexOf('*', earliest + 1);
                if (close > earliest + 1)
                {
                    AppendFormattedInlinesCore(
                        inlines, text[(earliest + 1)..close], isBold, isItalic: true,
                        codeFontSize, codeBackgroundBrush, codeBorderBrush, resolveLinkUrl, onOpenLink);
                    cursor = close + 1;
                    continue;
                }
            }
            else if (tokenKind == 4 && onOpenLink is not null)
            {
                int labelEnd = text.IndexOf("](", earliest + 1, StringComparison.Ordinal);
                if (labelEnd > earliest + 1)
                {
                    int urlEnd = text.IndexOf(')', labelEnd + 2);
                    if (urlEnd > labelEnd + 2)
                    {
                        string linkLabel = text[(earliest + 1)..labelEnd];
                        string rawUrl = text[(labelEnd + 2)..urlEnd].Trim();
                        string resolvedUrl = resolveLinkUrl is not null ? resolveLinkUrl(rawUrl) : rawUrl;

                        var hyperlink = new Hyperlink();
                        AppendFormattedInlinesCore(
                            hyperlink.Inlines, linkLabel, isBold, isItalic,
                            codeFontSize, codeBackgroundBrush, codeBorderBrush, resolveLinkUrl, onOpenLink);
                        hyperlink.Click += (_, _) => onOpenLink(resolvedUrl);
                        inlines.Add(hyperlink);
                        cursor = urlEnd + 1;
                        continue;
                    }
                }
            }

            inlines.Add(MakeRun(text[earliest..(earliest + 1)]));
            cursor = earliest + 1;
        }
    }
}
