using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using TagShelf.Core.Services;

namespace TagShelf.App.Shell;

/// <summary>Loads result thumbnails with one pending decode per file and size within a window.</summary>
internal sealed class ResultThumbnailService
{
    private readonly ShellThumbnailService _shell = new();
    private readonly SemaphoreSlim _loadGate = new(6, 6);
    private readonly SharedAsyncRequests<Request, ImageSource?> _requests;
    private readonly DispatcherQueue _dispatcher;
    private readonly bool _preferLocalPhoto;

    public ResultThumbnailService(DispatcherQueue dispatcher, bool preferLocalPhoto)
    {
        _dispatcher = dispatcher;
        _preferLocalPhoto = preferLocalPhoto;
        _requests = new(LoadAsync, RequestComparer.Instance);
    }

    public Task<ImageSource?> GetAsync(string path, int size, bool cloudOnly, bool video, CancellationToken cancellationToken)
        => _requests.GetAsync(new Request(path, size, cloudOnly, video), cancellationToken);

    public void Clear()
    {
        _requests.CancelAll();
        _shell.ClearCache();
    }

    private async Task<ImageSource?> LoadAsync(Request request, CancellationToken token)
    {
        await _loadGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            bool localPhoto = !request.CloudOnly && !request.Video;
            if (localPhoto && _preferLocalPhoto)
            {
                // Compare may have just overwritten a file, before Explorer updates its cached thumbnail.
                var direct = await _shell.GetLocalPhotoAsync(request.Path, request.Size, _dispatcher, token)
                    .ConfigureAwait(false);
                if (direct is not null) return direct;
            }

            var shell = await _shell.GetThumbnailAsync(request.Path, request.Size, request.CloudOnly,
                _dispatcher, request.Video, token).ConfigureAwait(false);
            if (shell is not null || !localPhoto || _preferLocalPhoto) return shell;
            return await _shell.GetLocalPhotoAsync(request.Path, request.Size, _dispatcher, token)
                .ConfigureAwait(false);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private readonly record struct Request(string Path, int Size, bool CloudOnly, bool Video);

    private sealed class RequestComparer : IEqualityComparer<Request>
    {
        public static readonly RequestComparer Instance = new();

        public bool Equals(Request left, Request right) => left.Size == right.Size && left.CloudOnly == right.CloudOnly &&
            left.Video == right.Video && StringComparer.OrdinalIgnoreCase.Equals(left.Path, right.Path);

        public int GetHashCode(Request request) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(request.Path), request.Size, request.CloudOnly, request.Video);
    }
}
