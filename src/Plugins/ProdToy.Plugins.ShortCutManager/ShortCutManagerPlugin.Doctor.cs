using System.Text.Json;
using ProdToy.Sdk;

namespace ProdToy.Plugins.ShortCutManager;

public partial class ShortCutManagerPlugin
{
    private const string DoctorSource = "Shortcuts";

    public IReadOnlyList<DoctorCheck> Diagnose()
    {
        var checks = new List<DoctorCheck>();
        var dataDir = _context.DataDirectory;

        // Data directory.
        if (Directory.Exists(dataDir))
        {
            checks.Add(new DoctorCheck
            {
                Source = DoctorSource, Title = "Plugin data directory exists",
                Passed = true, Details = dataDir,
            });
        }
        else
        {
            checks.Add(new DoctorCheck
            {
                Source = DoctorSource, Title = "Plugin data directory missing",
                Passed = false, Severity = DoctorSeverity.Warning, Details = dataDir,
                Fix = () => Directory.CreateDirectory(dataDir),
            });
        }

        // All JSON data files.
        CheckJsonFile(checks, Path.Combine(dataDir, "shortcuts.json"),            "shortcuts.json is valid JSON", expectArray: true);
        CheckJsonFile(checks, Path.Combine(dataDir, "shortcut-folders.json"),     "shortcut-folders.json is valid JSON", expectArray: true);
        CheckJsonFile(checks, Path.Combine(dataDir, "owned-wt-profiles.json"),    "owned-wt-profiles.json is valid JSON", expectArray: true);
        CheckJsonFile(checks, Path.Combine(dataDir, "owned-wt-schemes.json"),     "owned-wt-schemes.json is valid JSON", expectArray: true);
        CheckJsonFile(checks, Path.Combine(dataDir, "shortcuts-recyclebin.json"), "shortcuts-recyclebin.json is valid JSON", expectArray: true);
        CheckJsonFile(checks, Path.Combine(dataDir, "settings.json"),             "Plugin settings is valid JSON", expectArray: false);

        // Claude CLI options catalog behind the shortcut editor's ⋯ menu.
        checks.Add(new DoctorCheck
        {
            Source = DoctorSource,
            Title = ClaudeCliCatalog.CliVersion == null
                ? "Claude CLI options: built-in list"
                : $"Claude CLI options: read from CLI {ClaudeCliCatalog.CliVersion}",
            Passed = true,
            Details = $"{ClaudeCliCatalog.Current.Count} options"
                + (ClaudeCliCatalog.RefreshedAt is DateTime at ? $", refreshed {at:yyyy-MM-dd HH:mm}" : "")
                + (ClaudeCliCatalog.CacheFile.Length > 0 ? $"\n{ClaudeCliCatalog.CacheFile}" : "")
                + "\n(Refresh from the ⋯ menu of a Claude shortcut's args.)",
        });

        // The terminal holder (the background process behind the Consolidated
        // Launcher's terminal tabs). Looking never starts one.
        try
        {
            var holder = Task.Run(() => Terminal.TerminalHub.StatusAsync()).GetAwaiter().GetResult();
            string? shipped = Terminal.TermHostLauncher.FindShipped(_context.Host.AppRootPath);
            bool consoleFiles = shipped != null
                && File.Exists(Path.Combine(shipped, "conpty.dll")) && File.Exists(Path.Combine(shipped, "OpenConsole.exe"));
            checks.Add(new DoctorCheck
            {
                Source = DoctorSource,
                Title = "Terminal holder: " + holder.Summary(),
                Passed = shipped != null && !holder.Newer,
                Severity = DoctorSeverity.Warning,
                Details = (shipped == null
                        ? "The holder's files are missing from the plugin: terminal tabs cannot start. Reinstall or update the plugin."
                        : $"Shipped version {Terminal.TermHostLauncher.VersionOf(shipped)}, console files {(consoleFiles ? "shipped" : "missing (Windows' own pseudo console is used)")}\n{shipped}")
                    + (holder.Terminals.Count == 0 ? "" : "\n" + string.Join("\n", holder.Terminals.Select(t =>
                        $"  {t.Name}: {(t.Running ? $"running, pid {t.Pid}" : $"ended, exit code {t.ExitCode?.ToString() ?? "?"}")}"))),
            });
        }
        catch (Exception ex)
        {
            checks.Add(new DoctorCheck
            {
                Source = DoctorSource, Title = "Terminal holder: status not readable",
                Passed = false, Severity = DoctorSeverity.Info, Details = ex.Message,
            });
        }

        // Stale WT profile tracking.
        try
        {
            var wtSettings = WindowsTerminalProfiles.FindSettingsPath();
            if (wtSettings != null && File.Exists(wtSettings))
            {
                var ownedProfiles = OwnedWtProfilesStore.Load();
                var stale = new List<string>();
                foreach (var name in ownedProfiles)
                {
                    if (WindowsTerminalProfiles.ReadProfile(name) == null)
                        stale.Add(name);
                }
                if (stale.Count > 0)
                {
                    var captured = stale;
                    checks.Add(new DoctorCheck
                    {
                        Source = DoctorSource,
                        Title = $"Stale tracked WT profiles: {stale.Count}",
                        Passed = false,
                        Severity = DoctorSeverity.Info,
                        Details = string.Join(", ", stale) + "\n(Profile no longer exists in WT — click Fix to prune.)",
                        Fix = () => { foreach (var n in captured) OwnedWtProfilesStore.Remove(n); },
                    });
                }
                else
                {
                    checks.Add(new DoctorCheck
                    {
                        Source = DoctorSource,
                        Title = $"Tracked WT profiles match WT settings ({ownedProfiles.Count} entry(s))",
                        Passed = true,
                        Details = wtSettings,
                    });
                }
            }
            else
            {
                checks.Add(new DoctorCheck
                {
                    Source = DoctorSource,
                    Title = "Windows Terminal settings.json located",
                    Passed = true,
                    Details = "(WT not installed — stale-profile check skipped)",
                });
            }
        }
        catch (Exception ex)
        {
            checks.Add(new DoctorCheck
            {
                Source = DoctorSource,
                Title = "Could not verify WT profile tracking",
                Passed = false,
                Severity = DoctorSeverity.Info,
                Details = ex.Message,
            });
        }

        return checks;
    }

    private static void CheckJsonFile(List<DoctorCheck> checks, string path, string title, bool expectArray)
    {
        if (!File.Exists(path))
        {
            checks.Add(new DoctorCheck
            {
                Source = DoctorSource, Title = title, Passed = true,
                Details = $"{path} (not present — will be recreated on first write)",
            });
            return;
        }
        try
        {
            var txt = File.ReadAllText(path);
            if (!string.IsNullOrWhiteSpace(txt))
            {
                using var doc = JsonDocument.Parse(txt);
                if (expectArray && doc.RootElement.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException($"Expected JSON array, got {doc.RootElement.ValueKind}");
            }
            checks.Add(new DoctorCheck
            {
                Source = DoctorSource, Title = title, Passed = true, Details = path,
            });
        }
        catch (Exception ex)
        {
            string captured = path;
            string emptyValue = expectArray ? "[]" : "{}";
            checks.Add(new DoctorCheck
            {
                Source = DoctorSource,
                Title = title.Replace("is valid JSON", "is corrupted"),
                Passed = false,
                Severity = DoctorSeverity.Error,
                Details = $"{path}\n{ex.Message}",
                Fix = () =>
                {
                    var backup = captured + ".broken-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                    try { File.Move(captured, backup, overwrite: true); } catch { }
                    File.WriteAllText(captured, emptyValue);
                },
                RequiresRestart = true,
            });
        }
    }
}
