using System.Text.Json.Nodes;
using ProdToy.Sdk;

namespace ProdToy.Plugins.ShortCutManager;

/// <summary>
/// MCP tool registrations for the Shortcuts plugin — the plugin-owned
/// descriptors (names, schemas, help text) that the host aggregates into the
/// MCP server's tools/list and the mcp-info guide. Handlers delegate to
/// <see cref="LauncherRpc"/> (Consolidated Launcher verbs) and
/// <see cref="ShortcutRpc"/> (saved-shortcut CRUD/launch).
/// </summary>
static class ShortcutMcpTools
{
    private const string LauncherSection = "Consolidated Launcher";
    private const string ShortcutSection = "Shortcuts";
    private const string MessagesSection = "Terminal tabs: agent messages";

    private static readonly (string Name, string Type, string Desc, bool Required) TargetArg =
        ("target", "string", "The terminal tab: its shortcut's name (or id), as launcher_terminal_list shows it.", true);

    /// <summary>The rules every agent must know (point B of the feature): in the help of all four tools.</summary>
    private const string MessageRules =
        "Rules: (1) Every sent text arrives inside a tag that names the sending terminal - ProdToy fills it, never the caller; " +
        "a call from outside a terminal tab is marked \"outside\". (2) A person's typing wins: while the person has an unfinished " +
        "line in the target, the message waits up to 60 s, then it is delivered or the tool answers \"not delivered\". " +
        "(3) A message is delivered ONLY when the target stands at its normal input line - NEVER while it shows a permission " +
        "question, a yes / no question or a menu (those are answered by a person only); when the state is not known for sure, " +
        "nothing is delivered. (4) Switched off by default: \"Agents may message terminals\" in the Consolidated Launcher; a " +
        "shortcut set to \"Takes messages: No\" is never sent to or read. (5) Nothing sent or read is stored; the Launcher tab " +
        "gets one line per delivery (time, from, to, size).";

    private static readonly (string Name, string Type, string Desc, bool Required) FolderArg =
        ("folder", "string",
         "Shortcut folder to target (e.g. \"Work/Backend\" or just the leaf \"Backend\"). " +
         "Optional when only one folder exists or one launcher window is open.", false);

    private static readonly (string Name, string Type, string Desc, bool Required) NameArg =
        ("name", "string", "The shortcut's name (or id).", true);

    private static readonly (string Name, string Type, string Desc, bool Required) ArgsSetArg =
        ("argsSet", "string",
         "Name of a configured argument set to launch with (see argVariants in shortcut_list). " +
         "Omit or \"Default\" = the shortcut's normal args.", false);

    // Rendered as an array of {name, args} objects by Schema().
    private static readonly (string Name, string Type, string Desc, bool Required) ArgVariantsArg =
        ("argVariants", "variants",
         "Extra named argument sets offered by the launch-options pickers, e.g. " +
         "[{\"name\":\"watch\",\"args\":\"watch run\"},{\"name\":\"Release\",\"args\":\"run -c Release\"}]. " +
         "The shortcut's args field is always the \"Default\" set.", false);

    public static List<IDisposable> RegisterAll(IPluginContext ctx)
    {
        var host = ctx.Host;
        var regs = new List<IDisposable>
        {
            // ── Consolidated Launcher: folder-wide ──
            host.RegisterMcpTool(new McpTool("launcher_restart_all",
                "Stop all processes in a ProdToy Consolidated Launcher folder, wait for them to exit, then launch " +
                "them all again. Use this after making code changes to restart the apps under development.",
                Schema(FolderArg), LauncherSection,
                "Launching is asynchronous — poll launcher_status until every shortcut reports \"Running\" " +
                "(and healthy urlHealth) before testing. Shortcuts marked 'Keep running on Stop All' are not stopped."),
                cmd => LauncherRpc.HandleAsync(ctx, "restart-all", cmd)),

            host.RegisterMcpTool(new McpTool("launcher_launch_all",
                "Launch every shortcut in a ProdToy Consolidated Launcher folder. Does not stop already-running " +
                "processes first — prefer launcher_restart_all after code changes.",
                Schema(FolderArg), LauncherSection,
                "Launching is asynchronous — poll launcher_status for progress."),
                cmd => LauncherRpc.HandleAsync(ctx, "launch-all", cmd)),

            host.RegisterMcpTool(new McpTool("launcher_stop_all",
                "Stop all running processes in a ProdToy Consolidated Launcher folder. Shortcuts marked " +
                "'Keep running on Stop All' are left running.",
                Schema(FolderArg), LauncherSection),
                cmd => LauncherRpc.HandleAsync(ctx, "stop-all", cmd)),

            host.RegisterMcpTool(new McpTool("launcher_status",
                "Live status of a ProdToy Consolidated Launcher folder: per-shortcut state " +
                "(Running/Stopped/Building/Exited/Failed), pid, memory, uptime, and Status-URL health.",
                Schema(FolderArg), LauncherSection,
                "Reports live process state only while the launcher window is open (it never force-opens one)."),
                cmd => LauncherRpc.HandleAsync(ctx, "status", cmd)),

            host.RegisterMcpTool(new McpTool("launcher_folders",
                "List the ProdToy shortcut folders that can be controlled (name + shortcut count + whether a " +
                "launcher window is open). Use when a folder name is needed for the other launcher tools.",
                null, LauncherSection),
                cmd => LauncherRpc.HandleAsync(ctx, "folders", cmd)),

            // ── Consolidated Launcher: single row ──
            host.RegisterMcpTool(new McpTool("launcher_launch_one",
                "Launch a single shortcut in the Consolidated Launcher (a unique shortcut name needs no folder).",
                Schema(NameArg, ArgsSetArg, FolderArg), LauncherSection),
                cmd => LauncherRpc.HandleAsync(ctx, "launch-one", cmd)),

            host.RegisterMcpTool(new McpTool("launcher_stop_one",
                "Stop a single shortcut's process in the Consolidated Launcher (works even for 'Keep running on " +
                "Stop All' shortcuts — this is the explicit per-row stop).",
                Schema(NameArg, FolderArg), LauncherSection),
                cmd => LauncherRpc.HandleAsync(ctx, "stop-one", cmd)),

            host.RegisterMcpTool(new McpTool("launcher_restart_one",
                "Stop then relaunch a single shortcut in the Consolidated Launcher. Use after editing only that " +
                "app's code.",
                Schema(NameArg, ArgsSetArg, FolderArg), LauncherSection,
                "Asynchronous — poll launcher_status."),
                cmd => LauncherRpc.HandleAsync(ctx, "restart-one", cmd)),

            host.RegisterMcpTool(new McpTool("launcher_logs",
                "Read the tail of a shortcut's console output (stdout/stderr) from the current Consolidated " +
                "Launcher session — build errors, runtime exceptions, request logs.",
                Schema(NameArg,
                    ("lines", "integer", "How many trailing lines to return (default 100, max 2000).", false),
                    FolderArg), LauncherSection,
                "stderr lines are prefixed with \"[err] \". Logs exist only while the launcher window is open " +
                "and only for shortcuts that produced output this session."),
                cmd => LauncherRpc.HandleAsync(ctx, "logs", cmd)),

            // ── Saved shortcuts (any profile) ──
            host.RegisterMcpTool(new McpTool("shortcut_list",
                "List the user's saved ProdToy shortcuts (all profiles — terminal commands, URLs, Visual Studio " +
                "solutions) with folder, profile, command, working directory, URLs, flags, and argument sets.",
                Schema(("folder", "string", "Only list this folder (full path or leaf name).", false)),
                ShortcutSection),
                ShortcutRpc.ListAsync),

            host.RegisterMcpTool(new McpTool("shortcut_launch",
                "Launch any saved shortcut exactly as its Launch button would: terminal profiles open Windows " +
                "Terminal/cmd, URL profiles open the browser, solution profiles open Visual Studio.",
                Schema(NameArg, ArgsSetArg,
                    ("folder", "string", "Disambiguate when the name exists in several folders.", false)),
                ShortcutSection),
                ShortcutRpc.LaunchAsync),

            host.RegisterMcpTool(new McpTool("shortcut_create",
                "Create a new saved shortcut.",
                Schema(NameArg,
                    ("profile", "string", "Launch profile id (default \"custom\"). Common: claude, custom, vssln, url.", false),
                    ("args", "string", "Profile arguments: the command line (custom), CLI args (claude; default \"--permission-mode auto --continue\"), URL (url), or .sln path (vssln).", false),
                    ("workingDirectory", "string", "Required for terminal profiles; the directory to run in.", false),
                    ("folder", "string", "Folder path to file it under (created if new). Default: root.", false),
                    ArgVariantsArg),
                ShortcutSection,
                "Fails when a shortcut with the same name already exists in the target folder."),
                ShortcutRpc.CreateAsync),

            host.RegisterMcpTool(new McpTool("shortcut_update",
                "Edit an existing shortcut: rename, change args/working directory/profile, move to another " +
                "folder, set status/home URLs, notes, launcher flags, or replace its argument sets. Only the " +
                "fields you pass change.",
                Schema(NameArg,
                    ("newName", "string", "Rename the shortcut.", false),
                    ("profile", "string", "Change the launch profile id.", false),
                    ("args", "string", "New default arguments (the \"Default\" launch option).", false),
                    ("workingDirectory", "string", "New working directory (must exist).", false),
                    ("folder", "string", "Move to this folder path (created if new; empty string = root).", false),
                    ("setupSteps", "string", "Shell lines run before the command (one per line).", false),
                    ("statusUrl", "string", "Health-probe URL for the Consolidated Launcher.", false),
                    ("homeUrl", "string", "Home/landing URL opened in the preview.", false),
                    ("notes", "string", "Free-text notes.", false),
                    ("keepRunningOnStopAll", "boolean", "Skip this shortcut on Stop All.", false),
                    ("ignoreInConsolidated", "boolean", "Hide this shortcut from the Consolidated Launcher.", false),
                    ArgVariantsArg),
                ShortcutSection,
                "argVariants replaces the entire list — pass every set you want to keep; [] clears them."),
                ShortcutRpc.UpdateAsync),

            host.RegisterMcpTool(new McpTool("shortcut_delete",
                "Delete a saved shortcut by name (or id). Permanent — confirm with the user before deleting " +
                "anything you did not create yourself.",
                Schema(NameArg, ("folder", "string", "Disambiguate when the name exists in several folders.", false)),
                ShortcutSection),
                ShortcutRpc.DeleteAsync),

            // ── Terminal tabs: agents message each other (send / read / wait, plus list) ──
            host.RegisterMcpTool(new McpTool("launcher_terminal_list",
                "List the terminal tabs that run in ProdToy's terminal holder - name, folder, state (working / waiting for you / " +
                "done / ended), pid, uptime, and whether each takes messages. Call it first to know whom you can reach.",
                Schema(), MessagesSection, MessageRules),
                Terminal.AgentMessenger.ListAsync),

            host.RegisterMcpTool(new McpTool("launcher_terminal_send",
                $"Send a text to another terminal tab (an agent there gets it as its next prompt). It arrives as one block inside a " +
                $"tag that names you, then Enter. At most {Terminal.AgentMessageRules.SendMax} characters. Delivered only when the " +
                "target stands at its input line; afterwards call launcher_terminal_wait instead of asking \"are you done?\" in a loop.",
                Schema(TargetArg, ("text", "string", "The message (several lines arrive as one block).", true)),
                MessagesSection, MessageRules),
                Terminal.AgentMessenger.SendAsync),

            host.RegisterMcpTool(new McpTool("launcher_terminal_read",
                $"Read the last lines of another terminal tab's screen and scroll back as plain text (no colours). Default " +
                $"{Terminal.AgentMessageRules.ReadDefaultLines} lines, at most {Terminal.AgentMessageRules.ReadMaxLines} lines / " +
                $"{Terminal.AgentMessageRules.ReadMaxChars} characters. Works also when its tab is not open in the window.",
                Schema(TargetArg, ("lines", "integer", "How many of the last lines (default 100, max 400).", false)),
                MessagesSection, MessageRules),
                Terminal.AgentMessenger.ReadAsync),

            host.RegisterMcpTool(new McpTool("launcher_terminal_wait",
                $"Wait until another terminal tab is done (back at its input line), waits for a person (a permission or a question), " +
                $"or ended - or until the timeout (default {Terminal.AgentMessageRules.WaitDefaultSeconds} s, max " +
                $"{Terminal.AgentMessageRules.WaitMaxSeconds} s). Returns the state and the reason; a state of a non-Claude terminal " +
                "is only a guess (a quiet screen) and says so.",
                Schema(TargetArg, ("seconds", "integer", "Timeout in seconds (default 300, max 600).", false)),
                MessagesSection, MessageRules),
                Terminal.AgentMessenger.WaitAsync),
        };
        return regs;
    }

    private static string Schema(params (string Name, string Type, string Desc, bool Required)[] props)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var p in props)
        {
            // Pseudo-type "variants" → array of {name, args} objects (ArgVariantsArg).
            JsonObject prop = p.Type == "variants"
                ? new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = p.Desc,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["name"] = new JsonObject { ["type"] = "string" },
                            ["args"] = new JsonObject { ["type"] = "string" },
                        },
                        ["required"] = new JsonArray("name"),
                    },
                }
                : new JsonObject { ["type"] = p.Type, ["description"] = p.Desc };
            properties[p.Name] = prop;
            if (p.Required) required.Add(p.Name);
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
        }.ToJsonString();
    }
}
