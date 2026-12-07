using System.IO.Pipes;
using System.Threading.Channels;
using ProdToy.Term;

namespace ProdToy.TermHost;

/// <summary>
/// The holder: owns the terminals, serves any number of viewers over one
/// named pipe (current Windows user only, no network), and ends by itself a
/// short time after its last terminal ended.
/// </summary>
sealed class HolderServer
{
    private readonly string _pipeName;
    private readonly string _version;
    private readonly PseudoConsoleApi _api;
    private readonly HolderLog _log;
    private readonly TimeSpan _idleGrace;
    private readonly object _gate = new();
    private readonly Dictionary<int, HeldTerminal> _terminals = new();
    private readonly List<Viewer> _viewers = new();
    private readonly CancellationTokenSource _stop = new();
    private int _nextId;
    private DateTime _idleSince = DateTime.UtcNow;

    public HolderServer(string pipeName, string version, PseudoConsoleApi api, HolderLog log, TimeSpan idleGrace)
    {
        _pipeName = pipeName;
        _version = version;
        _api = api;
        _log = log;
        _idleGrace = idleGrace;
    }

    public async Task RunAsync()
    {
        _log.Line($"holder {_version} started, pid {Environment.ProcessId}, console {_api.Source}");
        var accept = AcceptLoopAsync();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(500, _stop.Token).ConfigureAwait(false);
                bool idle;
                lock (_gate)
                {
                    bool anyRunning = _terminals.Values.Any(t => t.Running);
                    if (anyRunning) _idleSince = DateTime.UtcNow;
                    idle = !anyRunning && DateTime.UtcNow - _idleSince >= _idleGrace;
                }
                if (idle) break;
            }
        }
        catch (OperationCanceledException) { }

        _stop.Cancel();
        HeldTerminal[] left;
        lock (_gate) left = _terminals.Values.ToArray();
        foreach (var t in left) t.Dispose();
        _log.Line("holder ended");
        try { await accept.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (Exception ex)
            {
                _log.Line("pipe could not be opened: " + ex.GetType().Name);
                _stop.Cancel();
                return;
            }

            try
            {
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
            }
            catch
            {
                pipe.Dispose();
                if (_stop.IsCancellationRequested) return;
                continue;
            }

            var viewer = new Viewer(this, pipe);
            lock (_gate) _viewers.Add(viewer);
            _ = viewer.RunAsync(_stop.Token);
        }
    }

    private void ViewerGone(Viewer viewer)
    {
        lock (_gate) _viewers.Remove(viewer);
        HeldTerminal[] all;
        lock (_gate) all = _terminals.Values.ToArray();
        foreach (var t in all) t.Output -= viewer.OnOutput;
    }

    private HeldTerminal? Find(int id)
    {
        lock (_gate) return _terminals.GetValueOrDefault(id);
    }

    private (HeldTerminal Terminal, bool AlreadyRunning) StartTerminal(TermStart start)
    {
        HeldTerminal terminal;
        lock (_gate)
        {
            var running = _terminals.Values.FirstOrDefault(t => t.Running && t.Key == start.Key);
            if (running != null) return (running, true);

            // An ended terminal of the same key is replaced by the new run.
            foreach (var old in _terminals.Values.Where(t => !t.Running && t.Key == start.Key).ToArray())
            {
                _terminals.Remove(old.Id);
                old.Dispose();
            }

            terminal = new HeldTerminal(_api, ++_nextId, start.Key, start.Name, start.Group);
            terminal.Exited += OnExited;
            _terminals[terminal.Id] = terminal;
            _idleSince = DateTime.UtcNow;
        }

        try
        {
            terminal.Start(start.CommandLine, start.WorkingDirectory, start.Cols, start.Rows, start.Environment);
        }
        catch
        {
            lock (_gate) _terminals.Remove(terminal.Id);
            throw;
        }
        // Ids and pids only: a command line may hold a secret.
        _log.Line($"terminal {terminal.Id} started, pid {terminal.Pid}");
        return (terminal, false);
    }

    private void OnExited(HeldTerminal terminal)
    {
        _log.Line($"terminal {terminal.Id} ended, exit code {terminal.ExitCode?.ToString() ?? "unknown"}");
        Viewer[] viewers;
        lock (_gate)
        {
            viewers = _viewers.ToArray();
            _idleSince = DateTime.UtcNow;
        }
        var frame = TermProtocol.Frame(TermMsg.Exited, new TermExited(terminal.Id, terminal.ExitCode ?? -1));
        foreach (var v in viewers) v.Send(frame);
    }

    /// <summary>One connected viewer. Output goes through a queue so a viewer
    /// that stops reading can never stall a program; a viewer that falls too
    /// far behind is dropped (it can attach again and repaint from the tail).</summary>
    private sealed class Viewer
    {
        private const long MaxQueuedBytes = 32L * 1024 * 1024;
        private readonly HolderServer _server;
        private readonly NamedPipeServerStream _pipe;
        private readonly Channel<byte[]> _out = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        private long _queued;
        private bool _hello;

        public Viewer(HolderServer server, NamedPipeServerStream pipe)
        {
            _server = server;
            _pipe = pipe;
        }

        public void Send(byte[] frame)
        {
            if (Interlocked.Add(ref _queued, frame.Length) > MaxQueuedBytes)
            {
                _out.Writer.TryComplete();
                return;
            }
            _out.Writer.TryWrite(frame);
        }

        public void OnOutput(HeldTerminal terminal, byte[] data)
            => Send(TermProtocol.DataFrame(TermMsg.Output, terminal.Id, data));

        public async Task RunAsync(CancellationToken stop)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var writer = WriteLoopAsync(linked.Token);
            try
            {
                while (true)
                {
                    var frame = await TermProtocol.ReadFrameAsync(_pipe, linked.Token).ConfigureAwait(false);
                    if (frame == null) break;
                    Handle(frame.Value.Type, frame.Value.Payload);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                _server.ViewerGone(this);
                _out.Writer.TryComplete();
                linked.Cancel();
                try { await writer.ConfigureAwait(false); } catch { }
                try { _pipe.Dispose(); } catch { }
            }
        }

        private async Task WriteLoopAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var frame in _out.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    await _pipe.WriteAsync(frame, ct).ConfigureAwait(false);
                    Interlocked.Add(ref _queued, -frame.Length);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            // The queue ended (too far behind) or the pipe broke: drop the viewer.
            try { _pipe.Dispose(); } catch { }
        }

        private void Handle(TermMsg type, byte[] payload)
        {
            if (!_hello)
            {
                // The first frame must be a hello; anything else is not a viewer.
                if (type != TermMsg.Hello || TermProtocol.Read<TermHello>(payload) == null)
                {
                    _out.Writer.TryComplete();
                    return;
                }
                _hello = true;
                Send(TermProtocol.Frame(TermMsg.HelloOk, new TermHelloOk(TermProtocol.Version, _server._version, Environment.ProcessId)));
                return;
            }

            switch (type)
            {
                case TermMsg.Start:
                    if (TermProtocol.Read<TermStart>(payload) is { } start) Start(start);
                    break;

                case TermMsg.List:
                    if (TermProtocol.Read<TermRequest>(payload) is { } list)
                    {
                        List<TermInfo> infos;
                        lock (_server._gate) infos = _server._terminals.Values.OrderBy(t => t.Id).Select(t => t.Info()).ToList();
                        Send(TermProtocol.Frame(TermMsg.ListResult, new TermListResult(list.RequestId, infos)));
                    }
                    break;

                case TermMsg.Attach:
                    if (TermProtocol.Read<TermRequest>(payload) is { } attach) Attach(attach);
                    break;

                case TermMsg.Detach:
                    if (TermProtocol.Read<TermRequest>(payload) is { } detach && _server.Find(detach.Id) is { } detached)
                        detached.Output -= OnOutput;
                    break;

                case TermMsg.Resize:
                    if (TermProtocol.Read<TermResize>(payload) is { } resize)
                        _server.Find(resize.Id)?.Resize(resize.Cols, resize.Rows);
                    break;

                case TermMsg.Input:
                    if (TermProtocol.TryReadData(payload, out int inputId, out var data))
                        _server.Find(inputId)?.WriteFromPerson(data);
                    break;

                case TermMsg.WhoIs:
                    if (TermProtocol.Read<TermWhoIs>(payload) is { } who)
                    {
                        int found = 0;
                        if (!string.IsNullOrEmpty(who.Secret))
                        {
                            lock (_server._gate)
                                found = _server._terminals.Values.FirstOrDefault(t => t.Running
                                    && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                                        System.Text.Encoding.ASCII.GetBytes(t.Secret), System.Text.Encoding.ASCII.GetBytes(who.Secret)))?.Id ?? 0;
                        }
                        Send(TermProtocol.Frame(TermMsg.WhoIsResult, new TermWhoIsResult(who.RequestId, found)));
                    }
                    break;

                case TermMsg.Deliver:
                    if (TermProtocol.Read<TermDeliver>(payload) is { } deliver)
                    {
                        var target = _server.Find(deliver.Id);
                        if (target == null)
                        {
                            Send(TermProtocol.Frame(TermMsg.Delivered, new TermDelivered(deliver.RequestId, deliver.Id, false, "not-found")));
                            break;
                        }
                        // Off the read loop: the delivery pauses before its Enter.
                        _ = Task.Run(() =>
                        {
                            var (done, reason) = target.Deliver(deliver.Text ?? "", deliver.IdleSinceUtc);
                            Send(TermProtocol.Frame(TermMsg.Delivered, new TermDelivered(deliver.RequestId, deliver.Id, done, reason)));
                        });
                    }
                    break;

                case TermMsg.Tail:
                    if (TermProtocol.Read<TermRequest>(payload) is { } tailAsk)
                    {
                        var held = _server.Find(tailAsk.Id);
                        if (held == null)
                        {
                            Send(TermProtocol.Frame(TermMsg.Error, new TermError(tailAsk.RequestId, "No such terminal.")));
                            break;
                        }
                        held.WithTail(tail => Send(TermProtocol.Frame(TermMsg.TailResult,
                            new TermTailResult(tailAsk.RequestId, held.Id, Convert.ToBase64String(tail), held.Cols, held.Rows))));
                    }
                    break;

                case TermMsg.End:
                    if (TermProtocol.Read<TermRequest>(payload) is { } end)
                    {
                        _server.Find(end.Id)?.End();
                        Send(TermProtocol.Frame(TermMsg.Ended, new TermRequest(end.RequestId, end.Id)));
                    }
                    break;

                case TermMsg.EndAll:
                    if (TermProtocol.Read<TermRequest>(payload) is { } endAll)
                    {
                        HeldTerminal[] all;
                        lock (_server._gate) all = _server._terminals.Values.ToArray();
                        foreach (var t in all) t.End();
                        Send(TermProtocol.Frame(TermMsg.Ended, new TermRequest(endAll.RequestId)));
                    }
                    break;

                case TermMsg.Remove:
                    if (TermProtocol.Read<TermRequest>(payload) is { } remove)
                    {
                        HeldTerminal? gone = null;
                        lock (_server._gate)
                        {
                            if (_server._terminals.TryGetValue(remove.Id, out var t) && !t.Running)
                            {
                                _server._terminals.Remove(remove.Id);
                                gone = t;
                            }
                        }
                        gone?.Dispose();
                    }
                    break;

                // Anything else is from a newer viewer: skipped.
            }
        }

        private void Start(TermStart start)
        {
            if (string.IsNullOrWhiteSpace(start.Key) || string.IsNullOrWhiteSpace(start.CommandLine))
            {
                Send(TermProtocol.Frame(TermMsg.Error, new TermError(start.RequestId, "The start request has no key or no command.")));
                return;
            }
            try
            {
                var (terminal, already) = _server.StartTerminal(start);
                Send(TermProtocol.Frame(TermMsg.Started, new TermStarted(start.RequestId, terminal.Id, terminal.Pid, already)));
            }
            catch (Exception ex)
            {
                Send(TermProtocol.Frame(TermMsg.Error, new TermError(start.RequestId, ex.Message)));
            }
        }

        private void Attach(TermRequest attach)
        {
            var terminal = _server.Find(attach.Id);
            if (terminal == null)
            {
                Send(TermProtocol.Frame(TermMsg.Error, new TermError(attach.RequestId, "No such terminal.")));
                return;
            }
            terminal.WithTail(tail =>
            {
                terminal.Output -= OnOutput;
                Send(TermProtocol.Frame(TermMsg.Attached,
                    new TermAttached(attach.RequestId, terminal.Id, terminal.Cols, terminal.Rows, terminal.Running, terminal.ExitCode)));
                if (tail.Length > 0) Send(TermProtocol.DataFrame(TermMsg.Output, terminal.Id, tail));
                if (terminal.Running) terminal.Output += OnOutput;
            });
        }
    }
}

/// <summary>The holder's own small log: when it started and ended, and the id
/// and pid of each terminal. Never a command line and never terminal text.</summary>
sealed class HolderLog
{
    private readonly string? _path;
    private readonly object _gate = new();

    public HolderLog(string? path) => _path = path;

    public void Line(string text)
    {
        if (_path == null) return;
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                // Keep it small: start again past 256 KB.
                if (File.Exists(_path) && new FileInfo(_path).Length > 256 * 1024) File.Delete(_path);
                File.AppendAllText(_path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
