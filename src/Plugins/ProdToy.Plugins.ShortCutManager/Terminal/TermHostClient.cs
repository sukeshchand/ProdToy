using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using ProdToy.Term;

namespace ProdToy.Plugins.ShortCutManager.Terminal;

/// <summary>
/// The viewer's side of the terminal holder: one connection, shared by every
/// open launcher window. Requests are answered by request id; output and exit
/// events arrive on a background thread (callers marshal to the UI thread).
/// </summary>
sealed class TermHostClient : IDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<(TermMsg Type, byte[] Payload)>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private int _nextRequest;

    /// <summary>What the holder said about itself in the hello.</summary>
    public TermHelloOk Holder { get; private set; } = new(0, "", 0);

    public bool Connected { get; private set; }

    /// <summary>Output of an attached terminal (terminal id, bytes).</summary>
    public event Action<int, byte[]>? OutputReceived;

    /// <summary>A terminal's program ended (terminal id, exit code).</summary>
    public event Action<int, int>? Exited;

    /// <summary>The holder went away (ended, crashed): every terminal is gone.</summary>
    public event Action? Disconnected;

    private TermHostClient(NamedPipeClientStream pipe) => _pipe = pipe;

    public static string DefaultPipeName()
        => TermProtocol.PipeNameFor(WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName);

    /// <summary>Connects to a running holder. Null = none answers on that pipe.</summary>
    public static async Task<TermHostClient?> TryConnectAsync(string pipeName, int timeoutMs, CancellationToken ct = default)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            pipe.Dispose();
            return null;
        }

        var client = new TermHostClient(pipe);
        try
        {
            await client.WriteAsync(TermProtocol.Frame(TermMsg.Hello, new TermHello(TermProtocol.Version, "launcher"))).ConfigureAwait(false);
            using var hello = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hello.CancelAfter(5000);
            var first = await TermProtocol.ReadFrameAsync(pipe, hello.Token).ConfigureAwait(false);
            if (first is not { Type: TermMsg.HelloOk } || TermProtocol.Read<TermHelloOk>(first.Value.Payload) is not { } ok)
            {
                client.Dispose();
                return null;
            }
            client.Holder = ok;
            client.Connected = true;
            _ = Task.Run(client.ReadLoopAsync);
            return client;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            client.Dispose();
            return null;
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var frame = await TermProtocol.ReadFrameAsync(_pipe, _stop.Token).ConfigureAwait(false);
                if (frame == null) break;
                var (type, payload) = frame.Value;
                switch (type)
                {
                    case TermMsg.Output:
                        RaiseOutput(payload);
                        break;
                    case TermMsg.Exited:
                        if (TermProtocol.Read<TermExited>(payload) is { } exited)
                            Exited?.Invoke(exited.Id, exited.ExitCode);
                        break;
                    default:
                        // An answer: every answer type starts with the request id.
                        if (TermProtocol.Read<TermRequest>(payload) is { } answer
                            && _pending.TryRemove(answer.RequestId, out var waiting))
                            waiting.TrySetResult((type, payload));
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }

        Connected = false;
        foreach (var pair in _pending)
            if (_pending.TryRemove(pair.Key, out var waiting)) waiting.TrySetCanceled();
        Disconnected?.Invoke();
    }

    private void RaiseOutput(byte[] payload)
    {
        if (TermProtocol.TryReadData(payload, out int id, out var data))
            OutputReceived?.Invoke(id, data.ToArray());
    }

    private async Task WriteAsync(byte[] frame)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _pipe.WriteAsync(frame).ConfigureAwait(false);
            await _pipe.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<(TermMsg Type, byte[] Payload)> AskAsync(Func<int, byte[]> frameFor, int timeoutMs = 15000)
    {
        int requestId = Interlocked.Increment(ref _nextRequest);
        var waiting = new TaskCompletionSource<(TermMsg, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = waiting;
        try
        {
            await WriteAsync(frameFor(requestId)).ConfigureAwait(false);
            return await waiting.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException or TaskCanceledException)
        {
            throw new TermHostException(ex is TimeoutException ? "The terminal holder did not answer." : "The terminal holder is not reachable.");
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    private static T Expect<T>((TermMsg Type, byte[] Payload) answer, TermMsg wanted) where T : class
    {
        if (answer.Type == TermMsg.Error)
            throw new TermHostException(TermProtocol.Read<TermError>(answer.Payload)?.Message ?? "The terminal holder refused the request.");
        if (answer.Type != wanted || TermProtocol.Read<T>(answer.Payload) is not { } body)
            throw new TermHostException("The terminal holder gave an answer this version does not understand.");
        return body;
    }

    public async Task<TermStarted> StartAsync(string key, string name, string commandLine, string workingDirectory, int cols, int rows,
        Dictionary<string, string>? environment, string? group)
        => Expect<TermStarted>(await AskAsync(id => TermProtocol.Frame(TermMsg.Start,
            new TermStart(id, key, name, commandLine, workingDirectory, cols, rows, environment, group))).ConfigureAwait(false), TermMsg.Started);

    public async Task<List<TermInfo>> ListAsync()
        => Expect<TermListResult>(await AskAsync(id => TermProtocol.Frame(TermMsg.List, new TermRequest(id))).ConfigureAwait(false), TermMsg.ListResult).Terminals;

    /// <summary>From now on this connection gets the terminal's output: first
    /// the kept tail (to repaint), then everything new.</summary>
    public async Task<TermAttached> AttachAsync(int terminalId)
        => Expect<TermAttached>(await AskAsync(id => TermProtocol.Frame(TermMsg.Attach, new TermRequest(id, terminalId))).ConfigureAwait(false), TermMsg.Attached);

    public Task DetachAsync(int terminalId) => SendQuietAsync(TermProtocol.Frame(TermMsg.Detach, new TermRequest(0, terminalId)));

    public Task ResizeAsync(int terminalId, int cols, int rows) => SendQuietAsync(TermProtocol.Frame(TermMsg.Resize, new TermResize(terminalId, cols, rows)));

    public Task InputAsync(int terminalId, ReadOnlySpan<byte> data) => SendQuietAsync(TermProtocol.DataFrame(TermMsg.Input, terminalId, data));

    /// <summary>Ends the program and its whole process tree.</summary>
    public async Task EndAsync(int terminalId)
        => Expect<TermRequest>(await AskAsync(id => TermProtocol.Frame(TermMsg.End, new TermRequest(id, terminalId))).ConfigureAwait(false), TermMsg.Ended);

    public async Task EndAllAsync()
        => Expect<TermRequest>(await AskAsync(id => TermProtocol.Frame(TermMsg.EndAll, new TermRequest(id))).ConfigureAwait(false), TermMsg.Ended);

    /// <summary>The terminal that holds this secret (0 = none). An older holder
    /// does not know the question: then nobody is found.</summary>
    public async Task<int> WhoIsAsync(string secret)
    {
        try
        {
            return Expect<TermWhoIsResult>(await AskAsync(id => TermProtocol.Frame(TermMsg.WhoIs, new TermWhoIs(id, secret)), 3000).ConfigureAwait(false),
                TermMsg.WhoIsResult).Id;
        }
        catch (TermHostException) { return 0; }
    }

    /// <summary>A marked message into a terminal (one paste, then Enter) - only
    /// when no person typed into it after <paramref name="idleSinceUtc"/>.</summary>
    public async Task<TermDelivered> DeliverAsync(int terminalId, string text, DateTime idleSinceUtc)
        => Expect<TermDelivered>(await AskAsync(id => TermProtocol.Frame(TermMsg.Deliver, new TermDeliver(id, terminalId, text, idleSinceUtc))).ConfigureAwait(false),
            TermMsg.Delivered);

    /// <summary>The kept output of a terminal (raw bytes) and its size.</summary>
    public async Task<(byte[] Data, int Cols, int Rows)> TailAsync(int terminalId)
    {
        var r = Expect<TermTailResult>(await AskAsync(id => TermProtocol.Frame(TermMsg.Tail, new TermRequest(id, terminalId))).ConfigureAwait(false), TermMsg.TailResult);
        return (Convert.FromBase64String(r.Data), r.Cols, r.Rows);
    }

    /// <summary>Forgets an ended terminal (its tail and exit code).</summary>
    public Task RemoveAsync(int terminalId) => SendQuietAsync(TermProtocol.Frame(TermMsg.Remove, new TermRequest(0, terminalId)));

    private async Task SendQuietAsync(byte[] frame)
    {
        if (!Connected) return;
        try { await WriteAsync(frame).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        Connected = false;
        _stop.Cancel();
        try { _pipe.Dispose(); } catch { }
    }
}

/// <summary>A failure a person can read: shown on the row or in the tab.</summary>
sealed class TermHostException : Exception
{
    public TermHostException(string message) : base(message) { }
}

/// <summary>
/// Finds, copies and starts the holder. The holder never runs from the
/// plugin's own files: each version is copied once to its own folder under the
/// app root and started there, so an update that replaces the plugin's files
/// never meets a locked file, and a running older holder keeps working.
/// </summary>
static class TermHostLauncher
{
    public const string ExeName = "ProdToyTermHost.exe";

    /// <summary>The files a holder folder needs. The two console files are
    /// optional at run time (Windows' own pseudo console is the fallback).</summary>
    private static readonly string[] Files =
    {
        ExeName, "ProdToyTermHost.dll", "ProdToyTermHost.runtimeconfig.json", "ProdToyTermHost.deps.json", "conpty.dll", "OpenConsole.exe",
    };

    /// <summary>Where the plugin ships the holder (the first folder that has it).</summary>
    public static string? FindShipped(string appRoot)
    {
        string[] candidates =
        {
            Path.Combine(appRoot, "plugins", "bin", "ProdToy.Plugin.ShortCutManager", "termhost"),
            Path.Combine(AppContext.BaseDirectory, "termhost"),
        };
        return candidates.FirstOrDefault(c => File.Exists(Path.Combine(c, ExeName)));
    }

    public static string VersionOf(string folder)
    {
        try
        {
            string v = FileVersionInfo.GetVersionInfo(Path.Combine(folder, ExeName)).ProductVersion ?? "";
            v = v.Split('+')[0].Trim();
            return v.Length > 0 && v.All(c => char.IsLetterOrDigit(c) || c is '.' or '-') ? v : "0";
        }
        catch { return "0"; }
    }

    /// <summary>The folder the holder of this version runs from, made on first use.</summary>
    public static string EnsureRunFolder(string shippedFolder, string runRoot)
    {
        string target = Path.Combine(runRoot, VersionOf(shippedFolder));
        Directory.CreateDirectory(target);
        foreach (string name in Files)
        {
            string from = Path.Combine(shippedFolder, name);
            string to = Path.Combine(target, name);
            if (!File.Exists(from)) continue;
            try
            {
                if (!File.Exists(to) || new FileInfo(to).Length != new FileInfo(from).Length
                    || File.GetLastWriteTimeUtc(to) != File.GetLastWriteTimeUtc(from))
                    File.Copy(from, to, overwrite: true);
            }
            catch (IOException)
            {
                // In use by a running holder of the same version: it is the same file.
            }
            catch (UnauthorizedAccessException) { }
        }
        return target;
    }

    /// <summary>Removes run folders of other versions that nothing runs from
    /// (a folder whose exe is in use cannot be deleted and simply stays).</summary>
    public static void CleanOldRunFolders(string runRoot, string keepVersion)
    {
        try
        {
            if (!Directory.Exists(runRoot)) return;
            foreach (string dir in Directory.GetDirectories(runRoot))
            {
                if (string.Equals(Path.GetFileName(dir), keepVersion, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    string exe = Path.Combine(dir, ExeName);
                    if (File.Exists(exe)) File.Delete(exe);   // fails while it runs
                    Directory.Delete(dir, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch { }
    }

    /// <summary>Starts the holder detached: no inherited handles, no window, not
    /// a child the app would take down with it.</summary>
    public static void Start(string runFolder, string? pipeName, string? logFile, double? graceSeconds = null)
    {
        var args = new List<string>();
        if (pipeName != null) { args.Add("--pipe"); args.Add(pipeName); }
        if (logFile != null) { args.Add("--log"); args.Add(logFile); }
        if (graceSeconds != null) { args.Add("--grace"); args.Add(graceSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)); }

        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(runFolder, ExeName),
            WorkingDirectory = runFolder,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        psi.Arguments = string.Join(" ", args.Select(Quote));
        using var _ = Process.Start(psi);
    }

    private static string Quote(string arg)
        => arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"') ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";

    /// <summary>Connects to the user's holder, starting it first when none runs.</summary>
    public static async Task<TermHostClient> ConnectOrStartAsync(string appRoot, string? pipeName = null, string? logFile = null,
        double? graceSeconds = null, CancellationToken ct = default)
    {
        string pipe = pipeName ?? TermHostClient.DefaultPipeName();
        var client = await TermHostClient.TryConnectAsync(pipe, 300, ct).ConfigureAwait(false);
        if (client != null) return client;

        string shipped = FindShipped(appRoot)
            ?? throw new TermHostException("The terminal holder is not installed with this plugin.");
        string runRoot = Path.Combine(appRoot, "termhost");
        string runFolder = EnsureRunFolder(shipped, runRoot);
        Start(runFolder, pipeName, logFile, graceSeconds);

        for (int i = 0; i < 40; i++)
        {
            client = await TermHostClient.TryConnectAsync(pipe, 250, ct).ConfigureAwait(false);
            if (client != null)
            {
                CleanOldRunFolders(runRoot, Path.GetFileName(runFolder));
                return client;
            }
        }
        throw new TermHostException("The terminal holder did not start.");
    }
}
