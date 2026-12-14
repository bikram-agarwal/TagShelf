using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;
using Windows.Storage.Streams;

namespace TagShelf.App.Shell;

/// <summary>
/// Loads native Windows Shell thumbnails (IShellItemImageFactory) which automatically reuse
/// the Windows thumbnail cache, installed HEIC/MP4 codecs, and OneDrive cloud thumbnails
/// without hydrating online-only files.
/// </summary>
public sealed class ShellThumbnailService
{
    private static readonly Guid IidShellItemImageFactory = new("BCC18B79-BA16-442F-80C4-8A59C30C463B");

    private const uint SiigbfResizeToFit = 0x00;
    private const uint SiigbfBiggerSizeOk = 0x01;
    private const uint SiigbfThumbnailOnly = 0x08;
    private const uint SiigbfInCacheOnly = 0x10;

    private readonly record struct CachedThumbnail(byte[] Pixels, int Width, int Height);

    private readonly SemaphoreSlim _concurrencyGate = new(6, 6);
    private readonly ConcurrentDictionary<string, CachedThumbnail> _pixelCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cacheLock = new();
    private readonly Queue<string> _cacheOrder = new();
    private long _cacheGeneration;
    private long _cachedBytes;
    private const long MaxCacheBytes = 24L * 1024 * 1024;

    public (int CachedCount, long CachedBytes, int ActiveJobs) GetCacheStats() =>
        (_pixelCache.Count, Volatile.Read(ref _cachedBytes), Math.Max(0, 6 - _concurrencyGate.CurrentCount));

    public void ClearCache()
    {
        lock (_cacheLock)
        {
            Interlocked.Increment(ref _cacheGeneration);
            _pixelCache.Clear();
            _cacheOrder.Clear();
            Volatile.Write(ref _cachedBytes, 0);
        }
    }

    /// <summary>
    /// Extracts a crisp single video keyframe directly via Media Foundation (bypassing Windows Explorer's
    /// low-res shell thumbnail cache) for full-size single-item previews (Lightbox replay & Inspector).
    /// Copies the encoded frame into memory and releases the file immediately so edits/deletes are never blocked.
    /// The frame is made at the size it will be shown, at most <paramref name="maxWidth"/> x <paramref name="maxHeight"/>
    /// device pixels (0 = no limit on that side), never bigger than the video itself: asking Media Foundation for a 4K
    /// video's full frame and shrinking it afterwards cost about 130 MB more while it ran.
    /// </summary>
    public static async Task<BitmapImage?> ExtractVideoFrameAsync(
        string filePath,
        int maxWidth,
        int maxHeight,
        DispatcherQueue dispatcher,
        CancellationToken cancellationToken = default)
    {
        int maxDecodeWidth = maxWidth;
        byte[]? encodedBytes;
        int originalWidth;
        try
        {
            var result = await Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var storageFile = await StorageFile.GetFileFromPathAsync(filePath).AsTask(cancellationToken);
                var clip = await MediaClip.CreateFromFileAsync(storageFile).AsTask(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                var composition = new MediaComposition();
                composition.Clips.Add(clip);

                double durationMs = clip.OriginalDuration.TotalMilliseconds;
                var sampleTime = durationMs > 200
                    ? TimeSpan.FromMilliseconds(Math.Min(1000, durationMs * 0.1))
                    : TimeSpan.Zero;

                // The clip's size is already the upright one (a phone's rotation flag is applied: a 1920 x 1080 file flagged 90
                // degrees reports 1080 x 1920, and its frame comes out that way). Only the width is asked for: given a height
                // too, GetThumbnailAsync stretches the frame to exactly that size; given 0 it keeps the shape. 0 x 0 = full size.
                int frameWidth = 0;
                var videoProperties = clip.GetVideoEncodingProperties();
                if (videoProperties is { Width: > 0, Height: > 0 })
                {
                    double scale = 1.0;
                    if (maxWidth > 0) scale = Math.Min(scale, (double)maxWidth / videoProperties.Width);
                    if (maxHeight > 0) scale = Math.Min(scale, (double)maxHeight / videoProperties.Height);
                    if (scale < 1.0) frameWidth = Math.Max(2, (int)Math.Round(videoProperties.Width * scale));
                }

                using var imageStream = await composition.GetThumbnailAsync(
                    sampleTime,
                    frameWidth,
                    0,
                    VideoFramePrecision.NearestKeyFrame).AsTask(cancellationToken);

                if (imageStream is null || imageStream.Size == 0) return null;

                int orientedWidth = 0;
                try
                {
                    var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(imageStream).AsTask(cancellationToken);
                    orientedWidth = (int)decoder.OrientedPixelWidth;
                    imageStream.Seek(0);
                }
                catch
                {
                    imageStream.Seek(0);
                }

                var bytes = new byte[imageStream.Size];
                using var readStream = imageStream.AsStreamForRead();
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int read = await readStream.ReadAsync(bytes.AsMemory(offset, bytes.Length - offset), cancellationToken);
                    if (read == 0) break;
                    offset += read;
                }
                return ((byte[] Bytes, int OriginalWidth)?)(bytes, orientedWidth);
            }, cancellationToken);

            if (result is null || cancellationToken.IsCancellationRequested) return null;
            encodedBytes = result.Value.Bytes;
            originalWidth = result.Value.OriginalWidth;
        }
        catch
        {
            return null;
        }

        var completion = new TaskCompletionSource<BitmapImage?>();
        if (!dispatcher.TryEnqueue(async () =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    completion.TrySetResult(null);
                    return;
                }

                var bitmap = new BitmapImage();
                if (maxDecodeWidth > 0 && originalWidth > maxDecodeWidth)
                {
                    bitmap.DecodePixelWidth = maxDecodeWidth;
                    bitmap.DecodePixelType = DecodePixelType.Physical;
                }

                using var memoryStream = new InMemoryRandomAccessStream();
                await memoryStream.WriteAsync(encodedBytes.AsBuffer());
                memoryStream.Seek(0);
                await bitmap.SetSourceAsync(memoryStream);
                completion.TrySetResult(bitmap);
            }
            catch
            {
                completion.TrySetResult(null);
            }
        }))
        {
            completion.TrySetResult(null);
        }
        return await completion.Task;
    }

    internal async Task<ImageSource?> GetLocalPhotoAsync(string filePath, int size,
        DispatcherQueue dispatcher, CancellationToken token)
    {
        try
        {
            var thumbnail = await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
                using var stream = file.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);

                // BitmapTransform scales before applying EXIF orientation.
                double scale = Math.Min(1d, (double)size / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
                uint width = Math.Max(1u, (uint)Math.Round(decoder.PixelWidth * scale));
                uint height = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * scale));
                var transform = new BitmapTransform { ScaledWidth = width, ScaledHeight = height };
                var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb)
                    .AsTask(token).ConfigureAwait(false);
                bool swappedAxes = decoder.OrientedPixelWidth != decoder.PixelWidth;
                return new CachedThumbnail(pixels.DetachPixelData(), (int)(swappedAxes ? height : width),
                    (int)(swappedAxes ? width : height));
            }, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            // Only the small pixel copy needs the UI thread after a visible row requests a photo.
            return await CreateBitmapOnUiThreadAsync(dispatcher, thumbnail.Pixels, thumbnail.Width, thumbnail.Height,
                token, DispatcherQueuePriority.High).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null; // A Windows Shell provider may still have a thumbnail for this file.
        }
    }

    public async Task<ImageSource?> GetThumbnailAsync(
        string filePath,
        int size,
        bool isCloudOnly,
        DispatcherQueue dispatcher,
        bool isVideo = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long generation = Volatile.Read(ref _cacheGeneration);
        var cacheKey = $"{size}|{isCloudOnly}|{filePath}";
        if (_pixelCache.TryGetValue(cacheKey, out var cached))
        {
            return await CreateBitmapOnUiThreadAsync(dispatcher, cached.Pixels, cached.Width, cached.Height);
        }

        await _concurrencyGate.WaitAsync(cancellationToken);
        try
        {
            var rawResult = await Task.Run(() => ExtractThumbnailPixels(filePath, size, isCloudOnly), cancellationToken);
            if (rawResult is null && !isCloudOnly)
            {
                // Transient lock or Shell cache invalidation right after a metadata write: retry once briefly.
                await Task.Delay(250, cancellationToken);
                rawResult = await Task.Run(() => ExtractThumbnailPixels(filePath, size, isCloudOnly), cancellationToken);
            }

            if (rawResult is not null)
            {
                var (pixels, width, height) = rawResult.Value;
                cancellationToken.ThrowIfCancellationRequested();
                CachePixels(cacheKey, pixels, width, height, generation);
                return await CreateBitmapOnUiThreadAsync(dispatcher, pixels, width, height);
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _concurrencyGate.Release();
        }

        // If Windows Shell has no cached thumbnail for an edited local video, extract a frame directly via MediaComposition.
        if (!isCloudOnly && isVideo)
        {
            return await ExtractVideoFrameAsync(filePath, size, size, dispatcher, cancellationToken);
        }

        return null;
    }

    private void CachePixels(string cacheKey, byte[] pixels, int width, int height, long generation)
    {
        lock (_cacheLock)
        {
            if (_cacheGeneration != generation || !_pixelCache.TryAdd(cacheKey, new CachedThumbnail(pixels, width, height)))
                return;

            _cacheOrder.Enqueue(cacheKey);
            _cachedBytes += pixels.Length;
            while (_cachedBytes > MaxCacheBytes && _cacheOrder.TryDequeue(out var oldest))
            {
                if (_pixelCache.TryRemove(oldest, out var removed)) _cachedBytes -= removed.Pixels.Length;
            }
        }
    }

    private static Task<WriteableBitmap?> CreateBitmapOnUiThreadAsync(
        DispatcherQueue dispatcher,
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken token = default,
        DispatcherQueuePriority priority = DispatcherQueuePriority.Normal)
    {
        var completion = new TaskCompletionSource<WriteableBitmap?>();
        if (!dispatcher.TryEnqueue(priority, () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var bitmap = new WriteableBitmap(width, height);
                using var stream = bitmap.PixelBuffer.AsStream();
                stream.Write(bgraPixels, 0, bgraPixels.Length);
                bitmap.Invalidate();
                completion.TrySetResult(bitmap);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                completion.TrySetCanceled(token);
            }
            catch
            {
                completion.TrySetResult(null);
            }
        }))
        {
            completion.TrySetResult(null);
        }
        return completion.Task;
    }

    private static (byte[] Pixels, int Width, int Height)? ExtractThumbnailPixels(string filePath, int size, bool isCloudOnly)
    {
        int hresult = SHCreateItemFromParsingName(filePath, IntPtr.Zero, IidShellItemImageFactory, out var factory);
        if (hresult < 0 || factory is null) return null;

        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            var requestedSize = new NativeSize(size, size);
            uint flags = isCloudOnly
                ? (SiigbfThumbnailOnly | SiigbfBiggerSizeOk | SiigbfInCacheOnly)
                : (SiigbfThumbnailOnly | SiigbfBiggerSizeOk);

            hresult = factory.GetImage(requestedSize, flags, out hBitmap);
            if ((hresult < 0 || hBitmap == IntPtr.Zero) && size > 256)
            {
                hBitmap = IntPtr.Zero;
                hresult = factory.GetImage(new NativeSize(256, 256), flags, out hBitmap);
            }

            if (hresult < 0 || hBitmap == IntPtr.Zero)
            {
                return null; // Never fall back to SiigbfResizeToFit (returns generic white document icon)
            }

            return CopyHBitmapToBgra(hBitmap);
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            Marshal.ReleaseComObject(factory);
        }
    }

    private static unsafe (byte[] Pixels, int Width, int Height)? CopyHBitmapToBgra(IntPtr hBitmap)
    {
        if (GetObject(hBitmap, Marshal.SizeOf<BitmapInfo>(), out var bmpInfo) == 0)
        {
            return null;
        }

        int width = bmpInfo.bmWidth;
        int height = Math.Abs(bmpInfo.bmHeight);
        if (width <= 0 || height <= 0) return null;

        var header = new BitmapInfoHeader
        {
            biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            biWidth = width,
            biHeight = -height, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        var pixels = new byte[width * height * 4];
        IntPtr screenDc = GetDC(IntPtr.Zero);
        try
        {
            fixed (byte* bufferPtr = pixels)
            {
                int scanLines = GetDIBits(screenDc, hBitmap, 0, (uint)height, (IntPtr)bufferPtr, ref header, 0);
                if (scanLines == 0) return null;
            }
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }

        // GDI 32-bit HBITMAPs for opaque images (e.g. JPEGs) frequently leave every alpha byte as 0x00.
        // WinUI 3 WriteableBitmap renders A=0 as completely transparent, so force opaque alpha when all alpha bytes are 0.
        bool hasAnyAlpha = false;
        for (int index = 3; index < pixels.Length; index += 4)
        {
            if (pixels[index] != 0)
            {
                hasAnyAlpha = true;
                break;
            }
        }

        if (!hasAnyAlpha)
        {
            for (int index = 3; index < pixels.Length; index += 4)
            {
                pixels[index] = 0xFF;
            }
        }

        return (pixels, width, height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize(int cx, int cy)
    {
        public int cx = cx;
        public int cy = cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [ComImport]
    [Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, uint flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        IntPtr pbc,
        in Guid riid,
        out IShellItemImageFactory? ppv);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hObject, int cbBuffer, out BitmapInfo lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbm,
        uint start,
        uint cLines,
        IntPtr lpvBits,
        ref BitmapInfoHeader lpbmi,
        uint usage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
}
