using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TagShelf.Core.Services;

namespace TagShelf.App.Shell;

/// <summary>
/// Keeps to one running TagShelf per data folder. Two instances on the same library would each run their own scans and
/// folder watchers and write to the same database, and their windows would show different pictures of one library. A
/// second launch therefore forwards its <see cref="LaunchCommand"/> over a local Named Pipe to the running instance and exits.
///
/// The Named Pipe listener starts immediately in <see cref="TryBecomePrimary"/> (before WinUI initializes) so burst
/// multi-file launches from classic Explorer registry verbs ("Edit with TagShelf" on N selected files) coalesce cleanly
/// with the primary process's own initial command instead of racing or dropping files.
/// </summary>
internal static class SingleInstanceGuard
{
    private const int PipeConnectTimeoutMs = 2000;
    private const int MultiFileCoalesceDelayMs = 250;

    private static Mutex? _instanceMutex;
    private static CancellationTokenSource? _listenerCts;
    private static string? _pipeName;

    private static readonly object StateLock = new();
    private static readonly List<string> PendingEditFiles = [];
    private static readonly Queue<LaunchCommand> BufferedNonEditCommands = new();
    private static Action<LaunchCommand>? _activationHandler;
    private static Timer? _coalesceTimer;

    /// <summary>
    /// True when this process is the one to run. False when another instance already owns this data folder: it has been
    /// asked to show its window (and optionally handle <paramref name="command"/>) and this process should exit.
    /// Never blocks startup because of an error here.
    /// </summary>
    public static bool TryBecomePrimary(LaunchCommand? command = null)
    {
        try
        {
            string dataDirectory = Path.GetFullPath(AppPaths.GetDataDirectory())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dataDirectory.ToUpperInvariant())), 0, 8);

            _pipeName = $"TagShelf.Activate.{key}";
            _instanceMutex = new Mutex(initiallyOwned: false, $@"Local\TagShelf.Instance.{key}", out bool isFirst);

            if (isFirst)
            {
                // Seed any cold-launch --edit file(s) into the coalesce buffer and start accepting pipe connections
                // immediately so sibling Explorer processes don't race against WinUI startup.
                if (command is { Kind: LaunchCommandKind.EditFiles, FilePaths: { Count: > 0 } initialFiles })
                {
                    lock (StateLock)
                    {
                        PendingEditFiles.AddRange(initialFiles);
                    }
                }
                StartPipeListenerIfNeeded();
                return true;
            }

            // This process was just started by the user, so it may hand the right to take the foreground to the other one.
            AllowSetForegroundWindow(-1);
            TrySendCommandToPrimary(_pipeName, command ?? LaunchCommand.None);
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static void TrySendCommandToPrimary(string pipeName, LaunchCommand command)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.None);
            client.Connect(PipeConnectTimeoutMs);

            byte[] payload = Encoding.UTF8.GetBytes(LaunchCommandParser.Serialize(command));
            client.Write(payload, 0, payload.Length);
            client.Flush();
        }
        catch
        {
            // Primary may still be starting or closing; don't crash the secondary process.
        }
    }

    public static void SeedInitialEditFiles(IReadOnlyList<string> filePaths)
    {
        if (filePaths is null || filePaths.Count == 0) return;
        lock (StateLock)
        {
            PendingEditFiles.AddRange(filePaths);
        }
    }

    /// <summary>
    /// Attaches the UI activation handler, drains any commands buffered during startup, and starts the
    /// coalesce timer if cold-launch <see cref="LaunchCommandKind.EditFiles"/> paths are waiting to merge with
    /// any sibling Explorer processes.
    /// </summary>
    public static void ListenForActivation(Action<LaunchCommand> onActivateRequested)
    {
        List<LaunchCommand>? bufferedToDispatch = null;
        bool hasPendingEditFiles;

        lock (StateLock)
        {
            _activationHandler = onActivateRequested;
            if (BufferedNonEditCommands.Count > 0)
            {
                bufferedToDispatch = new List<LaunchCommand>(BufferedNonEditCommands);
                BufferedNonEditCommands.Clear();
            }
            hasPendingEditFiles = PendingEditFiles.Count > 0;
            if (hasPendingEditFiles)
            {
                ArmCoalesceTimerLocked();
            }
        }

        StartPipeListenerIfNeeded();

        if (bufferedToDispatch is not null)
        {
            foreach (var cmd in bufferedToDispatch)
            {
                onActivateRequested(cmd);
            }
        }
    }

    private static void StartPipeListenerIfNeeded()
    {
        if (string.IsNullOrEmpty(_pipeName) || _listenerCts is not null) return;

        string pipeName = _pipeName;
        var cts = new CancellationTokenSource();
        _listenerCts = cts;

        _ = Task.Run(() => PipeAcceptLoopAsync(pipeName, cts.Token));
    }

    private static async Task PipeAcceptLoopAsync(string pipeName, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                // Read on a separate task so the loop immediately opens another pipe instance for burst launches.
                var connectedServer = server;
                server = null;
                _ = Task.Run(() => HandleClientConnectionAsync(connectedServer, cancellationToken));
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                try
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private static async Task HandleClientConnectionAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        try
        {
            using (server)
            using (var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true))
            {
                string json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                var command = LaunchCommandParser.Deserialize(json);
                DispatchCommand(command);
            }
        }
        catch
        {
            // Ignore malformed or aborted pipe connections.
        }
    }

    private static void DispatchCommand(LaunchCommand command)
    {
        Action<LaunchCommand>? handlerToInvoke = null;

        lock (StateLock)
        {
            if (command.Kind == LaunchCommandKind.EditFiles && command.FilePaths is { Count: > 0 } files)
            {
                PendingEditFiles.AddRange(files);
                if (_activationHandler is not null)
                {
                    ArmCoalesceTimerLocked();
                }
                return;
            }

            if (_activationHandler is not null)
            {
                handlerToInvoke = _activationHandler;
            }
            else
            {
                BufferedNonEditCommands.Enqueue(command);
            }
        }

        handlerToInvoke?.Invoke(command);
    }

    private static void ArmCoalesceTimerLocked()
    {
        _coalesceTimer?.Dispose();
        _coalesceTimer = new Timer(_ => FlushCoalescedEditFiles(), null, MultiFileCoalesceDelayMs, Timeout.Infinite);
    }

    private static void FlushCoalescedEditFiles()
    {
        List<string> batch;
        Action<LaunchCommand>? handler;
        lock (StateLock)
        {
            if (PendingEditFiles.Count == 0 || _activationHandler is null) return;
            batch = LaunchCommandParser.DeduplicatePaths(PendingEditFiles);
            PendingEditFiles.Clear();
            _coalesceTimer?.Dispose();
            _coalesceTimer = null;
            handler = _activationHandler;
        }

        if (batch.Count > 0)
        {
            handler(new LaunchCommand(LaunchCommandKind.EditFiles, FilePaths: batch));
        }
    }

    /// <summary>
    /// Releases the single-instance mutex and Named Pipe listener before exiting for an in-place update,
    /// so the relaunched process can immediately become primary.
    /// </summary>
    public static void Release()
    {
        lock (StateLock)
        {
            _coalesceTimer?.Dispose();
            _coalesceTimer = null;
            PendingEditFiles.Clear();
            BufferedNonEditCommands.Clear();
            _activationHandler = null;
        }

        try
        {
            _listenerCts?.Cancel();
            _listenerCts?.Dispose();
            _listenerCts = null;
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
