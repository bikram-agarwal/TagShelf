using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace TagShelf.App.Shell;

/// <summary>
/// Removes the stray hairline along the very top edge of the window.
///
/// With an extended title bar, Windows App SDK parks its XAML host (the "DesktopChildSiteBridge"
/// child window) one physical pixel below the top of the window and leaves that top row to the OS,
/// which uses it as the resize edge. XAML never paints that row, so it shows whatever the bare frame
/// holds at the moment (black, or light gray) and - unlike the rest of the window - it is not dimmed
/// by dialog scrims, so it stands out most when Settings (or any dialog) is open. No XAML brush or
/// theme resource can reach it.
///
/// This stretches the XAML host up over that row, so the row is composed exactly like the rest of the
/// window (backdrop, theme, scrim). Hit-testing is untouched: HTTOP/HTCAPTION are decided by the
/// top-level window's WM_NCHITTEST, which this class does not intercept.
///
/// WinAppSDK re-lays the host out on resize, DPI change and maximize/restore, so the host window is
/// subclassed and re-covered after each reposition. Only the known layout (host sits 1-3 px below the
/// client top and otherwise fills the client area) is touched; anything else - e.g. a maximized
/// window, where no gap exists - is left alone.
/// </summary>
internal sealed class TopFrameRowCover : IDisposable
{
    private const string HostClassName = "Microsoft.UI.Content.DesktopChildSiteBridge";
    private const int MaxGapPx = 3;
    private const uint WM_WINDOWPOSCHANGED = 0x0047;
    private const uint WM_NCDESTROY = 0x0082;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly UIntPtr SubclassId = (UIntPtr)0x7A5F;

    private readonly Window _window;
    private readonly IntPtr _topLevel;
    private readonly SubclassProc _subclassProc; // kept in a field so the native callback is never collected
    private IntPtr _host;
    private bool _covering;
    private bool _disposed;

    public TopFrameRowCover(Window window)
    {
        _window = window;
        _topLevel = WindowNative.GetWindowHandle(window);
        _subclassProc = OnHostMessage;

        _window.Activated += OnWindowEvent;
        _window.SizeChanged += OnWindowEvent;
        EnsureAttached();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window.Activated -= OnWindowEvent;
        _window.SizeChanged -= OnWindowEvent;
        Detach();
    }

    private void OnWindowEvent(object sender, object args) => EnsureAttached();

    /// <summary>(Re)finds the XAML host - it can be recreated - hooks it, and covers the top row.</summary>
    private void EnsureAttached()
    {
        if (_disposed || _topLevel == IntPtr.Zero) return;

        IntPtr host = FindHost();
        if (host != _host)
        {
            Detach();
            if (host != IntPtr.Zero && SetWindowSubclass(host, _subclassProc, SubclassId, UIntPtr.Zero))
            {
                _host = host;
            }
        }

        Cover();
    }

    private void Detach()
    {
        if (_host != IntPtr.Zero && IsWindow(_host))
        {
            RemoveWindowSubclass(_host, _subclassProc, SubclassId);
        }
        _host = IntPtr.Zero;
    }

    private IntPtr FindHost()
    {
        IntPtr found = IntPtr.Zero;
        var name = new StringBuilder(128);
        EnumChildWindows(_topLevel, (child, _) =>
        {
            name.Clear();
            if (GetClassName(child, name, name.Capacity) > 0
                && name.ToString() == HostClassName
                && GetParent(child) == _topLevel)
            {
                found = child;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Grows the host to the full client rectangle if (and only if) a 1-3 px gap sits above it.</summary>
    private void Cover()
    {
        if (_covering || _host == IntPtr.Zero) return;

        if (!GetClientRect(_topLevel, out RECT client) || !GetWindowRect(_host, out RECT host)) return;
        var topLeft = new POINT { X = host.Left, Y = host.Top };
        if (!ScreenToClient(_topLevel, ref topLeft)) return;

        int width = host.Right - host.Left;
        int height = host.Bottom - host.Top;
        int gap = topLeft.Y;

        bool isKnownLayout =
            gap >= 1 && gap <= MaxGapPx &&
            topLeft.X >= 0 && topLeft.X <= 1 &&
            Math.Abs(width - client.Right) <= 1 &&
            Math.Abs(topLeft.Y + height - client.Bottom) <= 1;
        if (!isKnownLayout) return;

        _covering = true; // SetWindowPos re-enters OnHostMessage with WM_WINDOWPOSCHANGED
        try
        {
            SetWindowPos(_host, IntPtr.Zero, 0, 0, client.Right, client.Bottom, SWP_NOZORDER | SWP_NOACTIVATE);
        }
        finally
        {
            _covering = false;
        }
    }

    private IntPtr OnHostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr refData)
    {
        if (msg == WM_NCDESTROY)
        {
            RemoveWindowSubclass(hWnd, _subclassProc, id);
            if (hWnd == _host) _host = IntPtr.Zero;
            return DefSubclassProc(hWnd, msg, wParam, lParam);
        }

        IntPtr result = DefSubclassProc(hWnd, msg, wParam, lParam);
        if (msg == WM_WINDOWPOSCHANGED)
        {
            try
            {
                // Runs after WinAppSDK has applied its own layout, so a resize never leaves the row bare.
                Cover();
            }
            catch
            {
                // Never let an exception escape into the native window procedure.
            }
        }
        return result;
    }

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr refData);
    private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc proc, UIntPtr id, UIntPtr refData);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc proc, UIntPtr id);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc proc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}
