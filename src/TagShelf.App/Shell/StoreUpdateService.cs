using Microsoft.UI.Xaml;
using Windows.Services.Store;

namespace TagShelf.App.Shell;

internal sealed record StoreUpdateCheckResult(
    bool HasUpdate,
    IReadOnlyList<StorePackageUpdate> Updates,
    string? ErrorMessage = null);

/// <summary>
/// Checks for and installs app updates via the native Microsoft Store API (<see cref="StoreContext"/>)
/// on packaged MSIX builds.
/// </summary>
internal static class StoreUpdateService
{
    public const string StoreProductUrl = "https://apps.microsoft.com/detail/9PK6BRH68XWD";

    private static StoreContext CreateStoreContext(Window? ownerWindow)
    {
        var context = StoreContext.GetDefault();
        if (ownerWindow is not null)
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(ownerWindow);
            if (hwnd != 0)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(context, hwnd);
            }
        }
        return context;
    }

    public static async Task<StoreUpdateCheckResult> CheckForUpdatesAsync(Window? ownerWindow)
    {
        try
        {
            StoreContext context = CreateStoreContext(ownerWindow);
            IReadOnlyList<StorePackageUpdate> updates = await context.GetAppAndOptionalStorePackageUpdatesAsync();
            return new StoreUpdateCheckResult(updates.Count > 0, updates);
        }
        catch (Exception ex)
        {
            return new StoreUpdateCheckResult(false, Array.Empty<StorePackageUpdate>(), ex.Message);
        }
    }

    public static async Task<StorePackageUpdateState> RequestDownloadAndInstallAsync(
        Window? ownerWindow,
        IReadOnlyList<StorePackageUpdate> updates)
    {
        StoreContext context = CreateStoreContext(ownerWindow);
        StorePackageUpdateResult result = await context.RequestDownloadAndInstallStorePackageUpdatesAsync(updates);
        return result.OverallState;
    }
}
