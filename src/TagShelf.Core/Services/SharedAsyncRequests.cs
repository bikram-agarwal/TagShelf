namespace TagShelf.Core.Services;

/// <summary>Shares pending work by key and cancels the producer only after its last consumer leaves.</summary>
internal sealed class SharedAsyncRequests<TKey, TResult> where TKey : notnull
{
    private readonly object _gate = new();
    private readonly Dictionary<TKey, Request> _pending;
    private readonly Func<TKey, CancellationToken, Task<TResult>> _load;

    public SharedAsyncRequests(Func<TKey, CancellationToken, Task<TResult>> load, IEqualityComparer<TKey>? comparer = null)
    {
        _load = load;
        _pending = new(comparer);
    }

    public async Task<TResult> GetAsync(TKey key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Request request;
        bool start;
        lock (_gate)
        {
            start = !_pending.TryGetValue(key, out request!);
            if (start)
            {
                request = new Request();
                _pending.Add(key, request);
            }
            request.Waiters++;
        }

        if (start) _ = CompleteAsync(key, request);
        try
        {
            return await request.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (--request.Waiters == 0 && IsCurrentRequest(key, request))
                {
                    _pending.Remove(key);
                    request.Cancellation = request.Source.CancelAsync();
                }
            }
        }
    }

    public void CancelAll()
    {
        lock (_gate)
        {
            foreach (var request in _pending.Values)
            {
                request.Cancellation = request.Source.CancelAsync();
                request.Completion.TrySetCanceled(request.Source.Token);
            }
            _pending.Clear();
        }
    }

    private async Task CompleteAsync(TKey key, Request request)
    {
        try
        {
            request.Completion.TrySetResult(await _load(key, request.Source.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException ex)
        {
            request.Completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            request.Completion.TrySetException(ex);
            // All consumers may already have left while the load was reporting its failure.
            _ = request.Completion.Task.Exception;
        }
        finally
        {
            lock (_gate)
            {
                if (IsCurrentRequest(key, request)) _pending.Remove(key);
            }

            try { await request.Cancellation.ConfigureAwait(false); }
            catch (AggregateException) { /* A cancellation callback failed after all consumers left. */ }
            request.Source.Dispose();
        }
    }

    private bool IsCurrentRequest(TKey key, Request request)
        => _pending.TryGetValue(key, out var current) && ReferenceEquals(current, request);

    private sealed class Request
    {
        public readonly CancellationTokenSource Source = new();
        public readonly TaskCompletionSource<TResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Cancellation { get; set; } = Task.CompletedTask;
        public int Waiters { get; set; }
    }
}
