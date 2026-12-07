using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using ProdToy.Plugins.ShortCutManager.Terminal;
using ProdToy.Term;
using Xunit;

namespace ProdToy.Tests.ShortCut;

/// <summary>
/// The terminal holder, driven without a window: a real holder process is
/// started on its own pipe, real programs run behind real pseudo consoles.
/// </summary>
[Collection("TermHost")]
public sealed class TermHostTests : IAsyncLifetime
{
    private readonly string _pipe = "ProdToy.TermHost.test." + Guid.NewGuid().ToString("N");
    private readonly List<TermHostClient> _clients = new();
    private readonly ConcurrentDictionary<int, StringBuilder> _output = new();
    private readonly ConcurrentDictionary<int, int> _exited = new();
    private string _holderFolder = "";

    public Task InitializeAsync()
    {
        _holderFolder = Path.Combine(AppContext.BaseDirectory, "termhost");
        Assert.True(File.Exists(Path.Combine(_holderFolder, TermHostLauncher.ExeName)), "the holder is not in the test output");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        try
        {
            var last = await TermHostClient.TryConnectAsync(_pipe, 200);
            if (last != null)
            {
                try { await last.EndAllAsync(); } catch (TermHostException) { }
                last.Dispose();
            }
        }
        catch { }
        foreach (var c in _clients) c.Dispose();
    }

    private async Task<TermHostClient> ConnectAsync(double grace = 2)
    {
        var client = await TermHostClient.TryConnectAsync(_pipe, 200);
        if (client == null)
        {
            TermHostLauncher.Start(_holderFolder, _pipe, null, grace);
            for (int i = 0; i < 60 && client == null; i++) client = await TermHostClient.TryConnectAsync(_pipe, 250);
        }
        Assert.NotNull(client);
        client!.OutputReceived += (id, data) =>
        {
            var sb = _output.GetOrAdd(id, _ => new StringBuilder());
            lock (sb) sb.Append(Encoding.UTF8.GetString(data));
        };
        client.Exited += (id, code) => _exited[id] = code;
        _clients.Add(client);
        return client;
    }

    private static Dictionary<string, string> Env(params (string Name, string Value)[] extra)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            env[(string)e.Key] = (string?)e.Value ?? "";
        foreach (var (name, value) in extra) env[name] = value;
        return env;
    }

    private Task<TermStarted> StartCmdAsync(TermHostClient client, string key, string? commandLine = null, string? cwd = null,
        Dictionary<string, string>? env = null)
        => client.StartAsync(key, key, commandLine ?? "cmd.exe /d /q /k prompt $G", cwd ?? Path.GetTempPath(), 100, 30, env ?? Env(), "test");

    private string Text(int id)
    {
        if (!_output.TryGetValue(id, out var sb)) return "";
        lock (sb) return sb.ToString();
    }

    private async Task WaitForAsync(int id, string text, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (Text(id).Contains(text, StringComparison.Ordinal)) return;
            await Task.Delay(50);
        }
        Assert.Fail($"'{text}' never arrived from terminal {id}. Got {Text(id).Length} characters.");
    }

    private static Task TypeAsync(TermHostClient client, int id, string line)
        => client.InputAsync(id, Encoding.UTF8.GetBytes(line + "\r"));

    private static async Task WaitUntilAsync(Func<bool> done, int seconds, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (done()) return;
            await Task.Delay(100);
        }
        Assert.Fail(what);
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    [Fact]
    public async Task ALineTyped_IsAnswered()
    {
        var client = await ConnectAsync();
        var started = await StartCmdAsync(client, "calc");
        Assert.False(started.AlreadyRunning);
        Assert.True(started.Pid > 0);
        var attached = await client.AttachAsync(started.Id);
        Assert.True(attached.Running);

        await TypeAsync(client, started.Id, "set /a 6*7");
        await WaitForAsync(started.Id, "42");
    }

    [Fact]
    public async Task TheSameKey_IsNotStartedTwice()
    {
        var client = await ConnectAsync();
        var first = await StartCmdAsync(client, "once");
        var second = await StartCmdAsync(client, "once");
        Assert.True(second.AlreadyRunning);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Pid, second.Pid);
        Assert.Single(await client.ListAsync());
    }

    [Fact]
    public async Task Resize_ReachesTheProgram()
    {
        var client = await ConnectAsync();
        var started = await StartCmdAsync(client, "size");
        await client.AttachAsync(started.Id);
        await client.ResizeAsync(started.Id, 137, 41);
        await WaitUntilAsync(() => client.ListAsync().GetAwaiter().GetResult().Single().Cols == 137, 10, "the holder never took the new size");

        // "mode con" prints the console's own idea of its size.
        await TypeAsync(client, started.Id, "mode con");
        await WaitForAsync(started.Id, "137");
        Assert.Equal(41, (await client.ListAsync()).Single().Rows);
    }

    [Fact]
    public async Task End_TakesTheWholeTree()
    {
        var client = await ConnectAsync();
        var before = Process.GetProcessesByName("PING").Select(p => p.Id).ToHashSet();
        var started = await StartCmdAsync(client, "tree", "cmd.exe /d /c ping -n 600 127.0.0.1");
        await client.AttachAsync(started.Id);

        int child = 0;
        await WaitUntilAsync(() =>
        {
            child = Process.GetProcessesByName("PING").Select(p => p.Id).FirstOrDefault(id => !before.Contains(id));
            return child != 0;
        }, 15, "the child process never started");

        await client.EndAsync(started.Id);
        await WaitUntilAsync(() => !Alive(started.Pid) && !Alive(child), 15, "the tree is still alive after End");
        await WaitUntilAsync(() => _exited.ContainsKey(started.Id), 15, "no exit message arrived");
        Assert.False((await client.ListAsync()).Single().Running);
    }

    [Fact]
    public async Task AProgramThatEndsByItself_ReportsItsExitCode()
    {
        var client = await ConnectAsync();
        var started = await StartCmdAsync(client, "exit", "cmd.exe /d /c exit 7");
        await WaitUntilAsync(() => _exited.ContainsKey(started.Id), 15, "no exit message arrived");
        Assert.Equal(7, _exited[started.Id]);
        var info = (await client.ListAsync()).Single();
        Assert.False(info.Running);
        Assert.Equal(7, info.ExitCode);
    }

    [Fact]
    public async Task AViewerLeavesAndComesBack_AndRepaintsFromTheTail()
    {
        var first = await ConnectAsync(grace: 5);
        var started = await StartCmdAsync(first, "stay");
        await first.AttachAsync(started.Id);
        await TypeAsync(first, started.Id, "set /a 6*7");
        await WaitForAsync(started.Id, "42");

        first.Dispose();
        _output.Clear();
        await Task.Delay(300);

        var second = await ConnectAsync();
        var info = Assert.Single(await second.ListAsync());
        Assert.True(info.Running);
        Assert.Equal(started.Pid, info.Pid);
        Assert.Equal("stay", info.Key);

        var attached = await second.AttachAsync(info.Id);
        Assert.True(attached.Running);
        await WaitForAsync(info.Id, "42");            // the kept tail

        await TypeAsync(second, info.Id, "set /a 5*5");
        await WaitForAsync(info.Id, "25");            // and it is live again
    }

    [Fact]
    public async Task TwoTerminals_KeepTheirOutputApart()
    {
        var client = await ConnectAsync();
        var a = await StartCmdAsync(client, "a");
        var b = await StartCmdAsync(client, "b");
        Assert.NotEqual(a.Id, b.Id);
        await client.AttachAsync(a.Id);
        await client.AttachAsync(b.Id);

        await TypeAsync(client, a.Id, "set /a 1111*3");
        await TypeAsync(client, b.Id, "set /a 2222*4");
        await WaitForAsync(a.Id, "3333");
        await WaitForAsync(b.Id, "8888");
        Assert.DoesNotContain("8888", Text(a.Id));
        Assert.DoesNotContain("3333", Text(b.Id));
        Assert.Equal(2, (await client.ListAsync()).Count(t => t.Running));
    }

    [Fact]
    public async Task TheHolder_EndsAfterItsLastTerminal()
    {
        var client = await ConnectAsync(grace: 1);
        int holderPid = client.Holder.Pid;
        Assert.True(Alive(holderPid));
        var started = await StartCmdAsync(client, "last");
        await Task.Delay(1500);
        Assert.True(Alive(holderPid), "the holder left while a terminal still ran");

        bool gone = false;
        client.Disconnected += () => gone = true;
        await client.EndAsync(started.Id);
        await WaitUntilAsync(() => !Alive(holderPid), 15, "the holder is still running after its last terminal ended");
        await WaitUntilAsync(() => gone, 5, "the viewer was not told the holder left");
        Assert.False(client.Connected);
    }

    [Fact]
    public async Task FolderAndEnvironment_AreTheOnesAsked()
    {
        string dir = Directory.CreateTempSubdirectory("pt term ").FullName;
        try
        {
            var client = await ConnectAsync();
            var started = await StartCmdAsync(client, "env", cwd: dir, env: Env(("PT_TERM_TEST", "zebra-crossing")));
            await client.AttachAsync(started.Id);
            await TypeAsync(client, started.Id, "echo [%PT_TERM_TEST%]");
            await WaitForAsync(started.Id, "[zebra-crossing]");
            await TypeAsync(client, started.Id, "cd");
            await WaitForAsync(started.Id, Path.GetFileName(dir));
            await client.EndAsync(started.Id);
            await WaitUntilAsync(() => _exited.ContainsKey(started.Id), 15, "no exit message arrived");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task AScriptInAFolderWithSpaces_Runs()
    {
        string dir = Directory.CreateTempSubdirectory("pt term ").FullName;
        string script = Path.Combine(dir, "run it (1).cmd");
        File.WriteAllText(script, "@echo off\r\nset /a X=3*9\r\necho [%X%]\r\nexit /b 5\r\n");
        try
        {
            var client = await ConnectAsync();
            var started = await StartCmdAsync(client, "script", TermProtocol.CmdScriptCommandLine(script));
            await client.AttachAsync(started.Id);
            await WaitUntilAsync(() => _exited.ContainsKey(started.Id), 20, "the script never ended");
            Assert.Equal(5, _exited[started.Id]);
            // It may have ended before the attach: the tail still has its output.
            await client.AttachAsync(started.Id);
            await WaitForAsync(started.Id, "[27]");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task AnUnknownFrame_IsSkipped_AndAStrangerIsDropped()
    {
        await ConnectAsync();   // makes sure the holder runs

        using (var pipe = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await pipe.ConnectAsync(3000);
            await pipe.WriteAsync(TermProtocol.Frame(TermMsg.Hello, new TermHello(99, "newer")));
            Assert.Equal(TermMsg.HelloOk, (await TermProtocol.ReadFrameAsync(pipe, default))!.Value.Type);
            await pipe.WriteAsync(TermProtocol.RawFrame((TermMsg)200, new byte[] { 1, 2, 3 }));
            await pipe.WriteAsync(TermProtocol.Frame(TermMsg.List, new TermRequest(77)));
            var answer = await TermProtocol.ReadFrameAsync(pipe, default);
            Assert.Equal(TermMsg.ListResult, answer!.Value.Type);
            Assert.Equal(77, TermProtocol.Read<TermListResult>(answer.Value.Payload)!.RequestId);
        }

        using (var pipe = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await pipe.ConnectAsync(3000);
            // No hello: not a viewer. The holder closes the pipe without an answer.
            await pipe.WriteAsync(TermProtocol.Frame(TermMsg.List, new TermRequest(1)));
            using var wait = new CancellationTokenSource(5000);
            Assert.Null(await TermProtocol.ReadFrameAsync(pipe, wait.Token));
        }
    }

    [Fact]
    public async Task AProgramThatCannotStart_GivesAReadableError()
    {
        var client = await ConnectAsync();
        var ex = await Assert.ThrowsAsync<TermHostException>(() =>
            StartCmdAsync(client, "missing", "this-program-does-not-exist-1f3a.exe --x"));
        Assert.Contains("could not be started", ex.Message);
        Assert.Empty(await client.ListAsync());
    }
}

/// <summary>Protocol and launcher pieces that need no process.</summary>
public sealed class TermProtocolTests
{
    [Fact]
    public async Task AFrame_RoundTrips()
    {
        using var ms = new MemoryStream();
        ms.Write(TermProtocol.Frame(TermMsg.Resize, new TermResize(3, 120, 40)));
        ms.Write(TermProtocol.DataFrame(TermMsg.Output, 9, new byte[] { 27, 91, 49, 109 }));
        ms.Position = 0;

        var first = await TermProtocol.ReadFrameAsync(ms, default);
        Assert.Equal(TermMsg.Resize, first!.Value.Type);
        Assert.Equal(new TermResize(3, 120, 40), TermProtocol.Read<TermResize>(first.Value.Payload));

        var second = await TermProtocol.ReadFrameAsync(ms, default);
        Assert.Equal(TermMsg.Output, second!.Value.Type);
        var (id, data) = SplitData(second.Value.Payload);
        Assert.Equal(9, id);
        Assert.Equal(new byte[] { 27, 91, 49, 109 }, data);

        Assert.Null(await TermProtocol.ReadFrameAsync(ms, default));   // the end of the stream
    }

    private static (int Id, byte[] Data) SplitData(byte[] payload)
    {
        Assert.True(TermProtocol.TryReadData(payload, out int id, out var data));
        return (id, data.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(TermProtocol.MaxFrame + 1)]
    public async Task AFrameWithAnImpossibleLength_IsRefused(int length)
    {
        var head = new byte[5];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(head, length);
        using var ms = new MemoryStream(head);
        Assert.Null(await TermProtocol.ReadFrameAsync(ms, default));
    }

    [Fact]
    public void BrokenJson_ReadsAsNothing_AndUnknownPropertiesAreIgnored()
    {
        Assert.Null(TermProtocol.Read<TermResize>("{not json"u8));
        var read = TermProtocol.Read<TermResize>("""{"id":4,"cols":80,"rows":24,"somethingNewer":true}"""u8);
        Assert.Equal(new TermResize(4, 80, 24), read);
    }

    [Fact]
    public void ADataFrameTooShortForAnId_IsRefused()
        => Assert.False(TermProtocol.TryReadData(new byte[] { 1, 2 }, out _, out _));

    [Fact]
    public void TheScriptCommandLine_QuotesThePath()
    {
        Assert.Equal("cmd.exe /d /s /c \"\"C:\\a b\\run (1).cmd\"\"", TermProtocol.CmdScriptCommandLine(@"C:\a b\run (1).cmd"));
        Assert.Equal("powershell.exe -NoLogo -ExecutionPolicy Bypass -File \"C:\\a b\\run.ps1\"", TermProtocol.PowerShellScriptCommandLine(@"C:\a b\run.ps1"));
    }

    [Fact]
    public void TheEnvironmentBlock_IsSortedAndDoubleEnded()
    {
        string block = TermProtocol.EnvironmentBlock(new Dictionary<string, string> { ["b"] = "2", ["A"] = "1", [""] = "x" });
        Assert.Equal("A=1\0b=2\0\0", block);
    }

    [Fact]
    public void ThePipeName_HoldsTheUser()
        => Assert.Equal("ProdToy.TermHost.S-1-5-21-1", TermProtocol.PipeNameFor("S-1-5-21-1"));

    [Fact]
    public void TheRunFolder_IsPerVersion_AndOldOnesAreCleaned()
    {
        string root = Directory.CreateTempSubdirectory("pt-run-").FullName;
        try
        {
            string shipped = Path.Combine(AppContext.BaseDirectory, "termhost");
            string version = TermHostLauncher.VersionOf(shipped);
            Assert.Matches(@"^\d+\.\d+\.\d+", version);

            string old = Path.Combine(root, "0.0.1");
            Directory.CreateDirectory(old);
            File.WriteAllText(Path.Combine(old, TermHostLauncher.ExeName), "old");

            string run = TermHostLauncher.EnsureRunFolder(shipped, root);
            Assert.Equal(Path.Combine(root, version), run);
            Assert.True(File.Exists(Path.Combine(run, TermHostLauncher.ExeName)));
            Assert.True(File.Exists(Path.Combine(run, "ProdToyTermHost.dll")));
            Assert.True(File.Exists(Path.Combine(run, "ProdToyTermHost.runtimeconfig.json")));

            // A second call changes nothing (the same files are not copied again).
            var stamp = File.GetLastWriteTimeUtc(Path.Combine(run, TermHostLauncher.ExeName));
            TermHostLauncher.EnsureRunFolder(shipped, root);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(run, TermHostLauncher.ExeName)));

            TermHostLauncher.CleanOldRunFolders(root, version);
            Assert.False(Directory.Exists(old));
            Assert.True(Directory.Exists(run));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
