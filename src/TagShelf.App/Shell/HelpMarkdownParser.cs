using System.Text;

namespace TagShelf.App.Shell;

public sealed record HelpBodyLine(string Text, bool IsBullet, int IndentLevel = 0);

public sealed record HelpItem(
    string Question,
    IReadOnlyList<HelpBodyLine> Body,
    string SearchHaystack);

public sealed record HelpSection(
    string Title,
    IReadOnlyList<HelpBodyLine> IntroLines,
    IReadOnlyList<HelpItem> Items);

/// <summary>
/// Parses docs/HELP.md (single source of truth bundled as Assets/HELP.md) into structured
/// sections and searchable FAQ items for the in-app Help reader.
/// </summary>
public static class HelpMarkdownParser
{
    public static List<HelpSection> LoadFromBundledFile()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "HELP.md");
        if (!File.Exists(path)) return [];
        return Parse(File.ReadAllText(path, Encoding.UTF8));
    }

    public static List<HelpSection> Parse(string markdown)
    {
        var sections = new List<HelpSection>();
        string? currentSectionTitle = null;
        var currentIntro = new List<HelpBodyLine>();
        var currentItems = new List<HelpItem>();
        string? currentQuestion = null;
        var currentItemBody = new List<HelpBodyLine>();

        void FlushItem()
        {
            if (currentQuestion is null) return;
            var haystackBuilder = new StringBuilder();
            if (!string.IsNullOrEmpty(currentSectionTitle)) haystackBuilder.Append(currentSectionTitle).Append(' ');
            haystackBuilder.Append(currentQuestion).Append(' ');
            foreach (var line in currentItemBody)
            {
                haystackBuilder.Append(StripMarkdownSyntax(line.Text)).Append(' ');
            }

            currentItems.Add(new HelpItem(
                currentQuestion,
                currentItemBody.ToList(),
                haystackBuilder.ToString().ToLowerInvariant()));

            currentQuestion = null;
            currentItemBody.Clear();
        }

        void FlushSection()
        {
            FlushItem();
            if (currentSectionTitle is not null && (currentItems.Count > 0 || currentIntro.Count > 0))
            {
                sections.Add(new HelpSection(
                    currentSectionTitle,
                    currentIntro.ToList(),
                    currentItems.ToList()));
            }
            currentSectionTitle = null;
            currentIntro.Clear();
            currentItems.Clear();
        }

        using var reader = new StringReader(markdown);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed == "---" || trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                continue;
            }

            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                FlushSection();
                currentSectionTitle = trimmed[3..].Trim();
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                FlushItem();
                currentQuestion = trimmed[4..].Trim();
                continue;
            }

            if (currentSectionTitle is null) continue;

            int leadingSpaces = rawLine.Length - rawLine.TrimStart(' ').Length;
            bool isBullet = trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal);
            string text = isBullet ? trimmed[2..].Trim() : trimmed;
            int indentLevel = isBullet ? (leadingSpaces >= 2 ? 1 : 0) : 0;

            var bodyLine = new HelpBodyLine(text, isBullet, indentLevel);
            if (currentQuestion is not null)
            {
                currentItemBody.Add(bodyLine);
            }
            else
            {
                currentIntro.Add(bodyLine);
            }
        }

        FlushSection();
        return sections;
    }

    private static string StripMarkdownSyntax(string text) =>
        text.Replace("**", string.Empty).Replace("`", string.Empty).Replace("*", string.Empty);
}
