using Microsoft.UI.Xaml;
using TagShelf.Core.Diagnostics;

namespace TagShelf.App.Shell;

/// <summary>
/// The UI thread's <see cref="SynchronizationContext"/>, with one addition: once the main window exists, an exception that
/// comes back through it is logged and the app carries on.
///
/// Why it is needed: when an <c>async void</c> method (every click handler here) fails after an <c>await</c>, the exception
/// is re-thrown through this context, i.e. inside a dispatcher callback. An exception that escapes one of those ends the
/// process on the spot — a fail-fast inside the dispatcher — and <see cref="Application.UnhandledException"/> is never
/// raised for it, so that handler alone cannot keep the app (and an edit still being written) alive. Exceptions raised by
/// XAML's own event dispatch do reach that handler; this covers the rest.
///
/// Before the window exists the exception is left alone: a failed start must stay fatal rather than leave an invisible process.
/// </summary>
internal sealed class GuardedSynchronizationContext : SynchronizationContext
{
    private readonly SynchronizationContext _inner;

    public GuardedSynchronizationContext(SynchronizationContext inner) => _inner = inner;

    public override void Post(SendOrPostCallback d, object? state) => _inner.Post(callbackState => Run(d, callbackState), state);

    public override void Send(SendOrPostCallback d, object? state) => _inner.Send(callbackState => Run(d, callbackState), state);

    public override SynchronizationContext CreateCopy() => new GuardedSynchronizationContext(_inner.CreateCopy());

    private static void Run(SendOrPostCallback d, object? state)
    {
        try
        {
            d(state);
        }
        catch (Exception ex) when (Application.Current is App { HasMainWindow: true })
        {
            DiagnosticLog.Error("UI.AsyncException", "Unhandled exception in an async method; the app kept running.", ex);
        }
    }
}
