using ProdToy.Plugins.ShortCutManager.Terminal;
using ProdToy.Sdk;

namespace ProdToy.Plugins.ShortCutManager;

/// <summary>
/// Agents message each other through the terminal tabs: the switch that allows
/// it (off until a person switches it on), the small state mark on each
/// terminal tab and its row, and one Launcher line per delivery (time, from,
/// to, size - never the text).
/// </summary>
sealed partial class ConsolidatedLauncherForm
{
    private CheckBox? _agentsCheck;
    private bool _agentsHooked;

    private void AddAgentsSwitch(Control header, PluginTheme theme, Control after)
    {
        _agentsCheck = new CheckBox
        {
            Text = "Agents may message terminals",
            Checked = AgentMessagingSettings.Enabled,
            AutoSize = true,
            FlatStyle = FlatStyle.Standard,
            ForeColor = theme.TextPrimary,
            BackColor = Color.Transparent,
            Font = new Font("Segoe UI", 9f),
            Location = new Point(after.Left + after.PreferredSize.Width + 24, after.Top),
        };
        new ToolTip().SetToolTip(_agentsCheck,
            "Lets an agent in one terminal tab send a text to another, read its screen and wait for it (the launcher_terminal_* tools).\n" +
            "A message is delivered only at the target's input line - never into a permission question or a menu.\n" +
            "A shortcut set to \"Takes messages: No\" is never sent to or read.");
        _agentsCheck.CheckedChanged += (_, _) =>
        {
            if (AgentMessagingSettings.Enabled == _agentsCheck.Checked) return;
            AgentMessagingSettings.Enabled = _agentsCheck.Checked;
            LogLauncher(_agentsCheck.Checked ? "Agents may message terminals: on." : "Agents may message terminals: off.");
        };
        header.Controls.Add(_agentsCheck);

        AgentMessagingSettings.Changed += OnAgentsSwitchChanged;
        AgentStateBoard.Changed += OnAgentStateChanged;
        AgentMessenger.Delivered += OnAgentDelivered;
        _agentsHooked = true;
    }

    private void DisposeAgents()
    {
        if (!_agentsHooked) return;
        _agentsHooked = false;
        AgentMessagingSettings.Changed -= OnAgentsSwitchChanged;
        AgentStateBoard.Changed -= OnAgentStateChanged;
        AgentMessenger.Delivered -= OnAgentDelivered;
    }

    private void OnUi(Action action)
    {
        if (IsDisposed) return;
        try
        {
            if (InvokeRequired) BeginInvoke(action);
            else action();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine("launcher closed: " + ex.Message);
        }
    }

    /// <summary>Another launcher window switched it: this one shows the same.</summary>
    private void OnAgentsSwitchChanged() => OnUi(() =>
    {
        if (_agentsCheck != null && _agentsCheck.Checked != AgentMessagingSettings.Enabled)
            _agentsCheck.Checked = AgentMessagingSettings.Enabled;
    });

    /// <summary>The state mark of a terminal of this window: on its tab and its row.</summary>
    private void OnAgentStateChanged(int terminalId) => OnUi(() =>
    {
        foreach (var (id, term) in _terms)
        {
            if (term.TerminalId != terminalId) continue;
            var state = AgentStateBoard.Get(terminalId);
            _browserTabs.SetTabMark(ConsolidatedBrowserTabs.TerminalKey(id), term.Name, state.Mark);
            if (term.Running && _rowsById.TryGetValue(id, out var row))
            {
                string label = state.State == AgentState.Unknown ? "Running (terminal tab)" : $"Running (terminal tab) · {state.Word}";
                row.SetState(ConsolidatedRow.RowState.Running, label, term.Pid, term.StartedAt);
            }
        }
    });

    /// <summary>One line per delivery that touches a terminal of this window - never the text.</summary>
    private void OnAgentDelivered(DateTime at, int fromId, string from, int toId, string to, int size) => OnUi(() =>
    {
        bool mine = _terms.Values.Any(t => t.TerminalId == toId || (fromId > 0 && t.TerminalId == fromId));
        if (mine) _logTabs.AppendLine(ConsolidatedLogTabs.LauncherTabKey, $"[{at:HH:mm:ss}] ✉ message from {from} to {to}, {size} characters.");
    });
}
