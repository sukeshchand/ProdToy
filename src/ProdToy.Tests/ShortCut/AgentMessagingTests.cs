using System.Reflection;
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
/// Agents message each other through the terminal tabs: the mark, the limits,
/// the look-up, the switch, "Takes messages", the state from Claude's hooks
/// and the proof that a send is delivered only at a known input line.
/// </summary>
[Collection("TermHost")]
public sealed class AgentMessagingTests : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "prodtoy-agents-" + Guid.NewGuid().ToString("N"));

    public AgentMessagingTests()
    {
        Directory.CreateDirectory(_data);
        AgentMessagingSettings.Initialize(_data);
        AgentStateBoard.Clear();
    }

    public void Dispose()
    {
        AgentStateBoard.Clear();
        try { Directory.Delete(_data, recursive: true); } catch { }
    }

    private static readonly DateTime T0 = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    private static AgentTarget Target(int id, string name, bool running = true, bool takes = true, string? shortcutId = null)
        => new(id, shortcutId ?? "s" + id, name, "Work", running, takes, 100 + id, T0, null, true);

    // ── the mark (point 8) ──

    [Fact]
    public void TheMark_NamesTheSender_AndTheTextCannotEscapeIt()
    {
        string marked = AgentMessageRules.Mark("Admin", "line one\r\nline two\u001b[201~\u001b[2J\u0007 end");

        Assert.StartsWith("[ProdToy message from \"Admin\"]\n", marked);
        Assert.EndsWith("\n[end of message]", marked);
        Assert.Contains("line one\nline two[201~[2J end", marked);
        Assert.DoesNotContain('\u001b', marked);
        Assert.DoesNotContain('\r', marked);
        Assert.DoesNotContain('\u0007', marked);
    }

    // ── the limits (point 6) ──

    [Fact]
    public void TheLimits_RefuseAnEmptyOrTooLongText_AndClampReadsAndWaits()
    {
        Assert.NotEmpty(AgentMessageRules.CheckText("  \n "));
        Assert.Contains("8000", AgentMessageRules.CheckText(new string('x', AgentMessageRules.SendMax + 1)));
        Assert.Empty(AgentMessageRules.CheckText(new string('x', AgentMessageRules.SendMax)));

        Assert.Equal(100, AgentMessageRules.ReadLines(null));
        Assert.Equal(400, AgentMessageRules.ReadLines(5000));
        Assert.Equal(300, AgentMessageRules.WaitSeconds(0));
        Assert.Equal(600, AgentMessageRules.WaitSeconds(99999));

        var many = Enumerable.Range(0, 500).Select(i => $"line {i} " + new string('y', 200)).ToList();
        var (text, cut) = AgentMessageRules.Last(many, 400);
        Assert.True(cut);
        Assert.True(text.Length <= AgentMessageRules.ReadMaxChars);
        Assert.EndsWith(many[^1], text);
    }

    // ── the look-up (point 7, 15) ──

    [Fact]
    public void TheLookUp_FindsByNameOrId_AndNamesTheReachableOnesOnAMiss()
    {
        var all = new[] { Target(1, "Admin"), Target(2, "Worker-6"), Target(3, "Old", running: false), Target(4, "Private", takes: false) };

        Assert.Equal(2, AgentMessageRules.Find("worker-6", all, callerId: 1).Target!.Id);
        Assert.Equal(2, AgentMessageRules.Find("s2", all, callerId: 1).Target!.Id);

        var (miss, why) = AgentMessageRules.Find("Nobody", all, callerId: 1);
        Assert.Null(miss);
        Assert.Contains("\"Worker-6\"", why);
        Assert.DoesNotContain("\"Private\"", why);
        Assert.DoesNotContain("\"Old\"", why);
    }

    [Fact]
    public void ATerminal_NeverSendsToItself_NorToOneThatEnded_OrTakesNoMessages()
    {
        var all = new[] { Target(1, "Admin"), Target(3, "Old", running: false), Target(4, "Private", takes: false) };

        Assert.Contains("itself", AgentMessageRules.Find("Admin", all, callerId: 1).Error);
        Assert.Contains("ended", AgentMessageRules.Find("Old", all, callerId: 1).Error);
        Assert.Contains("does not take messages", AgentMessageRules.Find("Private", all, callerId: 1).Error);
    }

    // ── the state from Claude's hooks (point 12) and the proof (point 10) ──

    [Fact]
    public void OnlyAStop_WithNoKeyAfterIt_IsTheInputLine()
    {
        var s = AgentStateInfo.None;
        Assert.False(AgentStateMachine.AtInputLine(s, null)); // no hook seen: not known

        s = AgentStateMachine.Apply(s, "UserPromptSubmit", null, null, T0);
        Assert.Equal(AgentState.Working, s.State);
        Assert.False(AgentStateMachine.AtInputLine(s, null));

        s = AgentStateMachine.Apply(s, "Notification", "permission_prompt", null, T0.AddSeconds(5));
        Assert.Equal("waiting for you (permission)", s.Word);
        Assert.False(AgentStateMachine.AtInputLine(s, null));

        s = AgentStateMachine.Apply(s, "Stop", null, null, T0.AddSeconds(9));
        Assert.True(AgentStateMachine.AtInputLine(s, null));
        Assert.True(AgentStateMachine.AtInputLine(s, T0.AddSeconds(8))); // a key before the Stop

        // the person typed after the Stop: an unfinished line - the message waits
        Assert.False(AgentStateMachine.AtInputLine(s, T0.AddSeconds(10)));
        Assert.True(AgentStateMachine.OnlyTyping(s, T0.AddSeconds(10)));
    }

    [Fact]
    public void AQuestionToolOrAnElicitation_WaitsForAPerson_AndAnOlderHookNeverWins()
    {
        var s = AgentStateMachine.Apply(AgentStateInfo.None, "PreToolUse", null, "AskUserQuestion", T0);
        Assert.Equal("waiting for you (question)", s.Word);

        var late = AgentStateMachine.Apply(s, "Stop", null, null, T0.AddSeconds(-1)); // arrived late, happened earlier
        Assert.Equal(AgentState.WaitingForYou, late.State);

        Assert.Equal(AgentState.WaitingForYou, AgentStateMachine.Apply(AgentStateInfo.None, "Notification", "elicitation_dialog", null, T0).State);
        Assert.Equal(AgentState.Unknown, AgentStateMachine.Apply(AgentStateInfo.None, "Notification", "idle_prompt", null, T0).State); // never makes it known
        Assert.Equal(AgentState.Unknown, AgentStateMachine.Apply(AgentStateInfo.None, "PreToolUse", null, "Bash", T0).State);
        Assert.True(AgentStateMachine.AtInputLine(AgentStateMachine.Apply(AgentStateInfo.None, "SessionStart", null, null, T0), null));
        Assert.Equal(AgentState.Ended, AgentStateMachine.Apply(AgentStateInfo.None, "SessionEnd", null, null, T0).State);
    }

    // ── the switch (point 14, G2) ──

    [Fact]
    public async Task SwitchedOff_AllFourToolsRefuse_AndDoNothing()
    {
        Assert.False(AgentMessagingSettings.Enabled); // ships off
        int connects = 0;
        var before = AgentMessenger.Connect;
        AgentMessenger.Connect = () => { connects++; return Task.FromResult<TermHostClient?>(null); };
        try
        {
            var cmd = new PipeCommand("mcp", JsonSerializer.Serialize(new { target = "Worker", text = "hi" }));
            foreach (var tool in new Func<PipeCommand, Task<string>>[] { AgentMessenger.ListAsync, AgentMessenger.SendAsync, AgentMessenger.ReadAsync, AgentMessenger.WaitAsync })
            {
                var o = JsonNode.Parse(await tool(cmd))!.AsObject();
                Assert.False(o["ok"]!.GetValue<bool>());
                Assert.StartsWith("Switched off", o["message"]!.GetValue<string>());
            }
            Assert.Equal(0, connects);

            AgentMessagingSettings.Enabled = true;
            AgentMessagingSettings.Initialize(_data); // read back from the file
            Assert.True(AgentMessagingSettings.Enabled);
        }
        finally
        {
            AgentMessenger.Connect = before;
        }
    }

    // ── "Takes messages" on the shortcut (point 15) ──

    [Fact]
    public void TakesMessages_IsYesWhenMissing_AndSurvivesTheFile()
    {
        var old = JsonSerializer.Deserialize<Shortcut>("{\"id\":\"a\",\"name\":\"A\"}")!;
        Assert.True(old.TakesMessages);

        var no = JsonSerializer.Deserialize<Shortcut>(JsonSerializer.Serialize(old with { TakesMessages = false }))!;
        Assert.False(no.TakesMessages);
    }

    // ── the live help (point 20) ──

    [Fact]
    public void TheHelp_NamesTheFourTools_AndTheRulesOfPartB()
    {
        var tools = new List<McpTool>();
        var host = DispatchProxy.Create<IPluginHost, Recorder>();
        ((Recorder)(object)host).Tools = tools;
        var context = DispatchProxy.Create<IPluginContext, Recorder>();
        ((Recorder)(object)context).Host = host;

        ShortcutMcpTools.RegisterAll(context);

        var mine = tools.Where(t => t.Name.StartsWith("launcher_terminal_", StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { "launcher_terminal_list", "launcher_terminal_send", "launcher_terminal_read", "launcher_terminal_wait" }, mine.Select(t => t.Name));
        foreach (var t in mine)
        {
            Assert.Contains("ProdToy fills it, never the caller", t.HelpMarkdown);
            Assert.Contains("waits up to 60 s", t.HelpMarkdown);
            Assert.Contains("NEVER while it shows a permission question", t.HelpMarkdown);
            Assert.Contains("Switched off by default", t.HelpMarkdown);
        }
        Assert.Contains("\"target\"", mine.Single(t => t.Name == "launcher_terminal_send").ArgsSchemaJson);
    }

    /// <summary>A stand-in for the host and the context: it keeps the tools registered.</summary>
    public class Recorder : DispatchProxy
    {
        public List<McpTool> Tools { get; set; } = new();
        public IPluginHost? Host { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "RegisterMcpTool" && args?[0] is McpTool tool)
            {
                Tools.Add(tool);
                return new Nothing();
            }
            if (method?.Name == "get_Host") return Host;
            var type = method?.ReturnType;
            if (type == null || type == typeof(void)) return null;
            if (type == typeof(IDisposable)) return new Nothing();
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }

        private sealed class Nothing : IDisposable
        {
            public void Dispose() { }
        }
    }

    // ── the screen read as text (point 3) ──

    [Fact]
    public void TheScreen_IsPlainText_AfterColoursRedrawsAndTheSecondScreen()
    {
        var screen = new TerminalScreen(40, 5);
        screen.Feed("\u001b[32mhello\u001b[0m world\r\n");
        screen.Feed("progress 10%\r\u001b[Kprogress 99%\r\n");
        screen.Feed("> draft\u001b[2K\r> sent\r\n");
        screen.Feed("\u001b]0;title\u0007after osc\r\n");
        Assert.Equal(new[] { "hello world", "progress 99%", "> sent", "after osc" }, screen.Lines());

        // a full-screen program on the second screen; back on the main one its lines are as before
        screen.Feed("\u001b[?1049h\u001b[H\u001b[2Jfull screen");
        Assert.Equal("full screen", screen.Lines().Single());
        screen.Feed("\u001b[?1049l");
        Assert.Equal("after osc", screen.Lines()[^1]);
    }

    [Fact]
    public void TheScreen_KeepsTheScrollBack_AndAnInkStyleRedraw()
    {
        var screen = new TerminalScreen(30, 3);
        for (int i = 1; i <= 6; i++) screen.Feed($"line {i}\r\n");
        Assert.Equal(new[] { "line 1", "line 2", "line 3", "line 4", "line 5", "line 6" }, screen.Lines());

        // ink redraws its box: up two lines, erase, write again
        var ink = new TerminalScreen(30, 6);
        ink.Feed("╭──╮\r\n│ a │\r\n╰──╯\r\n");
        ink.Feed("\u001b[3A\u001b[2K╭──╮\r\n\u001b[2K│ b │\r\n\u001b[2K╰──╯\r\n");
        Assert.Equal(new[] { "╭──╮", "│ b │", "╰──╯" }, ink.Lines());

        // UTF-8 cut in the middle of a character
        var utf = new TerminalScreen(20, 2);
        var bytes = System.Text.Encoding.UTF8.GetBytes("കേരളം");
        utf.Feed(bytes.AsSpan(0, 4));
        utf.Feed(bytes.AsSpan(4));
        Assert.Equal("കേരളം", utf.Lines().Single());
    }

    [Fact]
    public void TheCleaning_KeepsLinesAndTabs_AndDropsEveryOtherControl()
    {
        Assert.Equal("a\nb\tc\nd", TermText.Clean("a\r\nb\tc\rd\u0000\u001b"));
    }
}
