# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

ProdToy is a plugin-based Windows developer utility application. The host app is a lightweight plugin runner that provides tray icon, notification popup, settings UI, and named-pipe IPC. All features (alarms, screenshots, Claude integration) are independently developed DLL-based plugins loaded at runtime via `AssemblyLoadContext`.

## Build & Run Commands

```bash
# Build entire solution (host + all plugins)
dotnet build src/ProdToy.sln

# Build Release
dotnet build -c Release src/ProdToy.sln

# Build individual plugin
dotnet build src/ProdToy.Plugins.Alarm
dotnet build src/ProdToy.Plugins.Screenshot
dotnet build src/ProdToy.Plugins.ClaudeIntegration

# Run setup form (no arguments)
dotnet run --project src/ProdToy.Win

# Run popup with notification
dotnet run --project src/ProdToy.Win -- --title "Title" --message "Message" --type "info"

# Publish single-file executable + plugins
dotnet publish -c Release src/ProdToy.Win

# Full publish with version bump, plugin packaging, and optional deploy
.\publish.ps1
.\publish.ps1 -DeployPath "I:\ProdToy\_beta" -ReleaseNotes "Feature description"
```

A changed plugin must raise the version in its `[Plugin(...)]` attribute: the updater skips a plugin whose version is not higher. `check-plugin-versions.ps1` fails the release otherwise.

Tests: `dotnet test src/ProdToy.Tests`. No linting is configured.

## Architecture

**Solution** (`src/ProdToy.sln`) with 5 projects targeting .NET 8.0 (net8.0-windows):

| Project | Type | Purpose |
|---------|------|---------|
| `ProdToy.Sdk` | Class library | Plugin contracts (IPlugin, IPluginHost, IPluginContext) |
| `ProdToy.Win` | WinExe | Host application — tray icon, popup, settings, plugin manager |
| `ProdToy.Plugins.Alarm` | Class library | Alarm scheduling and notifications |
| `ProdToy.Plugins.Screenshot` | Class library | Screen capture and annotation editor |
| `ProdToy.Plugins.ClaudeIntegration` | Class library | Claude Code hooks, status line, auto-title |

Only external NuGet dependency is `Microsoft.Web.WebView2` (host only). Plugin projects reference only `ProdToy.Sdk`.

### Solution Structure

```
src/
  ProdToy.sln
  ProdToy.Sdk/                          Plugin contracts
    IPlugin.cs                          Lifecycle: Initialize, Start, Stop, Dispose
    IPluginHost.cs                      Host services: theme, hotkeys, notifications, UI thread
    IPluginContext.cs                    Per-plugin: data dir, settings, logging
    PluginAttribute.cs                  Metadata: id, name, version, author, priority
    PluginTheme.cs                      Theme colors exposed to plugins
    MenuContribution.cs                 Tray menu item contribution
    SettingsPageContribution.cs         Settings tab contribution
    IHotkeyRegistration.cs             Hotkey handle
  ProdToy.Win/                          Host application
    Program.cs                          Entry point, CLI args, mutex, pipe client
    Core/
      AppVersion.cs                     Central version constant
      AppSettings.cs                    Host settings (theme, font, notifications, update)
      AppPaths.cs                       All path definitions including plugins dir
      NativeMethods.cs                  P/Invoke declarations
      GlobalHotkey.cs                   System-wide hotkey registration
      TripleCtrlDetector.cs             Triple Ctrl-tap detection
      UpdateChecker.cs                  Host update checker
      Updater.cs                        Download + apply host updates
    Plugin/
      PluginManager.cs                  Discovery, loading, lifecycle, enable/disable
      PluginLoadContext.cs              AssemblyLoadContext per plugin (isolation)
      PluginHostImpl.cs                 IPluginHost implementation
      PluginContextImpl.cs              IPluginContext implementation
      PluginInfo.cs                     Runtime plugin state
      PluginCatalog.cs                  Remote catalog fetch, download, install, update
      PluginCatalogForm.cs              Catalog browser UI
      PluginManifest.cs                 Catalog data records
    Popup/
      PopupAppContext.cs                Tray icon, plugin init, pipe server, update checker
      PopupForm.cs                      Notification window (WebView2, history nav)
    Settings/
      SettingsForm.cs                   Settings dialog (General, Appearance, Notifications, Plugins, About + plugin tabs)
    Setup/                              Installation wizard, registry, uninstaller
    Rendering/                          Markdown-to-HTML, funny quotes
    Theme/                              PopupTheme record + 12 built-in themes
    Controls/                           RoundedButton, ColorPickerPopup
    Data/                               ResponseHistory (daily JSON)
  Plugins/
    ProdToy.Plugins.Alarm/             Alarm plugin
    ProdToy.Plugins.Screenshot/        Screenshot plugin
    ProdToy.Plugins.ClaudeIntegration/ Claude integration plugin
```

### Plugin System

Plugins are DLLs placed in `~/.prod-toy/plugins/{PluginId}/`. Each plugin:
- References only `ProdToy.Sdk` (not the host)
- Implements `IPlugin` with `[Plugin]` attribute
- Is loaded in its own `AssemblyLoadContext` (collectible, isolatable)
- Can contribute tray menu items and settings tabs
- Has its own data directory at `~/.prod-toy/plugins/data/{PluginId}/` (survives uninstall/reinstall)
- Has its own `settings.json` independent of host settings

Plugin lifecycle: `Initialize(context)` → `Start()` → (running) → `Stop()` → `Dispose()`

### Runtime File Structure

```
~/.prod-toy/
  ProdToy.exe                           Host executable
  settings.json                         Host settings
  plugins/
    plugins-state.json                  Enable/disable state
    bin/                                Plugin DLLs (deleted on uninstall)
      ProdToy.Plugin.Alarm/
        ProdToy.Plugins.Alarm.dll
      ProdToy.Plugin.Screenshot/
        ProdToy.Plugins.Screenshot.dll
      ProdToy.Plugin.ClaudeIntegration/
        ProdToy.Plugins.ClaudeIntegration.dll
    data/                               Plugin data (survives uninstall)
      ProdToy.Plugin.Alarm/
        settings.json
      ProdToy.Plugin.Screenshot/
        settings.json, screenshots/
      ProdToy.Plugin.ClaudeIntegration/
        settings.json
  history/claude/chats/                 Response history (host-managed)
  scripts/                             Status line script (plugin-managed)
  logs/prod-toy-yyyyMMdd.log           Unified daily log (host + plugins, 30-day retention)
```

### Remote Control (CLI verbs + MCP server)

The running host exposes a request/response named pipe (`ProdToy_RpcPipe`, one line
of JSON per direction). Plugins register handlers via `IPluginHost.RegisterRpcHandler`.
Two clients ship in `ProdToy.exe` itself:

```bash
# CLI verbs (exit codes: 0 ok, 1 command failed, 2 usage/host not running)
ProdToy.exe launcher <stop-all|launch-all|restart-all|status|folders> [--folder <name>]
ProdToy.exe --rpc <command> [--payload <json>]     # generic escape hatch

# MCP stdio server (register in Claude Code; bridges tool calls to the pipe)
claude mcp add --scope user prodtoy -- "%USERPROFILE%\.prod-toy\ProdToy.exe" --mcp

# Self-description (generated from McpServerMode.Tools — new tools appear automatically)
ProdToy.exe mcp-info      # full MCP integration guide (also served by the MCP `help` tool
                          # and summarized in the initialize handshake's `instructions`)
ProdToy.exe --help        # short CLI usage
```

**MCP tools are plugin-owned and dynamic**: a plugin calls
`IPluginHost.RegisterMcpTool(McpTool descriptor, handler)` (SDK `McpTool.cs`) —
the descriptor (name, description, JSON args schema, help markdown, section)
feeds the MCP server's `tools/list` and the aggregated `mcp-info`/`help` doc;
the handler answers on RPC command `mcp.tool.<name>`. The host's
`McpToolRegistry` aggregates descriptors (`mcp.list-tools` / `mcp.help` pipe
commands) and mirrors them to `~/.prod-toy/mcp-tools.json` so `tools/list`
works when the host is down. The `--mcp` server (`Core/McpServerMode.cs`)
fetches everything live — new plugin tools appear everywhere automatically.

Current tools — ShortCutManager (`ShortcutMcpTools.cs`, `LauncherRpc.cs`,
`ShortcutRpc.cs`): `launcher_restart_all/launch_all/stop_all/status/folders`,
`launcher_launch_one/stop_one/restart_one` (both take an optional `argsSet`),
`launcher_logs`, `launcher_terminal_list/send/read/wait` (agents message each other through the terminal tabs; `Terminal/AgentMessenger.cs`), `shortcut_list/launch/create/update/delete` (shortcuts carry
named argument sets — `ArgVariant` — surfaced as launch-options pickers in the
UI and as `argsSet`/`argVariants` in these tools). Alarm (`AlarmMcpTools.cs`):
`alarm_list/create/update/delete/pause/resume/snooze/history`. Screenshot
(`ScreenshotMcpTools.cs`): `screenshot_capture/list`. ClaudeIntegration
(`ClaudeMcpTools.cs`): `notify`, `history_search`. Host: `app_info`, `help`.

Other key files: `Program.cs` (CLI + pipe client), `Plugin/RpcRouter.cs`,
`Plugin/McpToolRegistry.cs`, `Popup/PopupAppContext.cs` (`RpcPipeServerLoop`).

### Terminal tabs and the terminal holder

- A terminal shortcut has `runsIn` (`log` / `terminalTab` / `outside`); a shortcut without it is `log` (captured, as before). Only the Consolidated Launcher reads it.
- `src/ProdToy.TermHost` is a second small exe (`ProdToyTermHost.exe`, no window): it owns every pseudo console and is the parent of each program, so terminals outlive the launcher window, an app restart and an update. One per Windows user; named pipe, current user only. It ends by itself after its last terminal.
- `Protocol/TermProtocol.cs` is compiled into the holder AND the Shortcuts plugin (a linked file). A side skips a frame type it does not know: add types and properties, never change or reuse one.
- The holder ships inside the Shortcuts plugin (`termhost\`, copied by `CopyTermHost.targets`) but never runs from there: each version is copied to `~/.prod-toy/termhost/<version>/` and started from that folder. Raise `<Version>` in `ProdToy.TermHost.csproj` with every change to the holder.
- The screen is xterm.js in WebView2 (`Terminal/Assets`, embedded; hashes pinned in `TerminalPage.ThirdParty`). The page only draws and forwards; which bytes a key becomes is decided in C# (`TerminalLogic.cs`) so it is unit-tested.
- Terminal text is never written to a file or a log: the holder keeps about 1 MB per terminal in memory to repaint a viewer that attaches later.
- Third-party parts and their licences: `THIRD-PARTY-NOTICES.md`.
- Agents message each other (`Terminal/AgentMessaging.cs`, `AgentMessenger.cs`): the holder gives each terminal's program a secret (`PRODTOY_TERMINAL`); the `--mcp` server adds it to every tool call and the Claude hook script sends it with `terminal.state`, so the sender and the hook's terminal are found by the holder, never by a name the caller chose. A send is typed in only when Claude's last hook is Stop (or a new session) and no person key came after it - never into a permission question or a menu. The switch ships off (`agent-messaging.json`).

### Tests

`dotnet test src/ProdToy.Tests` (xunit). The holder is tested as a real process without a window (`TermHostTests`); the WebView2 screen cannot be tested that way.

### Execution Flow

1. **First instance with no args from non-install dir** → opens `SetupForm`
2. **First instance with no args from install dir** → opens popup with last history entry
3. **First instance with args** → creates `PopupAppContext`, initializes `PluginManager`, starts plugins, shows popup
4. **Subsequent instances** → detect mutex, send args via named pipe, exit

### Conventions

- Notification type strings are centralized in `NotificationType` constants.
- P/Invoke declarations live in `NativeMethods` — do not duplicate in individual forms.
- `AppSettingsData` is an immutable record — use `with` expressions to create modified copies.
- Plugin settings use per-plugin `settings.json` via `IPluginContext.LoadSettings<T>()`/`SaveSettings<T>()`.
- HTML encoding uses `System.Net.WebUtility.HtmlEncode`.
- Empty `catch` blocks should include `Debug.WriteLine` for diagnostics.
- Files are organized by feature folder, not by type.
- Plugins include their own copies of shared controls (RoundedButton, IconHelper) since they can't reference host internals.

### Creating a New Plugin

1. Create a new class library project referencing `ProdToy.Sdk`
2. Set `<EnableDynamicLoading>true</EnableDynamicLoading>` and `<Private>false</Private>` on SDK reference
3. Create a class implementing `IPlugin` with `[Plugin("Id", "Name", "Version")]` attribute
4. Build and place DLL in `~/.prod-toy/plugins/{PluginId}/`
5. The host discovers and loads it automatically on next startup
