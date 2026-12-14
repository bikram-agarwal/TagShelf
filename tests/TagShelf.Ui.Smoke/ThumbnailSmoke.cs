using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TagShelf.App.Shell;
using TagShelf.Core.Metadata;
using TagShelf.Core.Storage;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace TagShelf.App;

internal static class ThumbnailSmoke
{
    private const int RowCount = 120;
    private const int ImageWidth = 96;
    private const int ImageHeight = 72;

    internal static async Task RunAsync(Action exit)
    {
        var window = new Window { Title = "TagShelf thumbnail smoke test" };
        try
        {
            if (!AppPaths.IsPortableMode())
                throw new InvalidOperationException("The smoke test requires isolated portable app data.");

            var data = AppPaths.GetDataDirectory();
            var target = Path.Combine(data, "target.png");
            var source = Directory.CreateDirectory(Path.Combine(data, "source")).FullName;
            var destination = Directory.CreateDirectory(Path.Combine(data, "destination")).FullName;
            await CreateImageAsync(target);
            for (int index = 0; index < RowCount; index++)
            {
                var name = $"image-{index:D3}.png";
                File.Copy(target, Path.Combine(source, name));
                File.Copy(target, Path.Combine(destination, name));
            }

            window.AppWindow.Resize(new SizeInt32(1280, 900));
            window.AppWindow.Show(false);
            await VerifyLocalPhotoAsync(window, data);
            using var database = new LibraryDatabase(Path.Combine(data, "library.db"));
            var metadata = new FixtureMetadata(destination);

            var finder = new PhotoFinderPage(metadata, database);
            window.Content = finder;
            try
            {
                finder.ViewModel.AddTargetPhotos(new[] { target });
                finder.ViewModel.AddSearchFolder(source);
                await finder.ViewModel.FindAsync();
                var matches = finder.ViewModel.Matches;
                await VerifyAsync(finder, "Photo Finder", matches.Count, 1,
                    index => matches[index].Thumbnail is not null);
            }
            finally
            {
                finder.Cleanup();
            }

            var compare = new ComparePage(metadata, database, _ => { }, () => Array.Empty<TagShelf.Core.Models.CompareFolderPair>(),
                (_, _) => { }, _ => { }, () => { });
            window.Content = compare;
            try
            {
                compare.ViewModel.AddSourceFolder(source);
                compare.ViewModel.AddDestinationFolder(destination);
                await compare.ViewModel.RunCompareAsync();
                var differences = compare.ViewModel.Differences;
                await VerifyAsync(compare, "Folder Compare", differences.Count, 2,
                    index => differences[index].SourceThumbnail is not null && differences[index].DestinationThumbnail is not null);
            }
            finally
            {
                compare.Cleanup();
            }

            File.WriteAllText(Path.Combine(data, "thumbnail-smoke.txt"),
                "PASS - Local photo rotation and replacement, and result thumbnails before and after scrolling.");
        }
        catch (Exception exception)
        {
            Environment.ExitCode = 1;
            if (AppPaths.IsPortableMode())
                File.WriteAllText(Path.Combine(AppPaths.GetDataDirectory(), "thumbnail-smoke.txt"), $"FAIL - {exception}");
        }
        finally
        {
            window.Content = null;
            exit();
        }
    }

    private static async Task VerifyAsync(Page page, string name, int rows, int imageCount, Func<int, bool> loaded)
    {
        if (rows != RowCount)
            throw new InvalidOperationException($"{name} returned {rows} rows, expected {RowCount}.");

        ItemsRepeater? repeater = null;
        await WaitAsync(() =>
        {
            repeater = Descendants(page).OfType<ItemsRepeater>()
                .FirstOrDefault(candidate => candidate.ItemsSourceView?.Count == rows);
            return repeater is not null;
        }, $"{name} results repeater");

        var results = repeater!;
        await WaitAsync(() => loaded(0) && HasImages(results.TryGetElement(0), imageCount),
            $"{name} initial thumbnails");
        if (Enumerable.Range(0, rows).Any(index => loaded(index) && results.TryGetElement(index) is null))
            throw new InvalidOperationException($"{name} loaded thumbnails for unrealized rows.");

        var parent = VisualTreeHelper.GetParent(results);
        while (parent is not null && parent is not ScrollViewer)
            parent = VisualTreeHelper.GetParent(parent);

        if (parent is not ScrollViewer scroll ||
            scroll.ScrollableHeight <= 0 ||
            !scroll.ChangeView(null, scroll.ScrollableHeight / 2, null, true))
            throw new InvalidOperationException($"{name} results could not scroll.");

        await WaitAsync(() =>
            !loaded(0) && results.TryGetElement(0) is null &&
            Enumerable.Range(1, rows - 1).Any(index => loaded(index) && HasImages(results.TryGetElement(index), imageCount)),
            $"{name} thumbnail recycling after scrolling");
    }

    private static bool HasImages(UIElement? element, int count)
    {
        return element is not null &&
            Descendants(element).OfType<Image>().Count(image => image.Source is not null) >= count;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject element)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            var child = VisualTreeHelper.GetChild(element, index);
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    private static async Task WaitAsync(Func<bool> condition, string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            while (!condition())
                await Task.Delay(30, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {description}.");
        }
    }

    private static async Task VerifyLocalPhotoAsync(Window window, string data)
    {
        const int thumbnailSize = 64;
        var path = Path.Combine(data, "orientation.jpg");
        var thumbnails = new ShellThumbnailService();
        await CreateImageAsync(path, orientation: 6);
        var rotated = await thumbnails.GetLocalPhotoAsync(path, thumbnailSize, window.DispatcherQueue,
            CancellationToken.None);
        if (rotated is not WriteableBitmap { PixelWidth: 48, PixelHeight: thumbnailSize })
            throw new InvalidOperationException("The local decoder did not respect JPEG orientation and thumbnail size.");

        await CreateImageAsync(path, orientation: 1);
        var replaced = await thumbnails.GetLocalPhotoAsync(path, thumbnailSize, window.DispatcherQueue,
            CancellationToken.None);
        if (replaced is not WriteableBitmap { PixelWidth: thumbnailSize, PixelHeight: 48 })
            throw new InvalidOperationException("A load without caching did not read the replacement photo.");
    }

    private static async Task CreateImageAsync(string path, ushort? orientation = null)
    {
        using (File.Create(path)) { }
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoderId = orientation.HasValue ? BitmapEncoder.JpegEncoderId : BitmapEncoder.PngEncoderId;
        var encoder = await BitmapEncoder.CreateAsync(encoderId, stream);
        var pixels = new byte[ImageWidth * ImageHeight * 4];
        Array.Fill(pixels, (byte)160);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, ImageWidth, ImageHeight, 96, 96, pixels);
        if (orientation is ushort value)
        {
            const string exifOrientation = "/app1/ifd/{ushort=274}";
            await encoder.BitmapProperties.SetPropertiesAsync(new Dictionary<string, BitmapTypedValue>
            {
                [exifOrientation] = new(value, PropertyType.UInt16)
            });
        }
        await encoder.FlushAsync();
    }

    private sealed class FixtureMetadata(string destination) : IMetadataService
    {
        public MediaMetadata ReadMetadata(string path, bool cloudOnly)
        {
            bool isDestination = string.Equals(Path.GetDirectoryName(path), destination, StringComparison.OrdinalIgnoreCase);
            return new(isDestination ? new[] { "destination" } : new[] { "source" }, null, ImageWidth, ImageHeight, 0);
        }

        public void WriteTags(string path, IReadOnlyList<string> tags, bool preserve)
        {
            throw new NotSupportedException();
        }

        public void WriteRating(string path, int rating, bool preserve)
        {
            throw new NotSupportedException();
        }
    }
}
