using System.Diagnostics;
using System.Windows.Forms;
using ProdToy.Plugins.ShortCutManager.Terminal;
using ProdToy.Sdk;
using ProdToy.Term;

namespace ProdToy.Plugins.ShortCutManager;

// The terminal tabs of the Consolidated Launcher: a shortcut set to "Runs in:
// Terminal tab" runs in the terminal holder and is shown in a tab on the right
// side. This window is only a viewer — closing it ends nothing.
sealed partial class ConsolidatedLauncherForm
{
    /// <summary>One terminal this window knows, by the holder's key (the
    /// shortcut id for a row of this launcher).</summary>
    private sealed class TermTab
    {
        public required int TerminalId { get; init; }
        public required string Name { get; init; }
        public int Pid { get; init; }
        public DateTime StartedAt { get; init; }
        public bool Running { get; set; }
        /// <summary>Stop was asked here: the exit that follows is "Stopped",
        /// not a failure.</summary>
        public bool Stopping { get; set; }
    }

    /// <summary>The window, built but not shown (tests: no holder is looked
    /// for, nothing is started).</summary>
    internal static ConsolidatedLauncherForm BuildHidden(PluginTheme theme, string folderPath, List<Shortcut> shortcuts)
        => new(theme, folderPath, shortcuts);

    private readonly Dictionary<string, TermTab> _terms = new(StringComparer.Ordinal);
    private bool _terminalsHooked;

    private static bool RunsInTerminalTab(Shortcut s)
        => s.RunsIn == RunsIn.TerminalTab && !s.RequireAdmin && !ShortcutLauncher.IsUrl(s) && !ShortcutLauncher.IsOpen(s);

    private bool TerminalRunning(string id) => _terms.TryGetValue(id, out var t) && t.Running;

    private void InitTerminals()
    {
        _browserTabs.ClosingTab = OnClosingTab;
        _browserTabs.AddBarButton("Terminals ▾", 96,
            "The terminals that run in the background holder — also those with no open tab. Open or end each.",
            ShowHolderMenu);
        TerminalHub.Exited += OnTerminalExited;
        TerminalHub.HolderGone += OnHolderGone;
        _terminalsHooked = true;
        Shown += async (_, _) => await RestoreTerminalsAsync();
    }

    private void DisposeTerminals()
    {
        if (!_terminalsHooked) return;
        _terminalsHooked = false;
        TerminalHub.Exited -= OnTerminalExited;
        TerminalHub.HolderGone -= OnHolderGone;
    }

    // ───────────────────────────── start ─────────────────────────────

    private TerminalPane NewTerminalPane(string key, string name, Shortcut? s)
    {
        WtProfileDraft? profile = null;
        WtSchemeDraft? scheme = null;
        try
        {
            if (s != null && !string.IsNullOrWhiteSpace(s.WtProfile))
            {
                profile = WindowsTerminalProfiles.ReadProfile(s.WtProfile);
                if (!string.IsNullOrWhiteSpace(profile?.ColorScheme))
                    scheme = WindowsTerminalProfiles.ReadScheme(profile!.ColorScheme);
            }
        }
        catch (Exception ex) { PluginLog.Warn($"Terminal look: {ex.Message}"); }

        var pane = new TerminalPane(_theme, name, TerminalLook.From(profile, scheme, _theme));
        pane.RunAgainRequested += () => { if (s != null) LaunchOne(s.Id); };
        pane.PopOutRequested += () => PopOut(key, name, s);
        _ = InitPaneAsync(pane);
        return pane;
    }

    private async Task InitPaneAsync(TerminalPane pane)
    {
        try { await pane.InitAsync(); }
        catch (Exception ex)
        {
            if (!pane.IsDisposed) pane.SetStatus("The terminal screen could not be shown: " + ex.Message);
        }
    }

    /// <summary>The environment a new program gets: this app's, as it is now
    /// (the holder may have been started long ago with an older one).</summary>
    private static Dictionary<string, string> CurrentEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string name && name.Length > 0) env[name] = e.Value as string ?? "";
        return env;
    }

    private async Task LaunchTerminalAsync(Shortcut s, bool focus, string? commandOverride)
    {
        string id = s.Id;
        string key = ConsolidatedBrowserTabs.TerminalKey(id);
        var row = _rowsById[id];

        // A stop was just asked (Restart, a new argument set): wait for the old
        // program to be gone, so the holder starts a new one instead of
        // answering "already running".
        if (_terms.TryGetValue(id, out var old) && old.Running && old.Stopping)
        {
            for (int i = 0; i < 100 && old.Running && !IsDisposed; i++) await Task.Delay(100);
            if (IsDisposed) return;
        }

        // Already running: focus its tab, never a second one.
        if (TerminalRunning(id))
        {
            if (focus) { _browserTabs.Focus(key); _browserTabs.TerminalOf(key)?.FocusTerminal(); }
            return;
        }

        if (string.IsNullOrWhiteSpace(s.WorkingDirectory) || !Directory.Exists(s.WorkingDirectory))
        {
            row.SetState(ConsolidatedRow.RowState.Failed, "Working directory missing", null);
            LogLauncher($"✖ {ShortName(s)} — working directory missing or empty: \"{s.WorkingDirectory}\"");
            return;
        }

        string command = commandOverride
            ?? (_activeCommand.TryGetValue(id, out var ac) && !string.IsNullOrWhiteSpace(ac)
                ? ac : ShortcutLauncher.BuildProfileCmdline(s));
        _activeCommand[id] = command;
        row.SetCommand(command);
        row.SetState(ConsolidatedRow.RowState.Launching, "Starting in a terminal tab…", null);

        try
        {
            var client = await TerminalHub.GetAsync(start: true)
                ?? throw new TermHostException("The terminal holder is not reachable.");
            if (IsDisposed) return;

            var pane = _browserTabs.OpenTerminal(key, ShortName(s), () => NewTerminalPane(id, ShortName(s), s), focus);
            var (cols, rows) = pane.Size;
            var line = TerminalStartLine.For(s, command);
            var started = await client.StartAsync(id, ShortName(s), line.CommandLine, line.WorkingDirectory, cols, rows,
                CurrentEnvironment(), _folderPath);
            if (IsDisposed) return;

            _terms[id] = new TermTab
            {
                TerminalId = started.Id,
                Name = ShortName(s),
                Pid = started.Pid,
                StartedAt = DateTime.Now,
                Running = true,
            };
            pane.Bind(client, started.Id);
            if (focus) pane.FocusTerminal();
            row.SetState(ConsolidatedRow.RowState.Running, "Running (terminal tab)", started.Pid, DateTime.Now);
            LogLauncher(started.AlreadyRunning
                ? $"▶ {ShortName(s)} — already running in the terminal holder (pid {started.Pid}); tab attached."
                : $"▶ Starting {ShortName(s)} in a terminal tab (pid {started.Pid}).");

            if (!started.AlreadyRunning)
            {
                ShortcutStore.RecordLaunch(id);
                if (s.AutoLoginEnabled)
                {
                    AutoLoginRunner.RunInBackground(s, msg =>
                    {
                        if (!IsDisposed)
                            _pending.Enqueue((ConsolidatedLogTabs.LauncherTabKey,
                                $"[{DateTime.Now:HH:mm:ss}] {ShortName(s)} · auto-login: {msg}", false));
                    });
                }
            }
        }
        catch (Exception ex) when (ex is TermHostException or IOException or UnauthorizedAccessException)
        {
            if (IsDisposed) return;
            row.SetState(ConsolidatedRow.RowState.Failed, "Terminal tab failed", null);
            LogLauncher($"✖ {ShortName(s)} — terminal tab: {ex.Message}");
        }
    }

    /// <summary>On opening the window: bring back the tabs of the terminals the
    /// holder still runs for this launcher's shortcuts. Never starts a holder.</summary>
    private async Task RestoreTerminalsAsync()
    {
        try
        {
            var client = await TerminalHub.GetAsync(start: false);
            if (client == null || IsDisposed) return;
            var list = await client.ListAsync();
            if (IsDisposed) return;

            foreach (var info in list.Where(t => t.Running))
            {
                var s = _shortcuts.FirstOrDefault(x => x.Id == info.Key);
                if (s == null || _terms.ContainsKey(s.Id)) continue;
                AttachTab(client, info, s, focus: false);
                LogLauncher($"↺ {ShortName(s)} — still running in the terminal holder (pid {info.Pid}); tab attached.");
            }
        }
        catch (TermHostException ex)
        {
            LogLauncher($"Terminal holder: {ex.Message}");
        }
    }

    private void AttachTab(TermHostClient client, TermInfo info, Shortcut? s, bool focus)
    {
        string tabKey = ConsolidatedBrowserTabs.TerminalKey(info.Key);
        string name = s != null ? ShortName(s) : info.Name;
        var pane = _browserTabs.OpenTerminal(tabKey, name, () => NewTerminalPane(info.Key, name, s), focus);
        _terms[info.Key] = new TermTab
        {
            TerminalId = info.Id,
            Name = name,
            Pid = info.Pid,
            StartedAt = info.StartedUtc.ToLocalTime(),
            Running = info.Running,
        };
        pane.Bind(client, info.Id);
        if (s != null && info.Running && _rowsById.TryGetValue(s.Id, out var row))
            row.SetState(ConsolidatedRow.RowState.Running, "Running (terminal tab)", info.Pid, info.StartedUtc.ToLocalTime());
    }

    // ───────────────────────────── stop / end ─────────────────────────────

    /// <summary>Stop on a terminal row: ends the program and its whole tree. The
    /// tab stays, with the last screen. True when something was running.</summary>
    private bool StopTerminal(string id)
    {
        if (!_terms.TryGetValue(id, out var term) || !term.Running) return false;
        term.Stopping = true;
        _ = EndQuietAsync(term.TerminalId);
        return true;
    }

    private static async Task EndQuietAsync(int terminalId)
    {
        try
        {
            var client = await TerminalHub.GetAsync(start: false);
            if (client != null) await client.EndAsync(terminalId);
        }
        catch (TermHostException) { /* the holder left: the program is gone with it */ }
    }

    private void OnTerminalExited(int terminalId, int exitCode) => RunOnUi(() =>
    {
        if (IsDisposed) return;
        var pair = _terms.FirstOrDefault(p => p.Value.TerminalId == terminalId && p.Value.Running);
        if (pair.Value == null) return;
        var term = pair.Value;
        term.Running = false;

        _browserTabs.TerminalOf(ConsolidatedBrowserTabs.TerminalKey(pair.Key))?.MarkEnded(exitCode);
        LogLauncher(term.Stopping ? $"■ {term.Name} stopped." : $"■ {term.Name} ended (exit code {exitCode}).");
        if (_rowsById.TryGetValue(pair.Key, out var row))
        {
            bool quiet = term.Stopping || exitCode == 0;
            row.SetState(quiet ? ConsolidatedRow.RowState.Stopped : ConsolidatedRow.RowState.Exited,
                term.Stopping ? "Stopped" : $"Ended (exit code {exitCode})", null);
            row.ClearProcess();
            _cpuState.Remove(pair.Key);
        }
    });

    private void OnHolderGone() => RunOnUi(() =>
    {
        if (IsDisposed) return;
        foreach (var pair in _terms.Where(p => p.Value.Running).ToList())
        {
            pair.Value.Running = false;
            _browserTabs.TerminalOf(ConsolidatedBrowserTabs.TerminalKey(pair.Key))?.MarkHolderGone();
            if (_rowsById.TryGetValue(pair.Key, out var row))
            {
                row.SetState(ConsolidatedRow.RowState.Stopped, "Not running (the terminal holder ended)", null);
                row.ClearProcess();
            }
        }
    });

    /// <summary>The × on a tab. A terminal tab asks its own question, ends the
    /// program and closes; every other tab keeps the normal question.</summary>
    private bool OnClosingTab(string tabKey, string title)
    {
        const string prefix = "term:";
        if (!tabKey.StartsWith(prefix, StringComparison.Ordinal)) return false;
        string key = tabKey[prefix.Length..];

        if (TerminalRunning(key))
        {
            var res = MessageBox.Show(this, $"This ends {title}. Close?", "Close terminal tab",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (res != DialogResult.Yes) return true;
        }
        EndAndCloseTab(key, "Stopped");
        return true;
    }

    private void EndAndCloseTab(string key, string rowLabel)
    {
        if (_terms.TryGetValue(key, out var term))
        {
            if (term.Running)
            {
                term.Stopping = true;
                term.Running = false;
                _ = EndQuietAsync(term.TerminalId);
                LogLauncher($"■ {term.Name} ended (tab closed).");
            }
            _ = ForgetQuietAsync(term.TerminalId);
            _terms.Remove(key);
        }
        _browserTabs.CloseTab(ConsolidatedBrowserTabs.TerminalKey(key));
        if (_rowsById.TryGetValue(key, out var row))
        {
            row.SetState(ConsolidatedRow.RowState.Stopped, rowLabel, null);
            row.ClearProcess();
            _cpuState.Remove(key);
        }
    }

    private static async Task ForgetQuietAsync(int terminalId)
    {
        try
        {
            // Give the end a moment, then drop the ended terminal's kept output.
            await Task.Delay(1500);
            var client = await TerminalHub.GetAsync(start: false);
            if (client != null) await client.RemoveAsync(terminalId);
        }
        catch (TermHostException) { }
    }

    /// <summary>"Pop out": after a question, end the inside program and start
    /// the shortcut in its own window.</summary>
    private void PopOut(string key, string name, Shortcut? s)
    {
        if (s == null)
        {
            MessageBox.Show(this, "This terminal's shortcut is not in this launcher, so it cannot be started outside from here.",
                "Pop out", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var res = MessageBox.Show(this,
            $"End {name} here and start it again in its own window?\n\nThe program restarts: what it holds in memory is lost.",
            "Pop out", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (res != DialogResult.Yes) return;

        EndAndCloseTab(key, "Stopped");
        var outside = ShortcutLauncher.Launch(s);
        if (_rowsById.TryGetValue(key, out var row))
            row.SetState(outside.Ok ? ConsolidatedRow.RowState.Running : ConsolidatedRow.RowState.Failed,
                outside.Ok ? "Running (outside window)" : (outside.ErrorMessage ?? "Launch failed"), null);
        LogLauncher(outside.Ok ? $"↗ {name} — popped out to its own window." : $"✖ {name} — {outside.ErrorMessage}");
    }

    // ───────────────────────────── the holder's list ─────────────────────────────

    /// <summary>Every terminal the holder runs — also those whose tab is not
    /// open, and those of another launcher — with a way to open or end each.</summary>
    private async void ShowHolderMenu(Control anchor)
    {
        var menu = new ContextMenuStrip { BackColor = _theme.BgHeader, ForeColor = _theme.TextPrimary, ShowItemToolTips = true };
        HolderStatus status;
        try { status = await TerminalHub.StatusAsync(); }
        catch (Exception ex) { status = new HolderStatus(false, "", TermProtocol.Version, new()); PluginLog.Warn($"Holder status: {ex.Message}"); }
        if (IsDisposed) return;

        menu.Items.Add(new ToolStripMenuItem("Terminal holder: " + status.Summary()) { Enabled = false });
        if (status.Terminals.Count > 0) menu.Items.Add(new ToolStripSeparator());

        foreach (var info in status.Terminals)
        {
            var s = _shortcuts.FirstOrDefault(x => x.Id == info.Key);
            string where = s != null ? "" : string.IsNullOrEmpty(info.Group) ? "  ·  another launcher" : $"  ·  {Path.GetFileName(info.Group.TrimEnd('\\', '/'))}";
            string state = info.Running ? $"running, pid {info.Pid}" : $"ended, exit code {info.ExitCode?.ToString() ?? "?"}";
            var item = new ToolStripMenuItem($"{info.Name}  —  {state}{where}");

            var open = new ToolStripMenuItem("Open its tab");
            open.Click += async (_, _) =>
            {
                try
                {
                    var client = await TerminalHub.GetAsync(start: false);
                    if (client == null || IsDisposed) return;
                    string tabKey = ConsolidatedBrowserTabs.TerminalKey(info.Key);
                    if (_browserTabs.HasTab(tabKey)) { _browserTabs.Focus(tabKey); _browserTabs.TerminalOf(tabKey)?.FocusTerminal(); }
                    else AttachTab(client, info, s, focus: true);
                }
                catch (TermHostException ex) { LogLauncher($"Terminal holder: {ex.Message}"); }
            };
            item.DropDownItems.Add(open);

            if (info.Running)
            {
                var end = new ToolStripMenuItem("End it");
                end.Click += (_, _) =>
                {
                    var res = MessageBox.Show(this, $"This ends {info.Name}. End it?", "End terminal",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                    if (res != DialogResult.Yes) return;
                    if (_terms.TryGetValue(info.Key, out var known)) known.Stopping = true;
                    _ = EndQuietAsync(info.Id);
                };
                item.DropDownItems.Add(end);
            }
            if (item.DropDown is ToolStripDropDownMenu dd) { dd.BackColor = _theme.BgHeader; dd.ForeColor = _theme.TextPrimary; }
            menu.Items.Add(item);
        }

        menu.Show(anchor, new System.Drawing.Point(0, anchor.Height));
    }

    // ───────────────────────────── status for the MCP tools ─────────────────────────────

    /// <summary>What "logs" answers for a terminal-tab shortcut: one clear line.
    /// The screen's text is never handed out (it may hold a secret) and never
    /// written to a log.</summary>
    internal const string TerminalLogLine =
        "This shortcut runs in a terminal tab: its screen is shown in the launcher and is not logged.";
}
