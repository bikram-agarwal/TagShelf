using System.Text.Json;
using System.Text.Json.Serialization;
using TagShelf.Core.Metadata;

namespace TagShelf.Core.Services;

public enum LaunchCommandKind
{
    None = 0,
    JumpAction = 1,
    OpenFolder = 2,
    EditFiles = 3
}

public sealed record LaunchCommand(
    LaunchCommandKind Kind,
    string? JumpAction = null,
    string? FolderPath = null,
    IReadOnlyList<string>? FilePaths = null)
{
    public static readonly LaunchCommand None = new(LaunchCommandKind.None);

    public bool IsEmpty => Kind == LaunchCommandKind.None;
}

/// <summary>
/// Parses command-line arguments from Explorer context menus, Open With, Jump Lists, and direct launches,
/// and serializes commands for single-instance Named Pipe handoff.
/// </summary>
public static class LaunchCommandParser
{
    public const string ArgOpenFolder = "--open-folder";
    public const string ArgEdit = "--edit";
    public const string ArgJumpCompare = "--jump-compare";
    public const string ArgJumpFinder = "--jump-finder";
    public const string ArgJumpSettings = "--jump-settings";
    public const string ArgRestarted = "--restarted";

    public const string ActionCompare = "compare";
    public const string ActionFinder = "finder";
    public const string ActionSettings = "settings";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static LaunchCommand Parse(
        IReadOnlyList<string>? args,
        Func<string, bool>? directoryExists = null,
        Func<string, bool>? fileExists = null)
    {
        if (args is null || args.Count == 0)
        {
            return LaunchCommand.None;
        }

        directoryExists ??= Directory.Exists;
        fileExists ??= File.Exists;

        string? explicitFolder = null;
        var explicitFiles = new List<string>();
        var barePaths = new List<string>();
        bool collectingEditFiles = false;

        for (int index = 0; index < args.Count; index++)
        {
            string raw = args[index];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (string.Equals(raw, ArgJumpCompare, StringComparison.OrdinalIgnoreCase))
            {
                return new LaunchCommand(LaunchCommandKind.JumpAction, JumpAction: ActionCompare);
            }
            if (string.Equals(raw, ArgJumpFinder, StringComparison.OrdinalIgnoreCase))
            {
                return new LaunchCommand(LaunchCommandKind.JumpAction, JumpAction: ActionFinder);
            }
            if (string.Equals(raw, ArgJumpSettings, StringComparison.OrdinalIgnoreCase))
            {
                return new LaunchCommand(LaunchCommandKind.JumpAction, JumpAction: ActionSettings);
            }
            if (string.Equals(raw, ArgRestarted, StringComparison.OrdinalIgnoreCase))
            {
                collectingEditFiles = false;
                continue;
            }

            if (string.Equals(raw, ArgOpenFolder, StringComparison.OrdinalIgnoreCase))
            {
                collectingEditFiles = false;
                if (index + 1 < args.Count)
                {
                    explicitFolder = CleanPathArgument(args[++index]);
                }
                continue;
            }

            if (string.Equals(raw, ArgEdit, StringComparison.OrdinalIgnoreCase))
            {
                collectingEditFiles = true;
                continue;
            }

            if (raw.StartsWith("--", StringComparison.Ordinal))
            {
                collectingEditFiles = false;
                continue;
            }

            string cleaned = CleanPathArgument(raw);
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                continue;
            }

            if (collectingEditFiles)
            {
                explicitFiles.Add(cleaned);
            }
            else
            {
                barePaths.Add(cleaned);
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitFolder))
        {
            return new LaunchCommand(LaunchCommandKind.OpenFolder, FolderPath: explicitFolder);
        }

        if (explicitFiles.Count > 0)
        {
            var deduped = DeduplicatePaths(explicitFiles);
            return new LaunchCommand(LaunchCommandKind.EditFiles, FilePaths: deduped);
        }

        if (barePaths.Count > 0)
        {
            if (barePaths.Count == 1 && directoryExists(barePaths[0]))
            {
                return new LaunchCommand(LaunchCommandKind.OpenFolder, FolderPath: barePaths[0]);
            }

            var matchedFiles = barePaths.Where(path => fileExists(path) || SupportedMediaFormats.IsSupported(Path.GetExtension(path))).ToList();
            if (matchedFiles.Count > 0)
            {
                return new LaunchCommand(LaunchCommandKind.EditFiles, FilePaths: DeduplicatePaths(matchedFiles));
            }

            if (directoryExists(barePaths[0]))
            {
                return new LaunchCommand(LaunchCommandKind.OpenFolder, FolderPath: barePaths[0]);
            }
        }

        return LaunchCommand.None;
    }

    public static string CleanPathArgument(string raw)
    {
        string trimmed = raw.Trim().Trim('"');
        if (trimmed.Length > 3)
        {
            trimmed = trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        return trimmed;
    }

    public static List<string> DeduplicatePaths(IEnumerable<string> paths)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (string raw in paths)
        {
            string cleaned = CleanPathArgument(raw);
            if (string.IsNullOrWhiteSpace(cleaned)) continue;
            if (seen.Add(cleaned))
            {
                result.Add(cleaned);
            }
        }
        return result;
    }

    public static string Serialize(LaunchCommand command)
    {
        return JsonSerializer.Serialize(command, JsonOptions);
    }

    public static LaunchCommand Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return LaunchCommand.None;
        }

        try
        {
            return JsonSerializer.Deserialize<LaunchCommand>(json, JsonOptions) ?? LaunchCommand.None;
        }
        catch
        {
            return LaunchCommand.None;
        }
    }
}
