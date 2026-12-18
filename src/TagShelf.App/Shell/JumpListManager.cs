using TagShelf.App.Resources;
using TagShelf.Core.Diagnostics;
using Windows.UI.StartScreen;

namespace TagShelf.App.Shell;

/// <summary>
/// Registers Windows Jump List tasks (Start Menu Search right-hand panel and taskbar right-click menu)
/// for packaged MSIX builds and parses Jump List launch arguments.
/// </summary>
internal static class JumpListManager
{
    public const string ArgCompare = "--jump-compare";
    public const string ArgFinder = "--jump-finder";
    public const string ArgSettings = "--jump-settings";

    public const string ActionCompare = "compare";
    public const string ActionFinder = "finder";
    public const string ActionSettings = "settings";

    public static string? ParseAction(string[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return null;
        }

        foreach (string raw in args)
        {
            if (string.Equals(raw, ArgCompare, StringComparison.OrdinalIgnoreCase)) return ActionCompare;
            if (string.Equals(raw, ArgFinder, StringComparison.OrdinalIgnoreCase)) return ActionFinder;
            if (string.Equals(raw, ArgSettings, StringComparison.OrdinalIgnoreCase)) return ActionSettings;
        }

        return null;
    }

    public static async Task RegisterAsync()
    {
        if (!AppVariantDetector.IsStoreBuild)
        {
            return;
        }

        try
        {
            if (!JumpList.IsSupported())
            {
                return;
            }

            JumpList jumpList = await JumpList.LoadCurrentAsync();
            jumpList.Items.Clear();

            JumpListItem compareItem = JumpListItem.CreateWithArguments(ArgCompare, Strings.SidebarCompareFolders);
            compareItem.Logo = new Uri("ms-appx:///Assets/JumpList/JumpCompare.png");
            jumpList.Items.Add(compareItem);

            JumpListItem finderItem = JumpListItem.CreateWithArguments(ArgFinder, Strings.PhotoFinderSidebarButton);
            finderItem.Logo = new Uri("ms-appx:///Assets/JumpList/JumpFinder.png");
            jumpList.Items.Add(finderItem);

            JumpListItem settingsItem = JumpListItem.CreateWithArguments(ArgSettings, Strings.TabSettings);
            settingsItem.Logo = new Uri("ms-appx:///Assets/JumpList/JumpSettings.png");
            jumpList.Items.Add(settingsItem);

            await jumpList.SaveAsync();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("JumpList", "Failed to register Windows Jump List tasks.", ex);
        }
    }
}
