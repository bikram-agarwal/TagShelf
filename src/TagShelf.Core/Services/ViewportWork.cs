namespace TagShelf.Core.Services;

/// <summary>Runs one load per visible lifetime. Calls and result delivery belong to the consumer's UI context.</summary>
internal sealed class ViewportWork<TResult>(
    Func<CancellationToken, Task<TResult>> load, Action<TResult> publish, Action clear)
{
    private Session? _visible;

    public void SetVisible(bool visible)
    {
        if (visible)
        {
            if (_visible is null)
            {
                var session = new Session();
                _visible = session;
                _ = LoadAsync(session);
            }
        }
        else if (_visible is { } previous)
        {
            _visible = null;
            previous.Source?.Cancel();
            clear();
        }
    }

    private async Task LoadAsync(Session session)
    {
        using var source = session.Source!;
        try
        {
            var result = await load(source.Token);
            if (ReferenceEquals(_visible, session)) publish(result);
        }
        catch (OperationCanceledException)
        {
            // The row left the viewport or was reused.
        }
        catch (Exception ex)
        {
            Diagnostics.DiagnosticLog.Verbose("Thumbnail", $"Thumbnail load failed with {ex.GetType().Name}.");
        }
        finally
        {
            session.Source = null;
        }
    }

    private sealed class Session
    {
        public CancellationTokenSource? Source { get; set; } = new();
    }
}
