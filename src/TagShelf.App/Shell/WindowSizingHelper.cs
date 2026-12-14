using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using WinRT.Interop;

namespace TagShelf.App.Shell;

public static class WindowSizingHelper
{
    public static void SizeAndCenter(Window window, int widthDip, int heightDip, int minWidthDip, int minHeightDip)
    {
        nint hwnd = WindowNative.GetWindowHandle(window);
        double scale = 1.0;
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            if (dpi > 0) scale = dpi / 96.0;
        }
        catch
        {
            scale = 1.0;
        }

        var appWindow = window.AppWindow;
        var displayArea = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
        var workArea = displayArea.WorkArea;

        int targetWidth = Math.Min((int)Math.Round(widthDip * scale), Math.Max(400, workArea.Width - 40));
        int targetHeight = Math.Min((int)Math.Round(heightDip * scale), Math.Max(300, workArea.Height - 40));

        if (appWindow.Presenter is OverlappedPresenter overlapped)
        {
            overlapped.PreferredMinimumWidth = Math.Min((int)Math.Round(minWidthDip * scale), targetWidth);
            overlapped.PreferredMinimumHeight = Math.Min((int)Math.Round(minHeightDip * scale), targetHeight);
        }

        int x = workArea.X + (workArea.Width - targetWidth) / 2;
        int y = workArea.Y + (workArea.Height - targetHeight) / 2;
        appWindow.MoveAndResize(new RectInt32(x, y, targetWidth, targetHeight));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
