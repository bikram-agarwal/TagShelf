using Microsoft.UI.Xaml;
using TagShelf.Core.Services;
using Windows.Foundation;

namespace TagShelf.App.Shell;

/// <summary>Connects recyclable WinUI containers to the thumbnail work for their current rows.</summary>
internal sealed class ViewportThumbnailTracker<TRow, TResult>(
    Func<TRow, CancellationToken, Task<TResult>> load,
    Action<TRow, TResult> publish,
    Action<TRow> clear,
    Func<TRow, bool>? canShow = null) : IDisposable where TRow : class
{
    private readonly Dictionary<FrameworkElement, Row> _tracked = [];
    private bool _disposed;

    public void Track(FrameworkElement element, TRow model)
    {
        if (_disposed) return;
        if (_tracked.TryGetValue(element, out var existing) && ReferenceEquals(existing.Model, model)) return;
        Untrack(element);
        var work = new ViewportWork<TResult>(token => load(model, token), result => publish(model, result), () => clear(model));
        _tracked.Add(element, new Row(model, work));
        element.EffectiveViewportChanged += OnViewportChanged;
        element.SizeChanged += OnSizeChanged;
        element.Unloaded += OnUnloaded;
    }

    public void Untrack(FrameworkElement element)
    {
        if (!_tracked.Remove(element, out var row)) return;
        element.EffectiveViewportChanged -= OnViewportChanged;
        element.SizeChanged -= OnSizeChanged;
        element.Unloaded -= OnUnloaded;
        row.Work.SetVisible(false);
    }

    public void Refresh()
    {
        foreach (var (element, row) in _tracked) Update(element, row);
    }

    public void Reload(TRow? model = null)
    {
        foreach (var (element, row) in _tracked)
        {
            if (model is not null && !ReferenceEquals(model, row.Model)) continue;
            row.Work.SetVisible(false);
            Update(element, row);
        }
    }

    private void OnViewportChanged(FrameworkElement element, EffectiveViewportChangedEventArgs args)
    {
        if (!_tracked.TryGetValue(element, out var row)) return;
        row.Viewport = args.EffectiveViewport;
        Update(element, row);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is FrameworkElement element && _tracked.TryGetValue(element, out var row)) Update(element, row);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement element && _tracked.TryGetValue(element, out var row))
        {
            // WinUI can unload and reload a realized container without recycling it.
            row.Viewport = default;
            row.Work.SetVisible(false);
        }
    }

    private void Update(FrameworkElement element, Row row)
    {
        var viewport = row.Viewport;
        bool visible = viewport.Width > 0 && viewport.Height > 0 &&
            element.ActualWidth > 0 && element.ActualHeight > 0 &&
            viewport.Left < element.ActualWidth && viewport.Right > 0 &&
            viewport.Top < element.ActualHeight && viewport.Bottom > 0 &&
            (canShow?.Invoke(row.Model) ?? true);
        row.Work.SetVisible(visible);
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var element in _tracked.Keys.ToArray()) Untrack(element);
    }

    private sealed class Row(TRow model, ViewportWork<TResult> work)
    {
        public TRow Model { get; } = model;
        public ViewportWork<TResult> Work { get; } = work;
        public Rect Viewport { get; set; }
    }
}
