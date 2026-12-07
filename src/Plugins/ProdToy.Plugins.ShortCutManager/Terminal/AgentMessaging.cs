using System.Text.Json;
using ProdToy.Term;

namespace ProdToy.Plugins.ShortCutManager.Terminal;

/// <summary>
/// The rules of agents messaging each other through the terminal tabs: the
/// limits, the mark around a message, the look-up of a target. No I/O here, so
/// every rule is unit-tested.
/// </summary>
static class AgentMessageRules
{
    /// <summary>The longest text a send takes (characters).</summary>
    public const int SendMax = 8000;

    /// <summary>A read: lines by default, at most, and characters at most.</summary>
    public const int ReadDefaultLines = 100, ReadMaxLines = 400, ReadMaxChars = 32000;

    /// <summary>A wait: seconds by default and at most.</summary>
    public const int WaitDefaultSeconds = 300, WaitMaxSeconds = 600;

    /// <summary>How long a message waits while the person has an unfinished line.</summary>
    public const int HoldSeconds = 60;

    /// <summary>The sender of a call that does not come from a terminal tab.</summary>
    public const string Outside = "outside (not a terminal tab)";

    /// <summary>The text as it arrives: inside a clear tag that names the sender
    /// (filled by ProdToy, never by the caller).</summary>
    public static string Mark(string sender, string text)
        => $"[ProdToy message from \"{sender}\"]\n{TermText.Clean(text).Trim('\n')}\n[end of message]";

    /// <summary>Why a text cannot be sent ("" = it can).</summary>
    public static string CheckText(string? text)
    {
        string clean = TermText.Clean(text);
        if (clean.Trim().Length == 0) return "The text is empty.";
        if (clean.Length > SendMax) return $"The text is longer than {SendMax} characters ({clean.Length}).";
        return "";
    }

    public static int ReadLines(int? lines) => Math.Clamp(lines is > 0 ? lines.Value : ReadDefaultLines, 1, ReadMaxLines);

    public static int WaitSeconds(int? seconds) => Math.Clamp(seconds is > 0 ? seconds.Value : WaitDefaultSeconds, 1, WaitMaxSeconds);

    /// <summary>The last <paramref name="lines"/> lines, never more than
    /// <see cref="ReadMaxChars"/> characters (the oldest are cut).</summary>
    public static (string Text, bool Cut) Last(IReadOnlyList<string> all, int lines)
    {
        var take = all.Skip(Math.Max(0, all.Count - lines)).ToList();
        bool cut = take.Count < all.Count;
        string text = string.Join("\n", take);
        if (text.Length > ReadMaxChars)
        {
            text = text[^ReadMaxChars..];
            int nl = text.IndexOf('\n');
            if (nl >= 0 && nl < text.Length - 1) text = text[(nl + 1)..];
            cut = true;
        }
        return (text, cut);
    }

    /// <summary>
    /// The terminal a name points to: its shortcut's id or name (any case), then
    /// its tab name. Null with a reason that lists the names that can be reached.
    /// </summary>
    public static (AgentTarget? Target, string Error) Find(string? wanted, IReadOnlyList<AgentTarget> all, int callerId)
    {
        string name = (wanted ?? "").Trim();
        var reachable = all.Where(t => t.Running && t.TakesMessages && t.Id != callerId).ToList();
        string Names() => reachable.Count == 0 ? "none" : string.Join(", ", reachable.Select(t => "\"" + t.Name + "\""));

        if (name.Length == 0) return (null, $"Name the target terminal. Reachable: {Names()}.");
        var hits = all.Where(t => string.Equals(t.ShortcutId, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count == 0) hits = all.Where(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count > 1) hits = hits.Where(t => t.Running).ToList();
        if (hits.Count == 0) return (null, $"No terminal tab \"{name}\". Reachable: {Names()}.");
        if (hits.Count > 1) return (null, $"\"{name}\" names {hits.Count} terminal tabs - use the shortcut id. Reachable: {Names()}.");

        var target = hits[0];
        if (target.Id == callerId) return (null, $"A terminal cannot send to itself. Reachable: {Names()}.");
        if (!target.TakesMessages) return (null, $"\"{target.Name}\" does not take messages (its shortcut says no). Reachable: {Names()}.");
        if (!target.Running) return (null, $"\"{target.Name}\" has ended. Reachable: {Names()}.");
        return (target, "");
    }
}

/// <summary>A terminal of the holder as the tools see it.</summary>
sealed record AgentTarget(int Id, string ShortcutId, string Name, string Folder, bool Running, bool TakesMessages, int Pid, DateTime StartedUtc,
    DateTime? LastInputUtc, bool? BracketedPaste);

/// <summary>What a Claude terminal is doing, from Claude's hooks.</summary>
enum AgentState
{
    /// <summary>No hook seen: not a Claude terminal, or Claude has not said anything yet.</summary>
    Unknown,
    Working,
    WaitingForYou,
    Done,
    Ended,
}

/// <summary>
/// One terminal's state. <see cref="IdleSinceUtc"/> is when it last came to
/// its normal input line (Claude's Stop, or a new session); a person's key
/// after that means an unfinished line.
/// </summary>
sealed record AgentStateInfo(AgentState State, string Reason, DateTime AtUtc, DateTime? IdleSinceUtc, bool Guess = false)
{
    public static readonly AgentStateInfo None = new(AgentState.Unknown, "", DateTime.MinValue, null);

    public string Word => State switch
    {
        AgentState.Working => "working",
        AgentState.WaitingForYou => Reason.Length > 0 ? $"waiting for you ({Reason})" : "waiting for you",
        AgentState.Done => "done",
        AgentState.Ended => "ended",
        _ => Guess ? "unknown (guess: " + Reason + ")" : "unknown",
    };

    /// <summary>The small mark on the tab and the launcher row.</summary>
    public string Mark => State switch
    {
        AgentState.Working => "●",
        AgentState.WaitingForYou => "?",
        AgentState.Done => "✓",
        _ => "",
    };
}

/// <summary>
/// Claude's hooks, turned into a state. The proof that a message never answers
/// a question: Claude shows a permission question, a yes / no question or a
/// choice menu only inside a turn - after UserPromptSubmit and before Stop. So
/// a target is at its input line only when its last event is Stop (or a new
/// session) AND no person key came after it. Anything else - or no hook at
/// all - is not known, and a send does not deliver.
/// </summary>
static class AgentStateMachine
{
    public static AgentStateInfo Apply(AgentStateInfo now, string hookEvent, string? notificationType, string? toolName, DateTime atUtc)
    {
        if (atUtc < now.AtUtc) return now; // hooks may arrive out of order: an older one never wins
        switch (hookEvent)
        {
            case "UserPromptSubmit":
                return new AgentStateInfo(AgentState.Working, "", atUtc, null);
            case "PreToolUse":
                return string.Equals(toolName, "AskUserQuestion", StringComparison.Ordinal)
                    ? new AgentStateInfo(AgentState.WaitingForYou, "question", atUtc, null)
                    : now with { AtUtc = atUtc };
            case "Notification":
                return notificationType switch
                {
                    "permission_prompt" => new AgentStateInfo(AgentState.WaitingForYou, "permission", atUtc, null),
                    "elicitation_dialog" => new AgentStateInfo(AgentState.WaitingForYou, "question", atUtc, null),
                    // Waiting at the input line for a while: only a Stop before it makes that known.
                    "idle_prompt" when now.State == AgentState.Done => now,
                    _ => now,
                };
            case "Stop":
                return new AgentStateInfo(AgentState.Done, "", atUtc, atUtc);
            case "SessionStart":
                return new AgentStateInfo(AgentState.Done, "new session", atUtc, atUtc);
            case "SessionEnd":
                return new AgentStateInfo(AgentState.Ended, "", atUtc, null);
            default:
                return now;
        }
    }

    /// <summary>The target stands at its normal input line, for sure.</summary>
    public static bool AtInputLine(AgentStateInfo state, DateTime? lastPersonInputUtc)
        => state.State == AgentState.Done && !state.Guess && state.IdleSinceUtc is { } idle
           && (lastPersonInputUtc is null || lastPersonInputUtc <= idle);

    /// <summary>At the input line except for a person's unfinished line: the message waits.</summary>
    public static bool OnlyTyping(AgentStateInfo state, DateTime? lastPersonInputUtc)
        => state.State == AgentState.Done && !state.Guess && state.IdleSinceUtc is { } idle && lastPersonInputUtc > idle;
}

/// <summary>
/// The state of every terminal, by holder terminal id - kept in memory, fed by
/// the <c>terminal.state</c> hook command. Thread-safe.
/// </summary>
static class AgentStateBoard
{
    private static readonly object s_gate = new();
    private static readonly Dictionary<int, AgentStateInfo> s_states = new();

    /// <summary>A terminal's state changed (terminal id). Raised outside the lock, on the caller's thread.</summary>
    public static event Action<int>? Changed;

    public static AgentStateInfo Get(int terminalId)
    {
        lock (s_gate) return s_states.GetValueOrDefault(terminalId) ?? AgentStateInfo.None;
    }

    public static void Apply(int terminalId, string hookEvent, string? notificationType, string? toolName, DateTime atUtc)
    {
        bool moved;
        lock (s_gate)
        {
            var before = s_states.GetValueOrDefault(terminalId) ?? AgentStateInfo.None;
            var after = AgentStateMachine.Apply(before, hookEvent, notificationType, toolName, atUtc);
            moved = after != before;
            s_states[terminalId] = after;
        }
        if (moved) Changed?.Invoke(terminalId);
    }

    /// <summary>A message was delivered: the target works on it from now (so a
    /// second message never meets the same input line).</summary>
    public static void Delivered(int terminalId, DateTime atUtc)
    {
        lock (s_gate) s_states[terminalId] = new AgentStateInfo(AgentState.Working, "a message", atUtc, null);
        Changed?.Invoke(terminalId);
    }

    public static void Forget(int terminalId)
    {
        lock (s_gate) s_states.Remove(terminalId);
    }

    /// <summary>Tests only.</summary>
    internal static void Clear()
    {
        lock (s_gate) s_states.Clear();
    }
}

/// <summary>The owner's switch "Agents may message terminals" - ships OFF (off = the four tools refuse).</summary>
static class AgentMessagingSettings
{
    private static readonly object s_gate = new();
    private static string _file = "";
    private static bool? _enabled;

    public static event Action? Changed;

    public static void Initialize(string dataDirectory)
    {
        lock (s_gate)
        {
            _file = Path.Combine(dataDirectory, "agent-messaging.json");
            _enabled = null;
        }
    }

    public static bool Enabled
    {
        get
        {
            lock (s_gate)
            {
                if (_enabled is { } known) return known;
                _enabled = false;
                try
                {
                    if (_file.Length > 0 && File.Exists(_file)
                        && JsonDocument.Parse(File.ReadAllText(_file)).RootElement.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True)
                        _enabled = true;
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("agent-messaging.json: " + ex.Message); }
                return _enabled.Value;
            }
        }
        set
        {
            lock (s_gate)
            {
                _enabled = value;
                try
                {
                    if (_file.Length > 0)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                        File.WriteAllText(_file, JsonSerializer.Serialize(new { enabled = value }));
                    }
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("agent-messaging.json: " + ex.Message); }
            }
            Changed?.Invoke();
        }
    }
}
