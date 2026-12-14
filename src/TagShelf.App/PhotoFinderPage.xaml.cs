using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TagShelf.App.Resources;
using TagShelf.App.Shell;
using TagShelf.App.ViewModels;
using TagShelf.Core.Metadata;
using TagShelf.Core.Scanning;
using TagShelf.Core.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace TagShelf.App;

public sealed partial class PhotoFinderPage : Page
{
    private Window? _hostWindow;

    public PhotoFinderViewModel ViewModel { get; }
    public UIElement TitleBarElement => TitleBarRow;

    public PhotoFinderPage(IMetadataService metadataService, LibraryDatabase? database)
    {
        InitializeComponent();
        ViewModel = new PhotoFinderViewModel(metadataService, database, DispatcherQueue);
    }

    public void AttachWindow(Window window)
    {
        _hostWindow = window;
    }

    private void MatchesRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is FrameworkElement { DataContext: PhotoFinderMatchRowViewModel row })
        {
            ViewModel.EnsureThumbnailLoaded(row);
        }
    }

    private async void PickPhoto_Click(object sender, RoutedEventArgs e)
    {
        if (_hostWindow is null) return;

        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary
        };
        foreach (var ext in SupportedMediaFormats.PhotoExtensions)
        {
            picker.FileTypeFilter.Add(ext);
        }

        IntPtr hwnd = WindowNative.GetWindowHandle(_hostWindow);
        InitializeWithWindow.Initialize(picker, hwnd);

        var files = await picker.PickMultipleFilesAsync();
        if (files is { Count: > 0 })
        {
            ViewModel.AddTargetPhotos(files.Select(f => f.Path));
        }
    }

    private void RemoveTargetPhoto_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            ViewModel.RemoveTargetPhoto(path);
        }
    }

    private void ClearPhotos_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearTargetPhotos();
    }

    private async void PickRootFolder_Click(object sender, RoutedEventArgs e)
    {
        var paths = await MultiFolderPickerHelper.PickFoldersAsync(XamlRoot);
        foreach (var path in paths)
        {
            ViewModel.AddSearchFolder(path);
        }
    }

    private void RemoveSearchFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            ViewModel.RemoveSearchFolder(path);
        }
    }

    private void ClearFolders_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearSearchFolders();
    }

    private async void Find_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.FindAsync();
    }

    private void OpenFileDefaultApp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string filePath } || string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = Strings.Format(Strings.StatusOpenFileErrorFormat, Path.GetFileName(filePath), ex.Message);
        }
    }

    private void ShowInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string filePath } || string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
        }
        catch
        {
            // Ignore explorer launch failures.
        }
    }

    private void ShowFileProperties_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string filePath } || string.IsNullOrWhiteSpace(filePath)) return;
        var info = new ShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            lpVerb = "properties",
            lpFile = filePath,
            nShow = 5,
            fMask = 0x0000000C,
            hwnd = _hostWindow is not null ? WindowNative.GetWindowHandle(_hostWindow) : IntPtr.Zero
        };
        ShellExecuteExW(ref info);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIconOrMonitor;
        public IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo lpExecInfo);
}
