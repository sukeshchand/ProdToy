using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace ProdToy;

static class Program
{
    private const string MutexName = "ProdToy_SingleInstance_Mutex";
    internal const string PipeName = "ProdToy_Pipe";
    internal const string RpcPipeName = "ProdToy_RpcPipe";

    [STAThread]
    static void Main(string[] args)
    {
        // Self-description verbs, handled before anything else so a user (or a
        // Claude instance probing the exe) can discover its capabilities
        // without ever launching the app or triggering a dialog.
        //   mcp-info → the full MCP integration guide (registration command,
        //              every tool, workflow, CLI equivalents).
        //   --help   → short CLI usage pointing at mcp-info.
        if (args.Length > 0 && args[0].ToLowerInvariant() is "mcp-info" or "--mcp-info" or "mcp-help")
        {
            WriteConsoleLine(McpServerMode.BuildInfoDocument());
            return;
        }
        if (args.Length > 0 && args[0].ToLowerInvariant() is "--help" or "-h" or "/?" or "help")
        {
            WriteConsoleLine(BuildCliUsage());
            return;
        }

        // MCP stdio server mode: `ProdToy.exe --mcp` is registered as an MCP
        // server in Claude Code (stdin/stdout JSON-RPC). It never touches
        // WinForms or the single-instance mutex — it's a thin bridge that
        // forwards tool calls to the running host over the RPC pipe.
        if (args.Length > 0 && string.Equals(args[0], "--mcp", StringComparison.OrdinalIgnoreCase))
        {
            McpServerMode.Run();
            return;
        }

        // `ProdToy.exe launcher <verb> [--folder <name>]` — request/response CLI
        // for the Consolidated Launcher (stop-all / launch-all / restart-all /
        // status / folders). Prints the JSON response to the invoking console.
        if (args.Length > 0 && string.Equals(args[0], "launcher", StringComparison.OrdinalIgnoreCase))
        {
            Environment.ExitCode = RunLauncherCli(args);
            return;
        }

        // Generic RPC escape hatch: `ProdToy.exe --rpc <command> [--payload <json>]`.
        if (args.Length > 1 && string.Equals(args[0], "--rpc", StringComparison.OrdinalIgnoreCase))
        {
            string? rpcPayload = null;
            for (int i = 2; i < args.Length - 1; i++)
                if (string.Equals(args[i], "--payload", StringComparison.OrdinalIgnoreCase))
                    rpcPayload = args[i + 1];
            Environment.ExitCode = RunRpcCli(args[1], rpcPayload);
            return;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Error("Unhandled domain exception", e.ExceptionObject as Exception);
        Application.ThreadException += (_, e) =>
            Log.Error("Unhandled UI thread exception", e.Exception);

        // --dev: bypass install/registry gates and load plugins from build outputs.
        // Check this before any other arg handling so every code path honors it.
        if (args.Any(a => string.Equals(a, "--dev", StringComparison.OrdinalIgnoreCase)))
        {
            DevMode.Enable();
            args = args.Where(a => !string.Equals(a, "--dev", StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        // No arguments → run if installed, otherwise point user at the installer.
        if (args.Length == 0)
        {
            if (DevMode.IsEnabled || (AppRegistry.IsRegistered() && IsRunningFromInstallDir()))
            {
                RunInstalledInstance();
            }
            else
            {
                ShowInstallerRequiredMessage();
            }
            return;
        }

        // Phase 5: generic envelope args are the only CLI shape the host
        // recognizes. Claude-specific flags (--title/--message/--session-id/
        // --save-question) are handled entirely by the plugin via its
        // registered pipe commands (claude.notify / claude.save-question).
        string? envelopeCommand = null;
        string? envelopePayload = null;
        string? envelopePayloadFile = null;
        string? cmCwd = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--command" when i + 1 < args.Length:
                    envelopeCommand = args[++i];
                    break;
                case "--payload" when i + 1 < args.Length:
                    envelopePayload = args[++i];
                    break;
                case "--payload-file" when i + 1 < args.Length:
                    envelopePayloadFile = args[++i];
                    break;
                case "--plugin" when i + 1 < args.Length:
                    // Reserved for future multi-plugin routing; currently informational.
                    _ = args[++i];
                    break;
                case "--cm-cwd" when i + 1 < args.Length:
                    // Helper for shell context-menu invocations: Windows
                    // expands "%V" (the active folder) cleanly as a CLI arg
                    // but it can't be embedded inside a JSON literal because
                    // a path's backslashes break JSON escaping. We accept it
                    // as a separate arg and assemble the payload here.
                    cmCwd = args[++i];
                    break;
            }
        }

        // Auto-build payload from --cm-cwd when no explicit payload was
        // given. The result is the equivalent of --payload {"cwd":"..."}.
        if (envelopePayload == null && envelopePayloadFile == null && cmCwd != null)
        {
            string escaped = cmCwd.Replace("\\", "\\\\").Replace("\"", "\\\"");
            envelopePayload = "{\"cwd\":\"" + escaped + "\"}";
        }

        if (string.IsNullOrEmpty(envelopeCommand))
        {
            // No recognized args — treat like a no-arg launch.
            if (DevMode.IsEnabled || (AppRegistry.IsRegistered() && IsRunningFromInstallDir()))
                RunInstalledInstance();
            else
                ShowInstallerRequiredMessage();
            return;
        }

        string? payloadJson = envelopePayload;
        if (payloadJson == null && envelopePayloadFile != null
            && File.Exists(envelopePayloadFile) && IsPathSafe(envelopePayloadFile))
        {
            payloadJson = File.ReadAllText(envelopePayloadFile, Encoding.UTF8);
            // A terminal tab's state hook writes one file per call: read once, then gone.
            if (Path.GetFileName(envelopePayloadFile).StartsWith("prodtoy_state_", StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(envelopePayloadFile); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("state payload file: " + ex.Message); }
            }
        }

        using var envelopeMutex = new Mutex(true, MutexName, out bool isFirstForEnvelope);
        if (!isFirstForEnvelope)
        {
            SendEnvelopeToPipe(envelopeCommand, payloadJson);
            return;
        }

        // No host running — start one and deliver the envelope once it's up.
        Application.Run(new PopupAppContext(envelopeCommand, payloadJson));
    }

    /// <summary>
    /// Shown when the host exe is launched from outside its install dir and no
    /// registry entry exists. Setup lives in ProdToySetup.exe now — direct the
    /// user there rather than trying to self-install.
    /// </summary>
    private static void ShowInstallerRequiredMessage()
    {
        MessageBox.Show(
            "ProdToy is not installed on this machine.\n\n" +
            "Please run ProdToySetup.exe to install.",
            "ProdToy",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private static void RunInstalledInstance()
    {
        using var mutex = new Mutex(true, MutexName, out bool isNew);
        if (!isNew)
        {
            // Already running — tell existing instance to bring itself to front
            SendToPipe("ProdToy", "ProdToy is ready.", NotificationType.Info);
            return;
        }

        Log.Info($"ProdToy v{AppVersion.Current} starting{(DevMode.IsEnabled ? " (dev mode)" : "")}");

        // Sweep exe files the updater renamed aside (Phase 2 rename-swap —
        // they were locked by --mcp bridge processes at update time). Delete
        // fails while such a process still runs from one; the next start gets it.
        CleanupOldExeAsides();

        // Keep the Apps & Features DisplayVersion in sync with the running exe.
        // After an auto-update swap, this refreshes the value so "Installed updates"
        // in Windows Settings matches AppVersion.Current. Skip in dev mode so
        // running from the build output doesn't overwrite the installed version.
        if (!DevMode.IsEnabled)
            AppRegistry.SyncDisplayVersion();

        // Check if we just came back from an auto-update (start hidden, no welcome dialog).
        string updateMarker = Path.Combine(AppPaths.Root, "_updated.marker");
        bool justUpdated = File.Exists(updateMarker);
        if (justUpdated)
        {
            try { File.Delete(updateMarker); } catch { }
        }

        // Check if launched from setup (welcome already shown, just start hidden)
        string hiddenMarker = Path.Combine(AppPaths.Root, "_start_hidden.marker");
        bool startHidden = justUpdated || File.Exists(hiddenMarker);
        if (File.Exists(hiddenMarker))
            try { File.Delete(hiddenMarker); } catch { }

        // Phase 5: the host no longer knows about Claude chat history. On a
        // no-args launch, show a generic welcome. Plugins that care about
        // surfacing their last notification can do so from their own
        // dashboard tiles.
        string title = "ProdToy";
        string message = "No notifications yet. ProdToy will notify you here.";
        string type = NotificationType.Info;

        // If we came back from an update, the PS1 is polling for either
        // _update_ok.marker (we're healthy) or _update_fail.marker (we died
        // during init). Write the fail marker first so any crash in the
        // construction path is observable — we'll overwrite it with OK on
        // successful start, and then let the PS1's Phase 5 clean tmp.
        string okMarker = Path.Combine(AppPaths.Root, "_update_ok.marker");
        string failMarker = Path.Combine(AppPaths.Root, "_update_fail.marker");

        PopupAppContext? ctx = null;
        try
        {
            ctx = new PopupAppContext(title, message, type, startHidden: startHidden);

            if (justUpdated)
            {
                // Signal PS1 that the new host constructed successfully.
                try
                {
                    File.WriteAllText(okMarker, "");
                    Log.Info("Wrote _update_ok.marker — signalling PS1 health check");
                }
                catch (Exception ex)
                {
                    Log.Warn($"Failed to write _update_ok.marker: {ex.Message}");
                }
            }
            else
            {
                // Not a post-update run — opportunistically clean any stale tmp
                // from a previous update. Only delete when there is no
                // update-failed.log inside, so post-mortem data is preserved.
                CleanupStaleUpdateTmp();
            }
        }
        catch (Exception ex)
        {
            Log.Error("PopupAppContext construction failed", ex);
            if (justUpdated)
            {
                try { File.WriteAllText(failMarker, ex.ToString()); } catch { }
            }
            throw;
        }

        Application.Run(ctx!);
    }

    /// <summary>Best-effort delete of ProdToy.exe.old-* files left by the
    /// updater's rename-swap. A file still locked by a lingering --mcp bridge
    /// process survives until a later start.</summary>
    private static void CleanupOldExeAsides()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(AppPaths.Root, "ProdToy.exe.old-*"))
            {
                try { File.Delete(f); }
                catch (Exception ex) { Log.Warn($"Old exe cleanup ({Path.GetFileName(f)}): {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Old exe cleanup failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Removes ~/.prod-toy/tmp if it only contains successful-update leftovers.
    /// If a previous update wrote update-failed.log, the whole tmp dir is left
    /// in place so the user or support can inspect update.log for the failure.
    /// </summary>
    private static void CleanupStaleUpdateTmp()
    {
        try
        {
            if (!Directory.Exists(AppPaths.TmpDir)) return;

            string failLog = Path.Combine(AppPaths.TmpDir, "update-failed.log");
            if (File.Exists(failLog))
            {
                Log.Warn($"Previous update failed — leaving {AppPaths.TmpDir} in place for post-mortem");
                return;
            }

            Directory.Delete(AppPaths.TmpDir, recursive: true);
            Log.Info("Stale update tmp dir removed");
        }
        catch (Exception ex)
        {
            Log.Warn($"Stale tmp cleanup failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Validates that a file path is within safe directories (user profile or temp).
    /// Prevents path traversal attacks via CLI arguments.
    /// </summary>
    private static bool IsPathSafe(string filePath)
    {
        try
        {
            var fullPath = Path.GetFullPath(filePath);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var tempDir = Path.GetTempPath();
            return fullPath.StartsWith(userProfile, StringComparison.OrdinalIgnoreCase)
                || fullPath.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRunningFromInstallDir()
    {
        // In --dev mode, always treat the current location as valid so F5 from
        // Visual Studio doesn't dead-end at the "run ProdToySetup.exe" dialog.
        if (DevMode.IsEnabled) return true;
        try
        {
            var exeDir = Path.GetDirectoryName(Application.ExecutablePath) ?? "";
            return string.Equals(
                Path.GetFullPath(exeDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(AppPaths.Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void SendToPipe(string title, string message, string type, string sessionId = "", string cwd = "")
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(3000);
            var payload = JsonSerializer.Serialize(new { title, message, type, sessionId, cwd });
            var bytes = Encoding.UTF8.GetBytes(payload);
            client.Write(bytes, 0, bytes.Length);
        }
        catch (Exception ex)
        {
            Log.Warn($"SendToPipe failed: {ex.Message}");
        }
    }

    private static string BuildCliUsage()
    {
        string exe = Environment.ProcessPath ?? "ProdToy.exe";
        return $"""
            ProdToy v{AppVersion.Current} — Windows developer utility (tray app + plugins)

            Usage:
              ProdToy.exe                                       Start the app (tray)
              ProdToy.exe launcher <verb> [--folder <name>]     Control the Consolidated Launcher
                    verbs: stop-all | launch-all | restart-all | status | folders
                    (prints JSON; exit codes: 0 ok, 1 failed, 2 usage/not running)
              ProdToy.exe --mcp                                 Run as MCP stdio server for Claude Code
                    register: claude mcp add --scope user prodtoy -- "{exe}" --mcp
              ProdToy.exe mcp-info                              Print the full MCP integration guide
              ProdToy.exe --rpc <command> [--payload <json>]    Send a raw RPC pipe command
              ProdToy.exe --command <name> [--payload <json>]   Send a one-way notification envelope
              ProdToy.exe --dev                                 Dev mode (run from build output)
            """;
    }

    // ─────────────────────────── launcher CLI / RPC ───────────────────────────

    /// <summary>Maps `launcher <verb>` CLI invocations onto the RPC pipe
    /// commands registered by the Shortcuts plugin. Exit codes: 0 = ok,
    /// 1 = command reported failure, 2 = usage error or host not running.</summary>
    private static int RunLauncherCli(string[] args)
    {
        string[] verbs = { "stop-all", "launch-all", "restart-all", "status", "folders" };
        string? verb = args.Length > 1 ? args[1].ToLowerInvariant() : null;
        if (verb == null || !verbs.Contains(verb))
        {
            WriteConsoleLine(
                "Usage: ProdToy.exe launcher <stop-all|launch-all|restart-all|status|folders> [--folder <name>]");
            return 2;
        }

        string? folder = null;
        for (int i = 2; i < args.Length - 1; i++)
            if (string.Equals(args[i], "--folder", StringComparison.OrdinalIgnoreCase))
                folder = args[i + 1];

        string? payload = folder != null
            ? JsonSerializer.Serialize(new { folder })
            : null;
        return RunRpcCli($"shortcuts.launcher.{verb}", payload);
    }

    private static int RunRpcCli(string command, string? payloadJson)
    {
        string? response = TrySendRpc(command, payloadJson);
        if (response == null)
        {
            WriteConsoleLine("{\"ok\":false,\"message\":\"ProdToy is not running (RPC pipe unreachable). Start ProdToy first.\"}");
            return 2;
        }

        WriteConsoleLine(response);
        try
        {
            using var doc = JsonDocument.Parse(response);
            if (doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                return 0;
        }
        catch { }
        return 1;
    }

    /// <summary>One request/response exchange on the RPC pipe. Returns the
    /// response line, or null when the host isn't reachable. Shared by the CLI
    /// verbs above and by <see cref="McpServerMode"/>.</summary>
    internal static string? TrySendRpc(string command, string? payloadJson)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", RpcPipeName, PipeDirection.InOut);
            client.Connect(3000);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, leaveOpen: true)
            { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8,
                detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

            writer.WriteLine(JsonSerializer.Serialize(new { command, payload = payloadJson }));
            return reader.ReadLine();
        }
        catch (Exception ex)
        {
            Log.Warn($"RPC send failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>ProdToy.exe is a WinExe (no console of its own) — attach to the
    /// invoking terminal's console so CLI output lands where the user typed the
    /// command. No-op when launched without a parent console.</summary>
    private static void WriteConsoleLine(string line)
    {
        try
        {
            NativeMethods.AttachConsole(-1);   // ATTACH_PARENT_PROCESS
            Console.WriteLine(line);
        }
        catch { }
    }

    /// <summary>Sends a routed envelope {command, payload} to the running host's
    /// pipe. The host's PipeRouter dispatches to the plugin that registered
    /// the matching command name.</summary>
    internal static void SendEnvelopeToPipe(string command, string? payloadJson)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(3000);
            var envelope = JsonSerializer.Serialize(new { command, payload = payloadJson });
            var bytes = Encoding.UTF8.GetBytes(envelope);
            client.Write(bytes, 0, bytes.Length);
        }
        catch (Exception ex)
        {
            Log.Warn($"SendEnvelopeToPipe failed: {ex.Message}");
        }
    }
}
