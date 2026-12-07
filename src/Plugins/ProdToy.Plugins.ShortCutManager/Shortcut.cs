using System.Text.Json.Serialization;

namespace ProdToy.Plugins.ShortCutManager;

enum LauncherMode
{
    WindowsTerminal,
    CmdWindow,
}

/// <summary>
/// Which shell interprets the setup steps + command line.
///   <see cref="Cmd"/> → cmd.exe; env vars use <c>set VAR=value</c>.
///   <see cref="PowerShell"/> → Windows PowerShell; env vars use
///   <c>$env:VAR = "value"</c>.
/// Defaults to <see cref="Cmd"/> so shortcuts saved before this field
/// existed keep their historical cmd behavior.
/// </summary>
enum LaunchShell
{
    Cmd,
    PowerShell,
}

/// <summary>
/// Where a Windows Terminal-launched shortcut should open:
///   <see cref="NewWindow"/> → a brand-new WT window (the historical default,
///   passes no -w flag so WT uses its own new-window behavior).
///   <see cref="ExistingWindow"/> → reuse the active/last-focused WT window as
///   a new tab. Maps to <c>wt.exe -w 0 …</c>.
/// Only consulted when <see cref="Shortcut.LauncherMode"/> is
/// <see cref="LauncherMode.WindowsTerminal"/>.
/// </summary>
enum WtWindowTarget
{
    NewWindow,
    ExistingWindow,
}

/// <summary>
/// Where a terminal-kind shortcut runs when it is started from the
/// Consolidated Launcher:
///   <see cref="Log"/> → captured, its lines go to the bottom log tab (the
///   historical behavior, and what a shortcut saved before this field gets).
///   <see cref="TerminalTab"/> → a real terminal in a tab on the right side,
///   kept alive by the terminal holder process.
///   <see cref="Outside"/> → its own window (Windows Terminal / cmd), as the
///   Shortcuts list starts it.
/// Other launch surfaces (Shortcuts list, desktop links, Explorer menu) ignore
/// it and always open outside.
/// </summary>
enum RunsIn
{
    Log,
    TerminalTab,
    Outside,
}

/// <summary>
/// One named alternate argument set for a shortcut. The shortcut's own
/// <see cref="Shortcut.Args"/> is always the default; these are extra choices
/// offered by the launch-options pickers (Shortcuts row "▾", Consolidated
/// Launcher "Args ▾") — e.g. "watch" → "watch run", "Release" → "run -c Release".
/// </summary>
sealed record ArgVariant
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("args")]
    public string Args { get; init; } = "";
}

/// <summary>Reads / writes <see cref="RunsIn"/> as a word ("log", "terminalTab",
/// "outside"). Anything else — a number, a word from a newer version — reads as
/// <see cref="RunsIn.Log"/> so one odd value never empties the whole list.</summary>
sealed class RunsInJsonConverter : JsonConverter<RunsIn>
{
    public override RunsIn Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        if (reader.TokenType == System.Text.Json.JsonTokenType.String)
            return Parse(reader.GetString());
        reader.Skip();
        return RunsIn.Log;
    }

    public override void Write(System.Text.Json.Utf8JsonWriter writer, RunsIn value, System.Text.Json.JsonSerializerOptions options)
        => writer.WriteStringValue(ToWord(value));

    internal static RunsIn Parse(string? word) => (word ?? "").Trim().ToLowerInvariant() switch
    {
        "terminaltab" => RunsIn.TerminalTab,
        "outside" => RunsIn.Outside,
        _ => RunsIn.Log,
    };

    internal static string ToWord(RunsIn value) => value switch
    {
        RunsIn.TerminalTab => "terminalTab",
        RunsIn.Outside => "outside",
        _ => "log",
    };
}

/// <summary>
/// A saved "launch a CLI in a specific project" shortcut. Persisted as JSON in
/// the plugin's data directory (shortcuts.json). Fields are all back-compat —
/// omitting any field in the JSON produces the default. JSON property names
/// preserve the historical "claude" prefix where present so shortcuts saved
/// under the ClaudeIntegration plugin keep loading unchanged.
/// </summary>
sealed record Shortcut
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    /// <summary>
    /// Launch profile id — selects the binary invoked by the launcher and
    /// the hint/defaults shown in the edit form. Defaults to "claude" so
    /// shortcuts saved before this field existed keep their behavior.
    /// </summary>
    [JsonPropertyName("profile")]
    public string Profile { get; init; } = "claude";

    [JsonPropertyName("workingDirectory")]
    public string WorkingDirectory { get; init; } = "";

    // JSON property name stays "claudeArgs" for back-compat with existing
    // shortcut data; the C# property is the generic "Args".
    [JsonPropertyName("claudeArgs")]
    public string Args { get; init; } = "--dangerously-skip-permissions --continue";

    /// <summary>
    /// Optional shell statements run before the main command, one per line.
    /// They execute in the same shell session as the command, so env-var
    /// assignments stick for the command that follows. Syntax follows the
    /// selected <see cref="Shell"/>: cmd → <c>set VAR=value</c>, PowerShell →
    /// <c>$env:VAR = "value"</c>. Empty = no setup steps. Existing JSON
    /// without this field loads as "" (back-compat).
    /// </summary>
    [JsonPropertyName("setupSteps")]
    public string SetupSteps { get; init; } = "";

    /// <summary>
    /// Which shell runs <see cref="SetupSteps"/> + the command. Drives both
    /// the launcher (cmd <c>/k</c> vs <c>powershell -NoExit</c>) and the
    /// syntax of the setup steps. Defaults to <see cref="LaunchShell.Cmd"/>
    /// for back-compat. Serialized as an int (no string-enum converter).
    /// </summary>
    [JsonPropertyName("shell")]
    public LaunchShell Shell { get; init; } = LaunchShell.Cmd;

    /// <summary>Windows Terminal profile name, e.g. "Command Prompt". Empty = wt default.</summary>
    [JsonPropertyName("wtProfile")]
    public string WtProfile { get; init; } = "Command Prompt";

    [JsonPropertyName("launcherMode")]
    public LauncherMode LauncherMode { get; init; } = LauncherMode.WindowsTerminal;

    /// <summary>
    /// For WindowsTerminal launcher only — whether to reuse an existing WT
    /// window (new tab) or open a brand-new window. Defaults to NewWindow for
    /// back-compat with shortcuts saved before this field existed.
    /// </summary>
    [JsonPropertyName("wtWindowTarget")]
    public WtWindowTarget WtWindowTarget { get; init; } = WtWindowTarget.NewWindow;

    /// <summary>
    /// Optional named window / "tab group" for WT. Only consulted when
    /// <see cref="WtWindowTarget"/> is ExistingWindow. Empty = use wt's
    /// most-recent window (<c>-w 0</c>). Non-empty = <c>-w &lt;name&gt;</c>,
    /// which routes the tab into a specific named window (creating it if it
    /// doesn't exist yet) so related shortcuts cluster together.
    /// </summary>
    [JsonPropertyName("wtWindowName")]
    public string WtWindowName { get; init; } = "";

    /// <summary>
    /// Optional custom title for the launched tab/window. Empty string means
    /// "don't rename" — the terminal keeps its default title. Passed to
    /// <c>wt.exe</c> as <c>--title</c>, or prepended as <c>title ...</c> on
    /// the cmd fallback.
    /// </summary>
    [JsonPropertyName("windowTitle")]
    public string WindowTitle { get; init; } = "";

    /// <summary>
    /// Optional keystroke string dispatched via <c>SendKeys.SendWait</c> after
    /// launch. Use this for apps that reset the tab title on startup (e.g.
    /// claude) — you can send the keybinding that re-applies your title.
    /// Empty = do nothing. Syntax matches <see cref="SendKeys"/>: {ENTER},
    /// {TAB}, ^+p for Ctrl+Shift+P, etc.
    /// </summary>
    [JsonPropertyName("postLaunchSendKeys")]
    public string PostLaunchSendKeys { get; init; } = "";

    /// <summary>
    /// Delay in milliseconds before dispatching
    /// <see cref="PostLaunchSendKeys"/>. Gives the terminal + app time to
    /// finish starting so the keystrokes land in the right window.
    /// </summary>
    [JsonPropertyName("postLaunchDelayMs")]
    public int PostLaunchDelayMs { get; init; } = 3000;

    [JsonPropertyName("requireAdmin")]
    public bool RequireAdmin { get; init; }

    /// <summary>
    /// When true, the Consolidated Launcher's "Stop All" (and Launch-All cleanup)
    /// skips this shortcut, leaving its process running. For always-on support
    /// tools (a mock server, DB, tunnel) launched once alongside the app under
    /// development. The row's own ■ Stop button still stops it explicitly.
    /// Default false (back-compat).
    /// </summary>
    [JsonPropertyName("excludeFromStopAll")]
    public bool ExcludeFromStopAll { get; init; }

    /// <summary>
    /// When true, this shortcut is not shown as a row in the Consolidated Launcher
    /// (it isn't a capturable long-running process — e.g. a Claude CLI session, a
    /// URL, or a Visual Studio solution). Default false. Group/single launch are
    /// unaffected.
    /// </summary>
    [JsonPropertyName("excludeFromConsolidated")]
    public bool ExcludeFromConsolidated { get; init; }

    /// <summary>
    /// Extra named argument sets offered by the launch-options pickers.
    /// <see cref="Args"/> is always the default; empty list = no picker shown.
    /// Existing JSON without this field loads as an empty list (back-compat).
    /// </summary>
    [JsonPropertyName("argVariants")]
    public List<ArgVariant> ArgVariants { get; init; } = new();

    /// <summary>
    /// Where the Consolidated Launcher runs this shortcut. Stored as text;
    /// JSON without the field (or with an unknown word) loads as
    /// <see cref="RunsIn.Log"/>, the behavior before the field existed.
    /// </summary>
    [JsonPropertyName("runsIn")]
    [JsonConverter(typeof(RunsInJsonConverter))]
    public RunsIn RunsIn { get; init; } = RunsIn.Log;

    /// <summary>
    /// Whether agents in other terminal tabs may send to it and read it (the
    /// Consolidated Launcher's agent messages). Missing in the file = yes.
    /// </summary>
    [JsonPropertyName("takesMessages")]
    public bool TakesMessages { get; init; } = true;

    /// <summary>
    /// When true, the plugin registers a Windows Explorer right-click verb
    /// scoped to <see cref="WorkingDirectory"/>: right-clicking inside that
    /// folder shows a "Run …" menu item that launches this shortcut. Off
    /// by default — opt-in per shortcut so the shell stays clean.
    /// </summary>
    [JsonPropertyName("showInExplorerContextMenu")]
    public bool ShowInExplorerContextMenu { get; init; }

    /// <summary>
    /// When true, the plugin maintains a <c>.lnk</c> on the user's Desktop
    /// that launches this shortcut (same as clicking Launch in the
    /// Shortcuts window). The .lnk is created on save, refreshed on rename,
    /// and deleted when this flag is turned off or the shortcut is deleted.
    /// </summary>
    [JsonPropertyName("addToDesktop")]
    public bool AddToDesktop { get; init; }

    /// <summary>
    /// Filename (without extension) used for the desktop .lnk when
    /// <see cref="AddToDesktop"/> is on. Set by the edit form — defaults
    /// to "&lt;directory-name&gt; &lt;profile-display-name&gt;" the first
    /// time the user picks a directory / profile, but the user can override.
    /// Mandatory when <see cref="AddToDesktop"/> is on.
    /// </summary>
    [JsonPropertyName("desktopShortcutName")]
    public string DesktopShortcutName { get; init; } = "";

    /// <summary>
    /// Optional URL the Group Launcher pings to surface a live/down health
    /// indicator per row. Typical use: an HTTP server the launched command
    /// exposes (e.g. <c>http://localhost:5000</c> for <c>dotnet run</c> on an
    /// ASP.NET project). Empty = no probe.
    /// </summary>
    [JsonPropertyName("statusUrl")]
    public string StatusUrl { get; init; } = "";

    /// <summary>
    /// Per-probe timeout (seconds) for the Group Launcher's
    /// <see cref="StatusUrl"/> health check. Defaults to 5 — long enough for an
    /// HTTPS dev server doing server-side rendering, short enough that a dead
    /// target is flagged quickly. Clamped to 1–120 when used. Existing JSON
    /// without this field loads as 5.
    /// </summary>
    [JsonPropertyName("statusTimeoutSeconds")]
    public int StatusTimeoutSeconds { get; init; } = 5;

    /// <summary>
    /// Home/landing URL the auto-login flow opens first, reusing the cached
    /// cookies from the per-shortcut browser profile. After a successful
    /// sign-in the browser is also navigated back here. Not related to
    /// <see cref="StatusUrl"/>, which is purely the Group Launcher's
    /// liveness probe. Empty = auto-login is skipped.
    /// </summary>
    [JsonPropertyName("homeUrl")]
    public string HomeUrl { get; init; } = "";

    /// <summary>
    /// Sign-in page URL. When opening <see cref="HomeUrl"/> redirects here (or a
    /// login form is detected), the auto-login fills the credentials here, submits,
    /// and waits to be returned to the home page — caching cookies for next time.
    /// Empty = detect/fill the login form on whatever page loads after Home URL.
    /// </summary>
    [JsonPropertyName("loginUrl")]
    public string LoginUrl { get; init; } = "";

    /// <summary>
    /// When true, the launcher kicks off a Playwright session that opens
    /// <see cref="HomeUrl"/> (cached cookies first) and, if needed, signs in at
    /// <see cref="LoginUrl"/> with <see cref="LoginUsername"/> +
    /// <see cref="LoginPasswordEncrypted"/> so the browser is ready for the user.
    /// Requires a home target (HomeUrl or StatusUrl) to be set.
    /// </summary>
    [JsonPropertyName("autoLoginEnabled")]
    public bool AutoLoginEnabled { get; init; }

    /// <summary>
    /// Optional Playwright locator that resolves to an element only visible
    /// when the user is signed in (e.g. <c>text=Mina sidor</c>,
    /// <c>a[href*='/logout']</c>, <c>[data-testid='user-menu']</c>). Used by
    /// <see cref="AutoLoginRunner"/>'s detection step when the home URL
    /// renders for anonymous users too. Empty = fall back to the URL +
    /// visible-password-field heuristic. Accepts any Playwright selector
    /// syntax: CSS, <c>text=</c>, <c>role=</c>, etc.
    /// </summary>
    [JsonPropertyName("loggedInSelector")]
    public string LoggedInSelector { get; init; } = "";

    [JsonPropertyName("loginUsername")]
    public string LoginUsername { get; init; } = "";

    /// <summary>
    /// Base64 of the DPAPI-protected password bytes (CurrentUser scope).
    /// Decryptable only by the same Windows user on the same machine —
    /// safe to ship alongside the per-envId data folder because that's
    /// already machine-local.
    /// </summary>
    [JsonPropertyName("loginPasswordEncrypted")]
    public string LoginPasswordEncrypted { get; init; } = "";

    [JsonPropertyName("notes")]
    public string Notes { get; init; } = "";

    /// <summary>
    /// Slash-separated folder path for organizing shortcuts in the list UI.
    /// Empty string = root. Examples: "Work", "Work/Backend", "Personal/Pi Projects".
    /// Existing JSON without this field loads with an empty string (back-compat).
    /// </summary>
    [JsonPropertyName("folderPath")]
    public string FolderPath { get; init; } = "";

    [JsonPropertyName("createdAt")]
    public DateTime CreatedAt { get; init; } = DateTime.Now;

    [JsonPropertyName("updatedAt")]
    public DateTime? UpdatedAt { get; init; }

    [JsonPropertyName("lastLaunchedAt")]
    public DateTime? LastLaunchedAt { get; init; }

    [JsonPropertyName("launchCount")]
    public int LaunchCount { get; init; }
}
