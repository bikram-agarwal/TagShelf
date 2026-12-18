using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace TagShelf.App.Shell;

/// <summary>
/// Keeps to one running TagShelf per data folder. Two instances on the same library would each run their own scans and
/// folder watchers and write to the same database, and their windows would show different pictures of one library. A
/// second launch therefore just asks the running instance to come to the front, and exits.
///
/// The key is the data folder, not a fixed name: a portable copy with its own <c>Data</c> folder is a different library
/// and may run beside the installed one.
/// </summary>
internal static class SingleInstanceGuard
{
    private static Mutex? _instanceMutex;
    private static EventWaitHandle? _activateRequested;
    private static RegisteredWaitHandle? _activateRegistration;
    private static string? _pendingActionFilePath;

    /// <summary>
    /// True when this process is the one to run. False when another instance already owns this data folder: it has been
    /// asked to show its window (and optionally run a Jump List action) and this process should exit. Never blocks startup because of an error here.
    /// </summary>
    public static bool TryBecomePrimary(string? pendingAction = null)
    {
        try
        {
            string dataDirectory = Path.GetFullPath(AppPaths.GetDataDirectory())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dataDirectory.ToUpperInvariant())), 0, 8);

            _pendingActionFilePath = Path.Combine(dataDirectory, ".pending-jump-action");
            _instanceMutex = new Mutex(initiallyOwned: false, $@"Local\TagShelf.Instance.{key}", out bool isFirst);
            _activateRequested = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, $@"Local\TagShelf.Activate.{key}");

            if (isFirst) return true;

            if (!string.IsNullOrWhiteSpace(pendingAction))
            {
                try
                {
                    File.WriteAllText(_pendingActionFilePath, pendingAction);
                }
                catch { }
            }

            // This process was just started by the user, so it may hand the right to take the foreground to the other one.
            AllowSetForegroundWindow(-1);
            _activateRequested.Set();
            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Calls <paramref name="onActivateRequested"/> (on a pool thread) whenever a later launch asks this instance to show itself.</summary>
    public static void ListenForActivation(Action<string?> onActivateRequested)
    {
        if (_activateRequested is null || _activateRegistration is not null) return;
        _activateRegistration = ThreadPool.RegisterWaitForSingleObject(
            _activateRequested,
            (_, _) =>
            {
                string? action = ConsumePendingAction();
                onActivateRequested(action);
            },
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    private static string? ConsumePendingAction()
    {
        if (string.IsNullOrEmpty(_pendingActionFilePath) || !File.Exists(_pendingActionFilePath))
        {
            return null;
        }

        try
        {
            string action = File.ReadAllText(_pendingActionFilePath).Trim();
            File.Delete(_pendingActionFilePath);
            return string.IsNullOrWhiteSpace(action) ? null : action;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Releases the single-instance mutex and activation event before exiting for an in-place update,
    /// so the relaunched process can immediately become primary.
    /// </summary>
    public static void Release()
    {
        try
        {
            _activateRegistration?.Unregister(waitObject: null);
            _activateRegistration = null;
        }
        catch { }

        try
        {
            _activateRequested?.Dispose();
            _activateRequested = null;
        }
        catch { }

        try
        {
            _instanceMutex?.Dispose();
            _instanceMutex = null;
        }
        catch { }
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
