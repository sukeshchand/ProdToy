using System.Drawing;
using System.Text.Json;
using ProdToy.Plugins.ShortCutManager;
using ProdToy.Sdk;
using Xunit;
using Shortcut = ProdToy.Plugins.ShortCutManager.Shortcut;

namespace ProdToy.Tests.ShortCut;

/// <summary>The Consolidated Launcher window built with a terminal-tab
/// shortcut beside a plain one (not shown, nothing started).</summary>
public sealed class LauncherTerminalRowTests
{
    private static readonly PluginTheme Theme = new("t", Color.Black, Color.Black, Color.Blue, Color.Blue, Color.Blue,
        Color.White, Color.Gray, Color.Gray, Color.Green, Color.Red, Color.Green, Color.Red);

    private static T OnSta<T>(Func<T> work)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new InvalidOperationException(error.ToString());
        return result;
    }

    [Fact]
    public void ATerminalTabShortcut_HasARow_NoLogTab_AndReportsWhereItRuns()
    {
        string dir = Directory.CreateTempSubdirectory("pt-launcher-").FullName;
        try
        {
            ConsolidatedSettings.Initialize(dir);
            var shortcuts = new List<Shortcut>
            {
                new() { Id = "term1", Name = "Claude", Profile = "claude", Args = "--continue", WorkingDirectory = dir, RunsIn = RunsIn.TerminalTab },
                new() { Id = "log1", Name = "Api", Profile = "custom", Args = "dotnet run", WorkingDirectory = dir },
                new() { Id = "admin1", Name = "Admin", Profile = "custom", Args = "x", WorkingDirectory = dir, RunsIn = RunsIn.TerminalTab, RequireAdmin = true },
            };

            var (status, termLog, logLog, adminLog) = OnSta(() =>
            {
                using var form = ConsolidatedLauncherForm.BuildHidden(Theme, dir, shortcuts);
                return (form.RpcStatusJson(), form.RpcReadLog("term1", 50), form.RpcReadLog("log1", 50), form.RpcReadLog("admin1", 50));
            });

            using var doc = JsonDocument.Parse(status);
            var rows = doc.RootElement.GetProperty("shortcuts").EnumerateArray().ToList();
            Assert.Equal(3, rows.Count);
            Assert.Equal("terminalTab", rows[0].GetProperty("runsIn").GetString());
            Assert.Equal("Stopped", rows[0].GetProperty("state").GetString());
            Assert.False(rows[0].GetProperty("external").GetBoolean());
            Assert.Equal("log", rows[1].GetProperty("runsIn").GetString());

            // Logs: one clear line for the terminal tab, never an error and never the screen.
            Assert.Equal(new[] { ConsolidatedLauncherForm.TerminalLogLine }, termLog);
            // The plain shortcut keeps its own (still empty) log tab.
            Assert.NotNull(logLog);
            Assert.DoesNotContain(ConsolidatedLauncherForm.TerminalLogLine, logLog!);
            // An admin shortcut stays outside whatever "Runs in" says: its log tab is kept.
            Assert.NotNull(adminLog);
            Assert.DoesNotContain(ConsolidatedLauncherForm.TerminalLogLine, adminLog!);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
