using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProdToy.Plugins.ShortCutManager;
using ProdToy.Plugins.ShortCutManager.Terminal;
using ProdToy.Sdk;
using ProdToy.Term;
using Xunit;
using Shortcut = ProdToy.Plugins.ShortCutManager.Shortcut;

namespace ProdToy.Tests.ShortCut;

/// <summary>
/// The holder as a real process without a window, two cmd terminals: the secret
/// names the sender, a send arrives and read shows it, wait returns when the
/// target ends, a message waits while a person types, nothing is delivered when
/// the target is not at its input line.
/// </summary>
[Collection("TermHost")]
public sealed class AgentHolderTests : IAsyncLifetime
{
    private readonly string _pipe = "ProdToy.TermHost.test." + Guid.NewGuid().ToString("N");
    private readonly string _data = Path.Combine(Path.GetTempPath(), "prodtoy-agents-" + Guid.NewGuid().ToString("N"));
    private TermHostClient _client = null!;
    private Func<Task<TermHostClient?>> _connectBefore = null!;
    private Func<IReadOnlyDictionary<string, Shortcut>> _shortcutsBefore = null!;

    public async Task InitializeAsync()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "termhost");
        Assert.True(File.Exists(Path.Combine(folder, TermHostLauncher.ExeName)), "the holder is not in the test output");
        TermHostLauncher.Start(folder, _pipe, null, 2);
        TermHostClient? client = null;
        for (int i = 0; i < 60 && client == null; i++) client = await TermHostClient.TryConnectAsync(_pipe, 250);
        Assert.NotNull(client);
        _client = client!;

        Directory.CreateDirectory(_data);
        AgentMessagingSettings.Initialize(_data);
        AgentMessagingSettings.Enabled = true;
        AgentStateBoard.Clear();
        _connectBefore = AgentMessenger.Connect;
        _shortcutsBefore = AgentMessenger.Shortcuts;
        AgentMessenger.Connect = () => Task.FromResult<TermHostClient?>(_client);
        AgentMessenger.Shortcuts = () => new Dictionary<string, Shortcut>
        {
            ["admin"] = new() { Id = "admin", Name = "Admin" },
            ["worker"] = new() { Id = "worker", Name = "Worker" },
            ["private"] = new() { Id = "private", Name = "Private", TakesMessages = false },
        };
        AgentMessenger.Poll = TimeSpan.FromMilliseconds(100);
    }

    public Task DisposeAsync()
    {
        AgentMessenger.Connect = _connectBefore;
        AgentMessenger.Shortcuts = _shortcutsBefore;
        AgentMessenger.Poll = TimeSpan.FromMilliseconds(500);
        AgentMessenger.HoldSeconds = AgentMessageRules.HoldSeconds;
        AgentStateBoard.Clear();
        try { _client.EndAllAsync().Wait(5000); } catch { }
        _client.Dispose();
        try { Directory.Delete(_data, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private static Dictionary<string, string> Env()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            env[(string)e.Key] = (string?)e.Value ?? "";
        env.Remove(TermProtocol.TerminalEnvVar);
        return env;
    }

    /// <summary>A cmd whose prompt switches bracketed paste on (as Claude does), so a block of lines stays one block.</summary>
    private Task<TermStarted> StartAsync(string key)
        => _client.StartAsync(key, key, "cmd.exe /d /q /k prompt $E[?2004h$G", Path.GetTempPath(), 100, 30, Env(), "test");

    private async Task<string> ScreenAsync(int id)
    {
        var (data, cols, rows) = await _client.TailAsync(id);
        var screen = new TerminalScreen(cols, rows);
        screen.Feed(data);
        return string.Join("\n", screen.Lines());
    }

    private async Task UntilAsync(Func<Task<bool>> done, int seconds, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (await done()) return;
            await Task.Delay(100);
        }
        Assert.Fail(what);
    }

    private async Task<string> SecretOfAsync(int id)
    {
        await _client.InputAsync(id, Encoding.UTF8.GetBytes("echo SECRET=%" + TermProtocol.TerminalEnvVar + "%\r"));
        string secret = "";
        await UntilAsync(async () =>
        {
            var m = System.Text.RegularExpressions.Regex.Match(await ScreenAsync(id), "SECRET=([0-9A-F]{32})");
            secret = m.Success ? m.Groups[1].Value : "";
            return secret.Length > 0;
        }, 20, "the terminal never showed its secret");
        return secret;
    }

    private static JsonObject Json(string response) => JsonNode.Parse(response)!.AsObject();

    private static PipeCommand Cmd(object args) => new("mcp", JsonSerializer.Serialize(args));

    [Fact]
    public async Task TheSecret_NamesTheTerminal_AndOnlyThatOne()
    {
        var admin = await StartAsync("admin");
        var worker = await StartAsync("worker");
        await UntilAsync(async () => (await _client.ListAsync()).All(t => t.BracketedPaste == true), 20, "the prompts never asked for bracketed paste");

        string secret = await SecretOfAsync(admin.Id);
        Assert.Equal(admin.Id, await _client.WhoIsAsync(secret));
        Assert.Equal(0, await _client.WhoIsAsync("00000000000000000000000000000000"));
        Assert.NotEqual(secret, await SecretOfAsync(worker.Id));
    }

    [Fact]
    public async Task ASend_IsMarkedWithTheSender_AndReadShowsIt_AndWaitReturnsWhenTheTargetEnds()
    {
        var admin = await StartAsync("admin");
        var worker = await StartAsync("worker");
        await UntilAsync(async () => (await _client.ListAsync()).All(t => t.BracketedPaste == true), 20, "the prompts never asked for bracketed paste");
        string secret = await SecretOfAsync(admin.Id);

        AgentStateBoard.Apply(worker.Id, "Stop", null, null, DateTime.UtcNow); // the worker stands at its input line
        var sent = Json(await AgentMessenger.SendAsync(Cmd(new { target = "Worker", text = "please build", _callerTerminal = secret })));
        Assert.True(sent["ok"]!.GetValue<bool>(), sent.ToJsonString());

        await UntilAsync(async () => (await ScreenAsync(worker.Id)).Contains("[ProdToy message from \"Admin\"]"), 20, "the marked message never reached the worker");
        var read = Json(await AgentMessenger.ReadAsync(Cmd(new { target = "Worker", lines = 50 })));
        Assert.Contains("please build", read["text"]!.GetValue<string>());
        Assert.Equal("working", read["state"]!.GetValue<string>()); // a delivery means work from now

        // a second message meets no input line: nothing is delivered
        var second = Json(await AgentMessenger.SendAsync(Cmd(new { target = "Worker", text = "and test", _callerTerminal = secret })));
        Assert.False(second["ok"]!.GetValue<bool>());
        Assert.Contains("is working", second["message"]!.GetValue<string>());

        // wait returns when the worker ends
        var waiting = AgentMessenger.WaitAsync(Cmd(new { target = "Worker", seconds = 30, _callerTerminal = secret }));
        await _client.EndAsync(worker.Id);
        var waited = Json(await waiting);
        Assert.Equal("ended", waited["state"]!.GetValue<string>());

        // a call from outside a terminal tab is marked as outside
        var other = await StartAsync("worker");
        await UntilAsync(async () => (await _client.ListAsync()).Single(t => t.Id == other.Id).BracketedPaste == true, 20, "no bracketed paste");
        AgentStateBoard.Apply(other.Id, "Stop", null, null, DateTime.UtcNow);
        Assert.True(Json(await AgentMessenger.SendAsync(Cmd(new { target = "Worker", text = "from nowhere" })))["ok"]!.GetValue<bool>());
        await UntilAsync(async () => (await ScreenAsync(other.Id)).Contains("[ProdToy message from \"outside"), 20, "the outside mark never arrived");
    }

    [Fact]
    public async Task AMessage_WaitsWhileAPersonTypes_AndIsNotDeliveredWhenTheyKeepTyping()
    {
        AgentMessenger.HoldSeconds = 2;
        var worker = await StartAsync("worker");
        await UntilAsync(async () => (await _client.ListAsync()).Single().BracketedPaste == true, 20, "no bracketed paste");
        AgentStateBoard.Apply(worker.Id, "Stop", null, null, DateTime.UtcNow);
        await Task.Delay(50);
        await _client.InputAsync(worker.Id, Encoding.UTF8.GetBytes("dir unfinis")); // a person's unfinished line

        var r = Json(await AgentMessenger.SendAsync(Cmd(new { target = "Worker", text = "hello" })));
        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.Contains("a person is typing", r["message"]!.GetValue<string>());
        Assert.DoesNotContain("ProdToy message", await ScreenAsync(worker.Id));

        // the person finishes; Claude's next Stop is the input line again: now it is delivered
        AgentStateBoard.Apply(worker.Id, "Stop", null, null, DateTime.UtcNow.AddSeconds(1));
        var later = await _client.DeliverAsync(worker.Id, "echo again", DateTime.UtcNow.AddSeconds(1));
        Assert.True(later.Done, later.Reason);
    }

    [Fact]
    public async Task NoDelivery_ToAQuestion_ToAnUnknownState_OrToAShortcutThatTakesNoMessages()
    {
        var worker = await StartAsync("worker");
        var priv = await StartAsync("private");

        // no hook seen yet: the state is not known for sure
        var unknown = Json(await AgentMessenger.SendAsync(Cmd(new { target = "Worker", text = "hi" })));
        Assert.False(unknown["ok"]!.GetValue<bool>());
        Assert.Contains("not known for sure", unknown["message"]!.GetValue<string>());

        // a permission question on screen: only a person answers it
        AgentStateBoard.Apply(worker.Id, "UserPromptSubmit", null, null, DateTime.UtcNow);
        AgentStateBoard.Apply(worker.Id, "Notification", "permission_prompt", null, DateTime.UtcNow.AddMilliseconds(1));
        var question = Json(await AgentMessenger.SendAsync(Cmd(new { target = "Worker", text = "1" })));
        Assert.False(question["ok"]!.GetValue<bool>());
        Assert.Contains("only a person answers that", question["message"]!.GetValue<string>());
        Assert.DoesNotContain("ProdToy message", await ScreenAsync(worker.Id));

        // "Takes messages: No": neither sent to nor read
        AgentStateBoard.Apply(priv.Id, "Stop", null, null, DateTime.UtcNow);
        Assert.Contains("does not take messages", Json(await AgentMessenger.SendAsync(Cmd(new { target = "Private", text = "hi" })))["message"]!.GetValue<string>());
        Assert.Contains("does not take messages", Json(await AgentMessenger.ReadAsync(Cmd(new { target = "Private" })))["message"]!.GetValue<string>());

        // list shows both, with the state
        var list = Json(await AgentMessenger.ListAsync(Cmd(new { })))["terminals"]!.AsArray();
        Assert.Equal("waiting for you (permission)", list.Single(t => t!["name"]!.GetValue<string>() == "Worker")!["state"]!.GetValue<string>());
        Assert.False(list.Single(t => t!["name"]!.GetValue<string>() == "Private")!["takesMessages"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SeveralLines_AreRefused_WhenTheTargetHasNoBracketedPaste()
    {
        var plain = await _client.StartAsync("plain", "plain", "cmd.exe /d /q /k prompt $G", Path.GetTempPath(), 100, 30, Env(), "test");
        await Task.Delay(500);
        var r = await _client.DeliverAsync(plain.Id, "one\ntwo", DateTime.UtcNow);
        Assert.False(r.Done);
        Assert.Equal("no-paste", r.Reason);
    }
}
