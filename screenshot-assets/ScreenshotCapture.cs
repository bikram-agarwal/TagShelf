using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using TagShelf.App.Shell;
using TagShelf.App.ViewModels;
using TagShelf.Core.Metadata;
using TagShelf.Core.Models;
using TagShelf.Core.Storage;
using TagShelf.Core.Services;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;
using WinRT.Interop;

namespace TagShelf.App;

internal static class ScreenshotCapture
{
    private const string StorePhotoTitle = "Still Water at Alpine Lake";
    private const string StorePhotoComment = "Calm water mirrored the peak and treeline. Keep this frame for the trip portfolio.";

    private const string ViewerPhotoName = "Wildflower Bluffs.jpg";

    internal static async Task RunAsync()
    {
        string output = Environment.GetEnvironmentVariable("TAGSHELF_SCREENSHOT_OUTPUT")!;
        string demo = Environment.GetEnvironmentVariable("TAGSHELF_SCREENSHOT_DEMO")!;
        string fileName = Environment.GetEnvironmentVariable("TAGSHELF_SCREENSHOT_NAME")!;
        string status = Path.Combine(output, $"{fileName}-capture.txt");
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
            if (!AppPaths.IsPortableMode() || !File.Exists(Path.Combine(demo, "demo-index.json")))
                throw new InvalidOperationException("Portable mode and the generated demo index are required.");
            var metadata = new CompositeMetadataService(new WindowsPropertyMetadataService(), new ExifToolMetadataService(() => null));
            string library = Path.Combine(AppPaths.GetDataDirectory(), "library.db");
            var manifest = JsonSerializer.Deserialize<DemoFile[]>(File.ReadAllText(Path.Combine(demo, "demo-index.json")))!;
            if (fileName == "4-Filtering-and-Tagging")
            {
                string scopedFolder = Path.Combine(demo, "Weekend Photos");
                int libraryCount = manifest.Count(photo => photo.Path.StartsWith("Weekend Photos/", StringComparison.Ordinal)
                    || photo.Path.StartsWith("Photo Archive/", StringComparison.Ordinal));
                using (var seed = new LibraryDatabase(library))
                {
                    seed.AddRootFolder(scopedFolder);
                    seed.AddRootFolder(Path.Combine(demo, "Photo Archive"));
                    seed.SaveSettings(new AppSettings
                    {
                        AppTheme = 1,
                        LayoutStyle = 0,
                        ThumbnailSize = 296,
                        CardPrimaryLabel = 1,
                        CardSecondaryLabel = 2,
                        HoverLabel = 1,
                        RightInspectorWidth = 525,
                        LastCollapsedRootFolders = Path.Combine(demo, "Photo Archive"),
                        LeftSidebarWidth = 244,
                        FoldersPanelHeight = 224,
                        FoldersPanelAutoFit = true,
                        TagsPanelHeight = 235,
                        TagsPanelAutoFit = true,
                        RatingsSectionExpanded = true,
                        IncludeSubfoldersInFolderView = true,
                        WatchFoldersForChanges = false
                    });
                }
                var window = new MainWindow();
                Arrange(window);
                var page = (MainPage)window.Content;
                await UntilAsync(() => !page.ViewModel.IsScanning && page.ViewModel.MediaItems.Count == libraryCount
                    && page.ViewModel.AllTagNames.Contains("Reflection"), "the tagged demo library");
                await Task.Delay(3550);
                var sunday = page.ViewModel.FolderTreeRoots
                    .Single(node => string.Equals(node.FullPath, scopedFolder, StringComparison.OrdinalIgnoreCase))
                    .Children.Single(node => node.Name == "Sunday");
                var folders = (TreeView)page.FindName("FolderTreeView");
                var tags = (ListView)page.FindName("TagsListView");

                int fullTagCount = 0;
                ContentDialog? editDialog = null;
                await SaveNativeChromeAsync(window, output, fileName, async () =>
                {
                    GetCursorPos(out Point originalCursor);
                    try
                    {
                        await UntilAsync(() => folders.ContainerFromItem(sunday) is FrameworkElement folder && folder.ActualHeight > 0,
                            "the visible Sunday folder");
                        await ClickControlAsync(window, (FrameworkElement)folders.ContainerFromItem(sunday), modifier: 0);
                        await UntilAsync(() => string.Equals(page.ViewModel.ActiveFolderPath, sunday.FullPath, StringComparison.OrdinalIgnoreCase)
                            && page.ViewModel.MediaItems.Count == 8, "the Sunday folder selected through its tree item");

                        var seascape = page.ViewModel.FilteredTags.Single(tag => tag.Name == "Seascape");
                        await UntilAsync(() => tags.ContainerFromItem(seascape) is FrameworkElement row && row.ActualHeight > 0,
                            "the visible Seascape tag");
                        await ClickControlAsync(window, (FrameworkElement)tags.ContainerFromItem(seascape), modifier: 0x11);
                        await UntilAsync(() => page.ViewModel.ActiveTags.Contains("Seascape") && page.ViewModel.MediaItems.Count == 5,
                            "the included Seascape tag after Ctrl+click");

                        var reflection = page.ViewModel.FilteredTags.Single(tag => tag.Name == "Reflection");
                        await UntilAsync(() => tags.ContainerFromItem(reflection) is FrameworkElement row && row.ActualHeight > 0,
                            "the visible Reflection tag");
                        await ClickControlAsync(window, (FrameworkElement)tags.ContainerFromItem(reflection), modifier: 0x12);
                        await UntilAsync(() => page.ViewModel.ExcludedTags.Contains("Reflection") && page.ViewModel.ActiveFilterChips.Count == 3
                            && page.ViewModel.MediaItems.Count == 4 && page.ViewModel.MediaItems.All(item => item.Thumbnail is not null),
                            "four loaded Sunday results after Alt+click excludes Reflection");

                        if (page.ViewModel.MediaItems.Any(item =>
                            !Path.GetFileName(item.FolderPath).Equals("Sunday", StringComparison.OrdinalIgnoreCase)
                            || !item.Model.Tags.Contains("Seascape") || item.Model.Tags.Contains("Reflection")))
                            throw new InvalidOperationException("At least one displayed item does not satisfy all three filters.");
                        var results = page.ViewModel.MediaItems.ToArray();
                        var gallery = (GridView)page.FindName("MediaGridView");
                        if (!gallery.Focus(FocusState.Programmatic) ||
                            GetForegroundWindow() != WindowNative.GetWindowHandle(window) ||
                            (GetAsyncKeyState(0x11) & 0x8000) != 0 || (GetAsyncKeyState(0x12) & 0x8000) != 0)
                            throw new InvalidOperationException("The filtered gallery is not ready for Ctrl+A.");

                        keybd_event(0x11, 0, 0, 0);
                        try
                        {
                            await Task.Delay(55);
                            keybd_event(0x41, 0, 0, 0);
                            keybd_event(0x41, 0, 0x0002, 0);
                            await Task.Delay(100);
                        }
                        finally
                        {
                            keybd_event(0x11, 0, 0x0002, 0);
                        }
                        var panel = (FrameworkElement)page.FindName("RightInspectorBorder");
                        await UntilAsync(() => page.ViewModel.SelectedMediaItems.Count == 4 &&
                            page.ViewModel.SelectedMediaItems.ToHashSet().SetEquals(results) && results.All(item => item.IsSelected)
                            && panel.Visibility == Visibility.Visible && panel.ActualWidth >= 500,
                            "all four filtered cards selected with Ctrl+A and shown in Details");
                        VerifyExpandedRatings(page);

                        keybd_event(0x54, 0, 0, 0);
                        await Task.Delay(60);
                        keybd_event(0x54, 0, 0x0002, 0);
                        await UntilAsync(() =>
                        {
                            editDialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot)
                                .Where(popup => popup.IsOpen && popup.Child is not null)
                                .SelectMany(popup => new[] { (DependencyObject)popup.Child }.Concat(Descendants(popup.Child)))
                                .OfType<ContentDialog>()
                                .FirstOrDefault(candidate => candidate.Title is string title && title.EndsWith("4 files", StringComparison.Ordinal));
                            return editDialog is { ActualWidth: > 280, ActualHeight: > 250 };
                        }, "the actual tag picker for four filtered files");

                        var list = Descendants(editDialog!).OfType<ScrollViewer>()
                            .Single(viewer => viewer.Content is StackPanel rows && rows.Children.OfType<CheckBox>().Any());
                        var boxes = Descendants(list).OfType<CheckBox>().ToDictionary(box => (string)box.Content);
                        fullTagCount = boxes.Count;
                        if (!boxes.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(page.ViewModel.AllTagNames))
                            throw new InvalidOperationException("The native tag picker does not list the entire library.");
                        await UntilAsync(() => list.ActualHeight >= ((StackPanel)list.Content).ActualHeight - 1.0,
                            "every native tag checkbox visible without scrolling");
                        foreach (var tag in boxes.Keys)
                        {
                            int count = results.Count(item => item.Model.Tags.Contains(tag));
                            bool? expected = count == 0 ? false : count == 4 ? true : null;
                            if (boxes[tag].IsChecked != expected || boxes[tag].IsThreeState != (expected is null))
                                throw new InvalidOperationException($"Tag {tag} has the wrong state for {count} selected photos.");
                        }
                        if (boxes["Seascape"].IsChecked != true || boxes["Golden Hour"].IsChecked is not null ||
                            results.Count(item => item.Model.Tags.Contains("Golden Hour")) != 2 || boxes["Reflection"].IsChecked != false)
                            throw new InvalidOperationException("Expected shared Seascape, partial Golden Hour, and no Reflection.");
                    }
                    finally
                    {
                        SetCursorPos(originalCursor.X, originalCursor.Y);
                    }
                    await Task.Delay(410);
                });
                editDialog?.Hide();
                File.WriteAllText(status, "Actual desktop input: clicked Sunday (8), Ctrl+clicked Seascape (5), Alt+clicked Reflection (4), Ctrl+A (4 selected). " +
                    $"Native picker opened with T. All {fullTagCount} library tags visible. Seascape checked (4/4), Golden Hour indeterminate (2/4), Reflection unchecked. Ratings expanded. No edits saved.");
            }
            else if (fileName == "3-Photo-Viewer")
            {
                using (var seed = new LibraryDatabase(library))
                {
                    seed.AddRootFolder(Path.Combine(demo, "Weekend Photos"));
                    seed.SaveSettings(new AppSettings
                    {
                        AppTheme = 2,
                        LayoutStyle = 0,
                        HoverLabel = 1,
                        WatchFoldersForChanges = false,
                        RatingsSectionExpanded = true,
                        TagsPanelHeight = 235,
                        TagsPanelAutoFit = true,
                        FoldersPanelHeight = 224,
                        FoldersPanelAutoFit = true,
                        LightboxViewerLayout = 1,
                        LightboxControlsPosition = 4,
                        LightboxFitToWindow = true,
                        LightboxFitSmallImages = false
                    });
                }
                var window = new MainWindow();
                Arrange(window);
                var page = (MainPage)window.Content;
                await UntilAsync(() => !page.ViewModel.IsScanning && page.ViewModel.MediaItems.Count == 24, "the synthetic gallery");
                await Task.Delay(3550);
                VerifyExpandedRatings(page);
                var photo = page.ViewModel.MediaItems.Single(item => item.FileName == ViewerPhotoName);
                if (photo.Model.Width < 1500 || photo.Model.Height < 1000 || photo.Model.Width <= photo.Model.Height)
                    throw new InvalidOperationException($"Viewer source is only {photo.Model.Width} × {photo.Model.Height}.");
                page.OpenPhotoForScreenshot(photo);
                var image = (Image)page.FindName("LightboxImage");
                var stars = (RatingControl)page.FindName("LightboxExpandedRatingControl");
                await UntilAsync(() => page.ViewModel.IsLightboxOpen && image.Source is BitmapImage { PixelWidth: >= 1500, PixelHeight: >= 1000 }
                    && image.Opacity > 0.99 && stars.Value == 5 && stars.ActualWidth > 100
                    && page.ViewModel.LightboxAssignedTags.Count == 3, "the loaded viewer with its rating and tag controls");

                var viewport = (ScrollViewer)page.FindName("LightboxZoomViewer");
                await SaveNativeChromeAsync(window, output, fileName, async () =>
                {
                    var hud = (Border)page.FindName("LightboxTopLeftHud");
                    var zoomIn = Descendants(hud).OfType<Button>()
                        .Single(button => Equals(ToolTipService.GetToolTip(button), TagShelf.App.Resources.Strings.TooltipLightboxZoomIn));
                    GetCursorPos(out var originalCursor);
                    try
                    {
                        await ClickControlAsync(window, zoomIn, modifier: 0);
                        await UntilAsync(() => Math.Abs(viewport.ZoomFactor - 1.25f) < 0.01f, "the first zoom step");
                        await Task.Delay(300);
                        await ClickControlAsync(window, zoomIn, modifier: 0);
                        await UntilAsync(() => Math.Abs(viewport.ZoomFactor - 1.5625f) < 0.01f, "the second zoom step");
                        await Task.Delay(340);
                    }
                    finally
                    {
                        SetCursorPos(originalCursor.X, originalCursor.Y);
                    }
                    double enlargedWidth = image.ActualWidth * viewport.ZoomFactor;
                    double enlargedHeight = image.ActualHeight * viewport.ZoomFactor;
                    if (enlargedWidth < viewport.ViewportWidth * 0.60 || enlargedWidth > viewport.ViewportWidth ||
                        enlargedHeight < viewport.ViewportHeight * 0.70 || enlargedHeight > viewport.ViewportHeight)
                        throw new InvalidOperationException($"Unexpected viewer fit: photo {enlargedWidth} × {enlargedHeight}, viewport {viewport.ViewportWidth} × {viewport.ViewportHeight}.");
                    await ClickControlAsync(window, (Button)page.FindName("LightboxAddTagButton"), modifier: 0);
                    var tagFilter = (TextBox)page.FindName("LightboxAddTagFilterBox");
                    await UntilAsync(() => tagFilter.ActualWidth > 80
                        && Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot)
                            .Any(popup => popup.IsOpen && popup.IsLightDismissEnabled), "the open tags panel");
                    await Task.Delay(350);
                });
                var decoded = (BitmapImage)image.Source;
                File.WriteAllText(status, $"Landscape {ViewerPhotoName} source {photo.Model.Width} × {photo.Model.Height}. " +
                    $"Viewer decoded {decoded.PixelWidth} × {decoded.PixelHeight}. Zoom {viewport.ZoomFactor:0.0000}. Five stars, three tags, tags panel open.");
            }
            else if (fileName == "5-Folder-Compare")
            {
                string master = Path.Combine(demo, "Master Library");
                string shared = Path.Combine(demo, "Shared Export");
                using var database = new LibraryDatabase(library);
                Converters.ThemeBrushHelper.CurrentTheme = ElementTheme.Light;
                var window = new CompareWindow(metadata, database, _ => { }, () => Array.Empty<CompareFolderPair>(),
                    (_, _) => { }, _ => { }, () => { }, appTheme: 1, backdropMode: 0);
                Arrange(window, restoredWidth: 2160);
                var page = (ComparePage)window.Content;
                page.ViewModel.AddSourceFolder(master);
                page.ViewModel.AddDestinationFolder(shared);
                await page.ViewModel.RunCompareAsync();
                if (page.ViewModel.ErrorMessage is string error)
                    throw new InvalidOperationException(error);
                var rows = page.ViewModel.Differences;
                if (rows.Count != 4 || page.ViewModel.SameFiles.Count != 2)
                    throw new InvalidOperationException($"The demo expected four changed pairs and two identical pairs, found {rows.Count} and {page.ViewModel.SameFiles.Count}.");
                var featured = rows.First(row => row.FileName == "Alpine Lake Reflection.jpg");
                if (featured.Model.Source.Rating != 5 || featured.Model.Destination.Rating != 3 ||
                    !featured.Model.OnlyInSourceTags.Contains("Portfolio") ||
                    !featured.Model.OnlyInDestinationTags.Contains("Needs Review"))
                    throw new InvalidOperationException("The featured pair did not show the staged tag and rating differences.");
                await UntilAsync(() => page.ViewModel.IsDifferencesTab && rows.Take(3).All(row =>
                    row.SourceThumbnail is not null && row.DestinationThumbnail is not null), "side-by-side thumbnail pairs");
                await Task.Delay(550);
                await SaveNativeChromeAsync(window, output, fileName, requireMaximized: false);
                File.WriteAllText(status, $"Folder Compare shows {rows.Count} differences and {page.ViewModel.SameFiles.Count} identical files. " +
                    "Alpine Lake Reflection: 5 stars with Portfolio in Master Library, 3 stars with Needs Review in Shared Export.");
            }
            else if (fileName == "2-Gallery-Dark-Details")
            {
                using (var seed = new LibraryDatabase(library))
                {
                    seed.AddRootFolder(Path.Combine(demo, "Weekend Photos"));
                    seed.SaveSettings(new AppSettings
                    {
                        AppTheme = 2,
                        LayoutStyle = 2,
                        GroupByMode = 3,
                        ThumbnailSize = 240,
                        CardPrimaryLabel = 1,
                        CardSecondaryLabel = 2,
                        HoverLabel = 1,
                        LeftSidebarWidth = 270,
                        RightInspectorWidth = 525,
                        TagsPanelAutoFit = true,
                        TagsPanelHeight = 235,
                        WatchFoldersForChanges = false,
                        RatingsSectionExpanded = true,
                        FoldersPanelHeight = 218,
                        FoldersPanelAutoFit = true
                    });
                }

                var window = new MainWindow();
                Arrange(window);
                var page = (MainPage)window.Content;
                await UntilAsync(() => !page.ViewModel.IsScanning && page.ViewModel.MediaItems.Count == 24
                    && page.ViewModel.MediaItems.Count(item => item.Thumbnail is not null) >= 8, "populated Justified view");
                var orientationGroups = page.ViewModel.GroupedMediaItems;
                if (page.ViewModel.LayoutStyle != 2 || page.ViewModel.GroupByMode != 3 || orientationGroups.Count != 2
                    || orientationGroups.Any(group => group.Items.Count != 12))
                    throw new InvalidOperationException("Expected a Justified gallery with 12 landscape and 12 portrait photos.");
                var panel = (FrameworkElement)page.FindName("RightInspectorBorder");
                var preview = (Image)page.FindName("InspectorPreviewImage");
                var selected = page.ViewModel.MediaItems.First(item => item.FileName == "Alpine Lake Reflection.jpg");
                if (selected.Model.CreationTimeUtc >= selected.Model.LastWriteTimeUtc)
                    throw new InvalidOperationException("The selected demo file must show an earlier creation date.");
                page.SelectPhotoForScreenshot(selected);
                await UntilAsync(() => page.ViewModel.PrimarySelectedItem == selected
                    && panel.Visibility == Visibility.Visible
                    && panel.ActualWidth >= 200
                    && preview.Source is not null
                    && preview.ActualWidth > 100
                    && page.ViewModel.InspectorTags.Count >= 2
                    && page.ViewModel.MiscTitle == StorePhotoTitle && page.ViewModel.MiscComments == StorePhotoComment,
                    "open Details pane with photo, tags, title and comment");
                await Task.Delay(3650);
                VerifyExpandedRatings(page);
                var expectedActions = new[]
                {
                    Resources.Strings.ContextView, Resources.Strings.InspectorDefaultApp,
                    Resources.Strings.InspectorShowInExplorer, Resources.Strings.ContextProperties
                };
                var actionRow = Descendants(panel).OfType<Panel>().Single(candidate =>
                    candidate.Children.OfType<Button>().Select(button => button.Content as string).SequenceEqual(expectedActions));
                var actions = actionRow;
                if (actions.Children.Count != 4 || actions.Children.OfType<FrameworkElement>()
                    .Select(child => child.TransformToVisual(actionRow).TransformPoint(new Windows.Foundation.Point(0, 0)).Y)
                    .Distinct().Count() != 1)
                    throw new InvalidOperationException("The four Details actions wrapped to multiple rows.");
                await SaveNativeChromeAsync(window, output, fileName,
                    () => HoverStorePhotoAsync(window, page, selected), includeCursor: true);
                File.WriteAllText(status, $"Name chip and native cursor on {selected.FileName}. Dark Justified view. Orientation groups 12 Landscape / 12 Portrait. Details actions: one row. Title: {page.ViewModel.MiscTitle}. Comment: {page.ViewModel.MiscComments}");
            }
            else if (fileName == "1-Gallery")
            {
                using (var seed = new LibraryDatabase(library))
                {
                    seed.AddRootFolder(Path.Combine(demo, "Weekend Photos"));
                    seed.SaveSettings(new AppSettings {
                        AppTheme = 1, LayoutStyle = 3, ThumbnailSize = 314, HoverLabel = 1, LeftSidebarWidth = 270,
                        TagsPanelAutoFit = true, TagsPanelHeight = 235, WatchFoldersForChanges = false,
                        IncludeSubfoldersInFolderView = true, RatingsSectionExpanded = true,
                        FoldersPanelHeight = 218, FoldersPanelAutoFit = true
                    });
                }
                var window = new MainWindow();
                Arrange(window);
                var page = (MainPage)window.Content;
                await UntilAsync(() => !page.ViewModel.IsScanning && page.ViewModel.MediaItems.Count >= 20
                    && page.ViewModel.FilteredTags.Count >= 8
                    && page.ViewModel.MediaItems.Count(item => item.Thumbnail is not null) >= 10, "populated gallery");
                page.CloseDetailsForScreenshot();
                await Task.Delay(3550);
                VerifyExpandedRatings(page);
                var hovered = page.ViewModel.MediaItems.Single(item => item.FileName == "Headland Lighthouse.jpg");
                await SaveNativeChromeAsync(window, output, fileName,
                    () => HoverStorePhotoAsync(window, page, hovered), includeCursor: true);
                File.WriteAllText(status, $"Name chip and native cursor on {hovered.FileName}. Gallery delivered {page.ViewModel.MediaItems.Count} photos and {page.ViewModel.FilteredTags.Count} tags.");
            }
            else if (fileName == "6-Photo-Finder")
            {
                using var database = new LibraryDatabase(library);
                var window = new PhotoFinderWindow(metadata, database, 1, 0);
                Arrange(window, restoredWidth: 1920);
                var page = (PhotoFinderPage)window.Content;
                page.ViewModel.AddTargetPhotos(new[] { Path.Combine(demo, "Reference Photos", "Sea Stack at Dusk.jpg") });
                page.ViewModel.AddSearchFolder(Path.Combine(demo, "Photo Archive"));
                await page.ViewModel.FindAsync();
                await UntilAsync(() => page.ViewModel.TargetThumbnail is not null
                    && page.ViewModel.Matches.Count(row => row.Thumbnail is not null) >= 5, "Finder thumbnail matches");
                if (page.ViewModel.Matches.Count != 5 || !page.ViewModel.Matches.Any(row => row.Model.HammingDistance > 0))
                    throw new InvalidOperationException("Expected four exact matches and one close crop.");
                await Task.Delay(500);
                await SaveNativeChromeAsync(window, output, fileName, requireMaximized: false);
                File.WriteAllText(status, $"Photo Finder returned {page.ViewModel.Matches.Count} matches.");
            }
            else
            {
                throw new ArgumentException($"Unknown screenshot filename: {fileName}");
            }
        }
        catch (Exception exception)
        {
            File.WriteAllText(status, $"FAILED {exception}");
            Environment.ExitCode = 1;
        }
        finally
        {
            Application.Current.Exit();
        }
    }

    private static void Arrange(Window window, int restoredWidth = 0)
    {
        window.Activate();
        if (window.AppWindow.Presenter is not OverlappedPresenter presenter)
            throw new InvalidOperationException("The demo window has no standard caption controls.");
        if (restoredWidth == 0)
        {
            presenter.Maximize();
            return;
        }
        presenter.Restore();
        var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int width = Math.Min(restoredWidth, Math.Min(area.Width - 24, (area.Height - 24) * 16 / 9));
        int height = width * 9 / 16;
        window.AppWindow.ResizeClient(new SizeInt32(width, height));
        window.AppWindow.Move(new PointInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2));
        window.Activate();
    }

    private static void VerifyExpandedRatings(MainPage page)
    {
        var tagFit = (TextBlock)page.FindName("TagsFitLabel");
        var folderFit = (TextBlock)page.FindName("FoldersFitLabel");
        if (!page.ViewModel.Settings.TagsPanelAutoFit || !page.ViewModel.Settings.FoldersPanelAutoFit ||
            tagFit.Text != TagShelf.App.Resources.Strings.CommonFit || folderFit.Text != TagShelf.App.Resources.Strings.CommonFit)
            throw new InvalidOperationException("The tags and folder panels must both show Fit.");
        var list = (ListView)page.FindName("RatingsListView");
        var bounds = list.TransformToVisual(page).TransformBounds(new Windows.Foundation.Rect(0, 0, list.ActualWidth, list.ActualHeight));
        if (list.Visibility != Visibility.Visible || list.Items.Count != 6 || list.ActualHeight < 135
            || bounds.Bottom > page.ActualHeight + 1)
            throw new InvalidOperationException($"Ratings is not fully visible. Rows {list.Items.Count}; list bottom {bounds.Bottom}, page {page.ActualHeight}.");
    }

    private static async Task ClickControlAsync(Window window, FrameworkElement control, byte modifier)
    {
        nint handle = WindowNative.GetWindowHandle(window);
        var root = (FrameworkElement)window.Content;
        double scale = root.XamlRoot.RasterizationScale;
        var local = control.TransformToVisual(root)
            .TransformPoint(new Windows.Foundation.Point(control.ActualWidth * 0.52, control.ActualHeight * 0.5));
        var point = new Point { X = (int)Math.Round(local.X * scale), Y = (int)Math.Round(local.Y * scale) };
        if (!ClientToScreen(handle, ref point) || GetAncestor(WindowFromPoint(point), 2) != handle)
            throw new InvalidOperationException("The target filter control is not on the unobscured demo window.");

        SetCursorPos(point.X, point.Y);
        await Task.Delay(90);
        if (GetAncestor(WindowFromPoint(point), 2) != handle ||
            (modifier != 0 && GetForegroundWindow() != handle) ||
            (GetAsyncKeyState(0x11) & 0x8000) != 0 || (GetAsyncKeyState(0x12) & 0x8000) != 0)
            throw new InvalidOperationException("The demo was not ready for isolated input.");
        if (modifier != 0) keybd_event(modifier, 0, 0, 0);
        try
        {
            await Task.Delay(55);
            mouse_event(0x0002, 0, 0, 0, 0);
            await Task.Delay(45);
            mouse_event(0x0004, 0, 0, 0, 0);
            await Task.Delay(150);
        }
        finally
        {
            if (modifier != 0) keybd_event(modifier, 0, 0x0002, 0);
        }
    }

    private static async Task HoverStorePhotoAsync(Window window, MainPage page, MediaItemViewModel photo)
    {
        if (page.ViewModel.Settings.HoverLabel != 1 || !photo.HasHoverLabel || photo.HoverLabelText != photo.FileName)
            throw new InvalidOperationException("Label on hover is not configured to show the photo name.");

        FrameworkElement? tile = null;
        await UntilAsync(() => (tile = Descendants(page).OfType<FrameworkElement>()
            .FirstOrDefault(element => ReferenceEquals(element.Tag, photo) && element.ActualWidth > 100
                && Descendants(element).OfType<Border>().Any(border => Equals(border.Tag, "TileHoverLabel")))) is not null,
            $"the visible tile for {photo.FileName}");
        var label = Descendants(tile!).OfType<Border>().Single(border => Equals(border.Tag, "TileHoverLabel"));
        var local = tile!.TransformToVisual(page).TransformPoint(
            new Windows.Foundation.Point(tile.ActualWidth * 0.25, tile.ActualHeight * 0.71));
        if (local.X < 0 || local.Y < 0 || local.X >= page.ActualWidth || local.Y >= page.ActualHeight)
            throw new InvalidOperationException($"The gallery tile for {photo.FileName} is outside the screen: {local}.");
        double scale = page.XamlRoot.RasterizationScale;
        nint handle = WindowNative.GetWindowHandle(window);
        var point = new Point { X = (int)Math.Round(local.X * scale), Y = (int)Math.Round(local.Y * scale) };
        if (!ClientToScreen(handle, ref point) || GetAncestor(WindowFromPoint(point), 2) != handle || !SetCursorPos(point.X, point.Y))
            throw new InvalidOperationException("Windows could not position the cursor over the target photo.");
        var corner = new Point { X = 80, Y = 85 };
        ClientToScreen(handle, ref corner);
        SetCursorPos(corner.X, corner.Y);
        await Task.Delay(160);
        SetCursorPos(point.X - 12, point.Y - 4);
        mouse_event(0x0001, 12, 4, 0, 0);
        await Task.Delay(620);
        SetCursorPos(point.X, point.Y);
        await Task.Delay(300);
        await UntilAsync(() => label.Visibility == Visibility.Visible && label.Opacity == 1 &&
            label.Child is TextBlock labelText && labelText.Text == photo.FileName,
            $"the native Name chip for {photo.FileName}");
        if (!GetCursorPos(out var actual) || actual.X != point.X || actual.Y != point.Y)
            throw new InvalidOperationException("The pointer moved or the Name chip was dismissed before capture.");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    private static async Task UntilAsync(Func<bool> ready, string reason)
    {
        var elapsed = Stopwatch.StartNew();
        while (!ready())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(24))
                throw new TimeoutException($"Timed out waiting for {reason}.");
            await Task.Delay(65);
        }
    }

    private static async Task SaveNativeChromeAsync(Window window, string output, string fileName, Func<Task>? prepareOverlay = null, bool requireMaximized = true, bool includeCursor = false)
    {
        nint handle = WindowNative.GetWindowHandle(window);
        window.AppWindow.Show();
        window.Activate();
        const uint keepLocation = 0x0001 | 0x0002 | 0x0040;
        if (!SetWindowPos(handle, new nint(-1), 0, 0, 0, 0, keepLocation))
            throw new InvalidOperationException("The demo window could not be raised for a native caption capture.");

        byte[] bytes;
        int width;
        int height;
        GetCursorPos(out var originalCursor);
        try
        {
            SetForegroundWindow(handle);
            await Task.Delay(420);
            if (prepareOverlay is not null) await prepareOverlay();
            DwmFlush();

            if (!GetClientRect(handle, out var rect))
                throw new InvalidOperationException("The window client bounds are unavailable.");
            var origin = new Point();
            if (!ClientToScreen(handle, ref origin))
                throw new InvalidOperationException("The window location is unavailable.");
            if (window.AppWindow.Presenter is not OverlappedPresenter presenter ||
                IsZoomed(handle) != requireMaximized ||
                (presenter.State == OverlappedPresenterState.Maximized) != requireMaximized)
                throw new InvalidOperationException("The window was not in the requested native state.");

            var work = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            int inset = requireMaximized ? 0 : 6;
            int right = Math.Min(origin.X + rect.Right - inset, work.X + work.Width);
            int bottom = Math.Min(origin.Y + rect.Bottom - inset, work.Y + work.Height);
            origin.X = Math.Max(origin.X + inset, work.X);
            origin.Y = Math.Max(origin.Y + inset, work.Y);
            width = right - origin.X;
            height = bottom - origin.Y;
            if (requireMaximized && (width < work.Width - 8 || height < work.Height - 8))
                throw new InvalidOperationException($"The maximized capture does not fill its work area. Capture {width} × {height}. Work area {work.Width} × {work.Height}.");

            for (int row = 0; row <= 8; row++)
            {
                for (int column = 0; column <= 12; column++)
                {
                    var point = new Point
                    {
                        X = origin.X + 4 + (width - 9) * column / 12,
                        Y = origin.Y + 4 + (height - 9) * row / 8
                    };
                    var topWindow = WindowFromPoint(point);
                    if (GetAncestor(topWindow, 2) != handle)
                    {
                        GetWindowThreadProcessId(topWindow, out uint processId);
                        if (prepareOverlay is null || processId != Environment.ProcessId)
                            throw new InvalidOperationException($"The demo window is obscured near {column},{row}.");
                    }
                }
            }

            bytes = CapturePixels(origin.X, origin.Y, width, height, includeCursor);
        }
        finally
        {
            SetCursorPos(originalCursor.X, originalCursor.Y);
            SetWindowPos(handle, new nint(-2), 0, 0, 0, 0, keepLocation | 0x0010);
        }

        var folder = await StorageFolder.GetFolderFromPathAsync(output);
        var image = await folder.CreateFileAsync(fileName + ".png", CreationCollisionOption.ReplaceExisting);
        using var stream = await image.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, bytes);
        await encoder.FlushAsync();
    }

    private static byte[] CapturePixels(int left, int top, int width, int height, bool includeCursor = false)
    {
        nint source = GetDC(0);
        nint destination = CreateCompatibleDC(source);
        var header = new BitmapInfoHeader { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
        nint bitmap = CreateDIBSection(source, ref header, 0, out nint pixels, 0, 0);
        nint previous = SelectObject(destination, bitmap);
        try
        {
            if (bitmap == 0 || pixels == 0 || !BitBlt(destination, 0, 0, width, height, source, left, top, 0x00cc0020))
                throw new InvalidOperationException("Unable to capture the isolated app window.");
            if (includeCursor)
            {
                var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
                if (!GetCursorInfo(ref cursor) || (cursor.Flags & 1) == 0 ||
                    cursor.Position.X < left || cursor.Position.X >= left + width ||
                    cursor.Position.Y < top || cursor.Position.Y >= top + height ||
                    !GetIconInfo(cursor.Handle, out var icon))
                    throw new InvalidOperationException("The live Windows cursor is unavailable.");
                try
                {
                    if (!DrawIconEx(destination, cursor.Position.X - left - (int)icon.HotspotX,
                        cursor.Position.Y - top - (int)icon.HotspotY, cursor.Handle, 0, 0, 0, 0, 3))
                        throw new InvalidOperationException("Windows could not render the live cursor into the capture.");
                }
                finally
                {
                    if (icon.Mask != 0) DeleteObject(icon.Mask);
                    if (icon.Color != 0) DeleteObject(icon.Color);
                }
            }
            var bytes = new byte[width * height * 4];
            Marshal.Copy(pixels, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            SelectObject(destination, previous);
            DeleteObject(bitmap);
            DeleteDC(destination);
            ReleaseDC(0, source);
        }
    }

    private sealed record DemoFile(string Path);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)] private struct CursorInfo { public int Size; public int Flags; public nint Handle; public Point Position; }
    [StructLayout(LayoutKind.Sequential)] private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool IsIcon;
        public uint HotspotX, HotspotY;
        public nint Mask, Color;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo cursor);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(nint handle, out IconInfo icon);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(nint device, int x, int y, nint icon, int width, int height, int step, nint brush, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint handle, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint handle, uint flags);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint handle);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, nuint extra);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint handle);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint handle, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint handle, ref Point point);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint bitmap);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint bitmap);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader header, uint mode, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint target, int x, int y, int width, int height, nint source, int left, int top, uint operation);
}


// This companion is compiled only into the temporary screenshot build. Both calls use the app's normal actions.
public sealed partial class MainPage
{
    internal void CloseDetailsForScreenshot()
    {
        if (RightInspectorBorder.Visibility == Visibility.Visible)
            ToggleRightPaneButton_Click(this, new RoutedEventArgs());
    }

    internal void OpenPhotoForScreenshot(MediaItemViewModel photo) => OpenLightboxViewer(photo);

    internal void SelectPhotoForScreenshot(MediaItemViewModel photo) => SyncGridSelectionToItem(photo, animateScroll: false);
}