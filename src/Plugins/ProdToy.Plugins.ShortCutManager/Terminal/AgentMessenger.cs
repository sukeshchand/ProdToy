using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProdToy.Sdk;
using ProdToy.Term;

namespace ProdToy.Plugins.ShortCutManager.Terminal;

/// <summary>
/// The four tools agents use to message each other through the terminal tabs -
/// list, send, read, wait - and the hook command that keeps each Claude
/// terminal's state. It never starts the terminal holder and never writes a
/// sent or read text anywhere: only the Launcher line "time, from, to, size".
/// </summary>
static class AgentMessenger
{
    /// <summary>The argument the MCP server adds to every tool call: the secret
    /// of the terminal it runs in (none = called from outside).</summary>
    public const string CallerArg = "_callerTerminal";

    /// <summary>The hook command (Claude's hooks, through ProdToy.exe --command).</summary>
    public const string StateCommand = "terminal.state";

    private static readonly ConcurrentDictionary<int, SemaphoreSlim> s_sendLocks = new();

    /// <summary>One delivery happened: (time, sender terminal id (0 = outside), sender, target terminal id, target, size in
    /// characters). The launcher writes the line.</summary>
    public static event Action<DateTime, int, string, int, string, int>? Delivered;

    /// <summary>The holder connection; tests set their own.</summary>
    internal static Func<Task<TermHostClient?>> Connect { get; set; } = () => TerminalHub.GetAsync(start: false);

    /// <summary>The shortcuts by id (name, takes messages); tests set their own.</summary>
    internal static Func<IReadOnlyDictionary<string, Shortcut>> Shortcuts { get; set; } =
        () => ShortcutStore.Load().GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());

    /// <summary>How often a send or a wait looks again.</summary>
    internal static TimeSpan Poll { get; set; } = TimeSpan.FromMilliseconds(500);

    internal static int HoldSeconds { get; set; } = AgentMessageRules.HoldSeconds;

    // ---- the hook ----

    /// <summary>A Claude hook from inside a terminal tab: the terminal is found
    /// by its secret (never by a name the caller chose) and its state moves.</summary>
    public static void OnHook(PipeCommand cmd)
    {
        string? json = cmd.PayloadJson;
        _ = Task.Run(async () =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject o) return;
                string secret = Str(o, "token");
                string hook = Str(o, "hookEvent");
                if (secret.Length == 0 || hook.Length == 0) return;
                var at = DateTime.TryParse(Str(o, "at"), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
                    ? t : DateTime.UtcNow;
                var client = await Connect().ConfigureAwait(false);
                if (client == null) return;
                int id = await client.WhoIsAsync(secret).ConfigureAwait(false);
                if (id > 0) AgentStateBoard.Apply(id, hook, Str(o, "notificationType"), Str(o, "toolName"), at);
            }
            catch (Exception ex) { PluginLog.Warn("terminal.state hook: " + ex.Message); }
        });
    }

    // ---- the tools ----

    public static async Task<string> ListAsync(PipeCommand cmd)
    {
        if (!AgentMessagingSettings.Enabled) return SwitchedOff();
        var client = await Connect().ConfigureAwait(false);
        if (client == null) return Ok("No terminal tab runs (the terminal holder is not running).", new JsonArray());
        int caller = await CallerAsync(client, Args(cmd)).ConfigureAwait(false);
        var all = await TargetsAsync(client).ConfigureAwait(false);
        var rows = new JsonArray();
        foreach (var t in all)
        {
            var state = t.Running ? AgentStateBoard.Get(t.Id) : AgentStateInfo.None with { State = AgentState.Ended };
            rows.Add(new JsonObject
            {
                ["name"] = t.Name,
                ["id"] = t.ShortcutId,
                ["folder"] = t.Folder,
                ["state"] = state.Word,
                ["pid"] = t.Pid,
                ["uptime"] = t.Running ? Uptime(DateTime.UtcNow - t.StartedUtc) : "",
                ["takesMessages"] = t.TakesMessages,
                ["you"] = t.Id == caller,
            });
        }
        return Ok($"{all.Count(t => t.Running)} terminal tab(s) running.", rows);
    }

    public static async Task<string> SendAsync(PipeCommand cmd)
    {
        if (!AgentMessagingSettings.Enabled) return SwitchedOff();
        var args = Args(cmd);
        string text = Str(args, "text");
        string why = AgentMessageRules.CheckText(text);
        if (why.Length > 0) return Fail(why);

        var client = await Connect().ConfigureAwait(false);
        if (client == null) return Fail("Not delivered: no terminal tab runs (the terminal holder is not running).");
        int caller = await CallerAsync(client, args).ConfigureAwait(false);
        var all = await TargetsAsync(client).ConfigureAwait(false);
        var (target, error) = AgentMessageRules.Find(Str(args, "target"), all, caller);
        if (target == null) return Fail(error);
        string sender = all.FirstOrDefault(t => t.Id == caller && caller > 0)?.Name ?? AgentMessageRules.Outside;
        string marked = AgentMessageRules.Mark(sender, text);

        var gate = s_sendLocks.GetOrAdd(target.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var holdUntil = DateTime.UtcNow.AddSeconds(HoldSeconds);
            while (true)
            {
                var now = (await TargetsAsync(client).ConfigureAwait(false)).FirstOrDefault(t => t.Id == target.Id);
                if (now is not { Running: true }) return Fail($"Not delivered: \"{target.Name}\" has ended.");
                var state = AgentStateBoard.Get(target.Id);

                if (AgentStateMachine.AtInputLine(state, now.LastInputUtc))
                {
                    var done = await client.DeliverAsync(target.Id, marked, state.IdleSinceUtc!.Value).ConfigureAwait(false);
                    if (done.Done)
                    {
                        var at = DateTime.UtcNow;
                        AgentStateBoard.Delivered(target.Id, at);
                        Delivered?.Invoke(at.ToLocalTime(), caller, sender, target.Id, target.Name, marked.Length);
                        return Ok($"Delivered to \"{target.Name}\" ({marked.Length} characters). Use launcher_terminal_wait to know when it is done.");
                    }
                    if (done.Reason != "typing") return Fail("Not delivered: " + Reason(done.Reason, target.Name));
                }
                else if (!AgentStateMachine.OnlyTyping(state, now.LastInputUtc))
                {
                    return Fail(NotAtInput(target.Name, state));
                }

                // The person has an unfinished line there: the message waits (point 9).
                if (DateTime.UtcNow >= holdUntil)
                    return Fail($"Not delivered: a person is typing in \"{target.Name}\" (waited {HoldSeconds} s).");
                await Task.Delay(Poll).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public static async Task<string> ReadAsync(PipeCommand cmd)
    {
        if (!AgentMessagingSettings.Enabled) return SwitchedOff();
        var args = Args(cmd);
        var client = await Connect().ConfigureAwait(false);
        if (client == null) return Fail("No terminal tab runs (the terminal holder is not running).");
        var all = await TargetsAsync(client).ConfigureAwait(false);
        var (target, error) = AgentMessageRules.Find(Str(args, "target"), all, callerId: -1);
        if (target == null) return Fail(error);

        var (data, cols, rows) = await client.TailAsync(target.Id).ConfigureAwait(false);
        var screen = new TerminalScreen(cols, rows);
        screen.Feed(data);
        var (text, cut) = AgentMessageRules.Last(screen.Lines(), AgentMessageRules.ReadLines(Int(args, "lines")));
        return JsonSerializer.Serialize(new
        {
            ok = true,
            message = $"The last lines of \"{target.Name}\"{(cut ? " (older lines cut)" : "")}.",
            state = AgentStateBoard.Get(target.Id).Word,
            text,
        });
    }

    public static async Task<string> WaitAsync(PipeCommand cmd)
    {
        if (!AgentMessagingSettings.Enabled) return SwitchedOff();
        var args = Args(cmd);
        var client = await Connect().ConfigureAwait(false);
        if (client == null) return Fail("No terminal tab runs (the terminal holder is not running).");
        int caller = await CallerAsync(client, args).ConfigureAwait(false);
        var all = await TargetsAsync(client).ConfigureAwait(false);
        string wanted = Str(args, "target");
        var ended = all.FirstOrDefault(t => !t.Running && t.TakesMessages && t.Id != caller
            && (string.Equals(t.ShortcutId, wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(t.Name, wanted, StringComparison.OrdinalIgnoreCase))
            && !all.Any(r => r.Running && r.ShortcutId == t.ShortcutId));
        if (ended != null) return Waited(ended.Name, "ended", "the program has ended", guess: false);
        var (target, error) = AgentMessageRules.Find(wanted, all, caller);
        if (target == null) return Fail(error);

        var until = DateTime.UtcNow.AddSeconds(AgentMessageRules.WaitSeconds(Int(args, "seconds")));
        string lastScreen = "";
        DateTime quietSince = DateTime.UtcNow;
        while (true)
        {
            var now = (await TargetsAsync(client).ConfigureAwait(false)).FirstOrDefault(t => t.Id == target.Id);
            if (now is not { Running: true }) return Waited(target.Name, "ended", "the program has ended", guess: false);
            var state = AgentStateBoard.Get(target.Id);
            switch (state.State)
            {
                case AgentState.Done:
                    return Waited(target.Name, "done", "it stands at its input line", guess: false);
                case AgentState.WaitingForYou:
                    return Waited(target.Name, "waiting for you", state.Reason.Length > 0 ? state.Reason : "a question", guess: false);
                case AgentState.Ended:
                    return Waited(target.Name, "ended", "the session ended", guess: false);
                case AgentState.Unknown:
                {
                    // Not a Claude terminal (no hooks): a quiet screen for 5 s is only a guess.
                    var (data, _, _) = await client.TailAsync(target.Id).ConfigureAwait(false);
                    string tail = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(data.AsSpan(Math.Max(0, data.Length - 4096))));
                    if (tail != lastScreen)
                    {
                        lastScreen = tail;
                        quietSince = DateTime.UtcNow;
                    }
                    else if (DateTime.UtcNow - quietSince >= TimeSpan.FromSeconds(5))
                    {
                        return Waited(target.Name, "quiet", "no new output for 5 s - not a Claude terminal, so this is a guess", guess: true);
                    }
                    break;
                }
            }

            if (DateTime.UtcNow >= until) return Waited(target.Name, "timeout", $"still {state.Word}", guess: state.Guess);
            await Task.Delay(Poll).ConfigureAwait(false);
        }
    }

    // ---- helpers ----

    /// <summary>The holder's terminals with their shortcuts' names and "Takes messages".</summary>
    internal static async Task<List<AgentTarget>> TargetsAsync(TermHostClient client)
    {
        var shortcuts = Shortcuts();
        return (await client.ListAsync().ConfigureAwait(false)).Select(i =>
        {
            shortcuts.TryGetValue(i.Key, out var s);
            string name = s != null && s.Name.Trim().Length > 0 ? s.Name.Trim() : i.Name;
            return new AgentTarget(i.Id, i.Key, name, i.Group ?? "", i.Running, s?.TakesMessages ?? true, i.Pid, i.StartedUtc, i.LastInputUtc, i.BracketedPaste);
        }).ToList();
    }

    /// <summary>The caller's terminal: the secret the MCP server added (its own
    /// environment), never a name the caller chose. 0 = outside.</summary>
    private static async Task<int> CallerAsync(TermHostClient client, JsonObject args)
    {
        string secret = Str(args, CallerArg);
        return secret.Length == 0 ? 0 : await client.WhoIsAsync(secret).ConfigureAwait(false);
    }

    private static string NotAtInput(string name, AgentStateInfo state) => state.State switch
    {
        AgentState.Unknown => $"Not delivered: the state of \"{name}\" is not known for sure (no Claude hook seen) - a message is delivered only at a known input line.",
        AgentState.WaitingForYou => $"Not delivered: \"{name}\" is waiting for a person ({(state.Reason.Length > 0 ? state.Reason : "a question")}) - only a person answers that.",
        AgentState.Ended => $"Not delivered: \"{name}\" has ended.",
        _ => $"Not delivered: \"{name}\" is {state.Word} - use launcher_terminal_wait, then send again.",
    };

    private static string Reason(string reason, string name) => reason switch
    {
        "ended" => $"\"{name}\" has ended.",
        "no-paste" => $"\"{name}\" does not take a pasted block, and a text of several lines would arrive line by line - send one line.",
        "not-found" => $"\"{name}\" is not in the terminal holder any more.",
        _ => reason,
    };

    private static string Waited(string name, string state, string reason, bool guess)
        => JsonSerializer.Serialize(new { ok = true, message = $"\"{name}\": {state} - {reason}.", state, reason, guess });

    private static string Uptime(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : $"{t.Minutes}m {t.Seconds}s";

    private static JsonObject Args(PipeCommand cmd)
    {
        try { return JsonNode.Parse(string.IsNullOrWhiteSpace(cmd.PayloadJson) ? "{}" : cmd.PayloadJson) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    private static string Str(JsonObject o, string name)
        => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";

    private static int? Int(JsonObject o, string name)
        => o[name] is JsonValue v && v.TryGetValue<int>(out var i) ? i : (o[name] is JsonValue d && d.TryGetValue<double>(out var x) ? (int)x : null);

    private static string SwitchedOff()
        => Fail("Switched off: \"Agents may message terminals\" is off in the Consolidated Launcher - only a person switches it on.");

    private static string Ok(string message, JsonArray? terminals = null)
        => terminals == null
            ? JsonSerializer.Serialize(new { ok = true, message })
            : new JsonObject { ["ok"] = true, ["message"] = message, ["terminals"] = terminals }.ToJsonString();

    private static string Fail(string message) => JsonSerializer.Serialize(new { ok = false, message });
}
