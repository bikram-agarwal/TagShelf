using Microsoft.Win32;
using TagShelf.Core.Diagnostics;
using TagShelf.Core.Metadata;

namespace TagShelf.App.Shell;

/// <summary>
/// Registers and unregisters classic File Explorer context menu verbs under HKCU\Software\Classes
/// for unpackaged GitHub builds (Setup, Portable, Lite). Requires no administrator privileges.
/// On Windows 11 these appear under "Show more options"; MSIX Store builds use the top-level
/// IExplorerCommand COM extension declared in AppxManifest.xml instead.
/// </summary>
internal static class ExplorerContextMenuRegistrar
{
    private const string FolderVerbSubKey = @"Software\Classes\Directory\shell\TagShelf.Open";
    private const string BackgroundVerbSubKey = @"Software\Classes\Directory\Background\shell\TagShelf.Open";
    private const string ApplicationsSubKey = @"Software\Classes\Applications\TagShelf.exe";
    private const string FileVerbKeyName = "TagShelf.Edit";

    private const string OpenInTagShelfLabel = "Open in TagShelf";
    private const string EditWithTagShelfLabel = "Edit with TagShelf";

    public static bool IsSupportedOnCurrentBuild => !AppVariantDetector.IsStoreBuild;

    public static bool IsRegistered()
    {
        if (!IsSupportedOnCurrentBuild) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(FolderVerbSubKey);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    public static void Register()
    {
        if (!IsSupportedOnCurrentBuild) return;

        string exePath = ResolveExecutablePath();
        string iconValue = $"\"{exePath}\",0";

        // 1. Folder icon right-click -> "Open in TagShelf"
        WriteVerb(FolderVerbSubKey, OpenInTagShelfLabel, iconValue, $"\"{exePath}\" --open-folder \"%1\"");

        // 2. Folder background right-click -> "Open in TagShelf"
        WriteVerb(BackgroundVerbSubKey, OpenInTagShelfLabel, iconValue, $"\"{exePath}\" --open-folder \"%V\"");

        // 3. Supported photo & video extensions -> "Edit with TagShelf"
        string editCommand = $"\"{exePath}\" --edit \"%1\"";
        foreach (string extension in EnumerateAllSupportedExtensions())
        {
            string subKey = $@"Software\Classes\SystemFileAssociations\{extension}\shell\{FileVerbKeyName}";
            WriteVerb(subKey, EditWithTagShelfLabel, iconValue, editCommand);
        }

        // 4. "Open with" application registration
        using (var appKey = Registry.CurrentUser.CreateSubKey(ApplicationsSubKey))
        {
            appKey.SetValue("FriendlyAppName", "TagShelf");
            using var openCmd = appKey.CreateSubKey(@"shell\open\command");
            openCmd.SetValue(null, editCommand);
        }

        DiagnosticLog.Info("Shell", $"Registered classic Explorer context menu verbs for '{exePath}'.");
    }

    public static void Unregister()
    {
        if (!IsSupportedOnCurrentBuild) return;

        DeleteSubKeyTreeSafe(FolderVerbSubKey);
        DeleteSubKeyTreeSafe(BackgroundVerbSubKey);
        DeleteSubKeyTreeSafe(ApplicationsSubKey);

        foreach (string extension in EnumerateAllSupportedExtensions())
        {
            DeleteSubKeyTreeSafe($@"Software\Classes\SystemFileAssociations\{extension}\shell\{FileVerbKeyName}");
        }

        DiagnosticLog.Info("Shell", "Unregistered classic Explorer context menu verbs.");
    }

    private static IEnumerable<string> EnumerateAllSupportedExtensions()
    {
        foreach (string ext in SupportedMediaFormats.PhotoExtensions) yield return ext;
        foreach (string ext in SupportedMediaFormats.VideoExtensions) yield return ext;
    }

    private static string ResolveExecutablePath()
    {
        string installRoot = AppVariantDetector.GetInstallRootDirectory();
        string rootLauncher = Path.Combine(installRoot, "TagShelf.exe");
        if (File.Exists(rootLauncher))
        {
            return rootLauncher;
        }

        return Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "TagShelf.exe");
    }

    private static void WriteVerb(string subKeyPath, string label, string iconValue, string commandValue)
    {
        using var verbKey = Registry.CurrentUser.CreateSubKey(subKeyPath);
        verbKey.SetValue(null, label);
        verbKey.SetValue("Icon", iconValue);
        using var commandKey = verbKey.CreateSubKey("command");
        commandKey.SetValue(null, commandValue);
    }

    private static void DeleteSubKeyTreeSafe(string subKeyPath)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(subKeyPath, throwOnMissingSubKey: false);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
