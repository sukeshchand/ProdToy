using System.Drawing;
using System.Security.Cryptography;
using System.Text;
using ProdToy.Plugins.ShortCutManager;
using ProdToy.Plugins.ShortCutManager.Terminal;
using ProdToy.Sdk;
using Xunit;
using Shortcut = ProdToy.Plugins.ShortCutManager.Shortcut;

namespace ProdToy.Tests.ShortCut;

/// <summary>The decisions of a terminal tab that need no window: keys, look,
/// dropped files, the start line, the row's process, the shipped files.</summary>
public sealed class TerminalLogicTests
{
    private static readonly PluginTheme Theme = new("t", Color.FromArgb(10, 11, 12), Color.Black, Color.FromArgb(1, 2, 3),
        Color.Black, Color.Black, Color.FromArgb(200, 201, 202), Color.Gray, Color.Gray, Color.Green, Color.Red, Color.Green, Color.Red);

    private static byte[] Bytes(string s) => Encoding.ASCII.GetBytes(s);

    // ---- keys ----------------------------------------------------------------------

    [Fact]
    public void ShiftEnter_IsEscReturn_InBothModes()
    {
        var keys = new TerminalKeys();
        Assert.Equal(new byte[] { 0x1b, 0x0d }, keys.Enter(ctrl: false, shift: true));
        keys.Watch(Bytes("\u001b[?9001h"));
        Assert.True(keys.Win32InputMode);
        Assert.Equal(new byte[] { 0x1b, 0x0d }, keys.Enter(ctrl: false, shift: true));
    }

    [Fact]
    public void CtrlEnter_IsALineFeed_WithoutWin32InputMode()
        => Assert.Equal(new byte[] { 0x0a }, new TerminalKeys().Enter(ctrl: true, shift: false));

    [Fact]
    public void CtrlEnter_IsTheRealKey_InWin32InputMode()
    {
        var keys = new TerminalKeys();
        keys.Watch(Bytes("hello\u001b[?9001hworld"));
        // Vk 13, scan 28, char 10, down then up, left ctrl (8), repeat 1.
        Assert.Equal("\u001b[13;28;10;1;8;1_\u001b[13;28;10;0;8;1_", Encoding.ASCII.GetString(keys.Enter(ctrl: true, shift: false)));
        // With shift: ctrl (8) + shift (16).
        Assert.Equal("\u001b[13;28;10;1;24;1_\u001b[13;28;10;0;24;1_", Encoding.ASCII.GetString(keys.Enter(ctrl: true, shift: true)));
    }

    [Fact]
    public void TheModeSwitch_IsSeenAcrossTwoChunks_AndCanBeSwitchedOff()
    {
        var keys = new TerminalKeys();
        keys.Watch(Bytes("abc\u001b[?90"));
        Assert.False(keys.Win32InputMode);
        keys.Watch(Bytes("01h rest"));
        Assert.True(keys.Win32InputMode);

        keys.Watch(Bytes("\u001b[?9001l"));
        Assert.False(keys.Win32InputMode);

        // The later of the two in one chunk wins.
        keys.Watch(Bytes("\u001b[?9001l..\u001b[?9001h"));
        Assert.True(keys.Win32InputMode);
        keys.Reset();
        Assert.False(keys.Win32InputMode);
    }

    [Fact]
    public void OtherOutput_NeverSwitchesTheMode()
    {
        var keys = new TerminalKeys();
        keys.Watch(new byte[] { 0xe2, 0x94, 0x80, 0x1b, 0x5b, 0x3f, 0x32, 0x35, 0x68 });   // box char + ESC[?25h
        keys.Watch(Bytes("\u001b[?1049h\u001b[?2004h"));
        Assert.False(keys.Win32InputMode);
    }

    [Fact]
    public void PlainEnter_IsReturn_AndCtrlVIsTheKey()
    {
        Assert.Equal(new byte[] { 0x0d }, new TerminalKeys().Enter(false, false));
        Assert.Equal(new byte[] { 0x16 }, TerminalKeys.CtrlV);
    }

    // ---- dropped files -------------------------------------------------------------

    [Fact]
    public void DroppedFiles_BecomeTheirPaths_QuotedWhenNeeded()
    {
        Assert.Equal(@"C:\a\b.png", TerminalDrop.PathsAsText(new[] { @"C:\a\b.png" }));
        Assert.Equal("\"C:\\my pics\\b.png\"", TerminalDrop.PathsAsText(new[] { @"C:\my pics\b.png" }));
        Assert.Equal("C:\\a.txt \"C:\\b (1).txt\"", TerminalDrop.PathsAsText(new[] { @"C:\a.txt", "", @"C:\b (1).txt" }));
        Assert.Equal("", TerminalDrop.PathsAsText(Array.Empty<string>()));
    }

    // ---- look ----------------------------------------------------------------------

    [Fact]
    public void WithAProfileAndItsScheme_TheLookIsTheirs()
    {
        var look = TerminalLook.From(
            new WtProfileDraft { FontFace = "Cascadia Code", FontSize = 12 },
            new WtSchemeDraft { Foreground = "#aabbcc", Background = "#010203", Purple = "#880088", BrightPurple = "#ff00ff", SelectionBackground = "#ffffff" },
            Theme);

        Assert.StartsWith("'Cascadia Code', ", look.FontFamily);
        Assert.Equal(16, look.FontSize);                       // 12 pt = 16 px
        Assert.Equal("#aabbcc", look.Theme["foreground"]);
        Assert.Equal("#010203", look.Theme["background"]);
        Assert.Equal("#880088", look.Theme["magenta"]);        // the scheme's "purple"
        Assert.Equal("#ff00ff", look.Theme["brightMagenta"]);
        Assert.Equal("#ffffff55", look.Theme["selectionBackground"]);
        Assert.Equal(20, look.Theme.Count);                     // 16 colours + foreground, background, cursor, selection
    }

    [Fact]
    public void WithNoScheme_TheLookIsTheAppTheme()
    {
        var look = TerminalLook.From(null, null, Theme);
        Assert.Equal(TerminalLook.FallbackFonts, look.FontFamily);
        Assert.Equal(13, look.FontSize);
        Assert.Equal("#c8c9ca", look.Theme["foreground"]);
        Assert.Equal("#0a0b0c", look.Theme["background"]);
        Assert.Equal("#010203", look.Theme["cursor"]);
        Assert.False(look.Theme.ContainsKey("red"));
    }

    [Fact]
    public void ABrokenColourOrFont_IsLeftOut_NotPassedOn()
    {
        var look = TerminalLook.From(
            new WtProfileDraft { FontFace = "Bad'Font\\", FontSize = 400 },
            new WtSchemeDraft { Red = "red; } body { x", Green = "#12345", Blue = "#0000ff" },
            Theme);
        Assert.False(look.Theme.ContainsKey("red"));
        Assert.False(look.Theme.ContainsKey("green"));
        Assert.Equal("#0000ff", look.Theme["blue"]);
        Assert.StartsWith("'BadFont', ", look.FontFamily);
        Assert.Equal(13, look.FontSize);
        Assert.Equal("look", look.ToMessage()["t"]!.GetValue<string>());
    }

    // ---- the start line ------------------------------------------------------------

    [Fact]
    public void TheStartLine_RunsAScriptWithTheSetUpStepsAndTheCommand()
    {
        string dir = Directory.CreateTempSubdirectory("pt start ").FullName;
        try
        {
            var s = new Shortcut
            {
                Id = "abc123",
                Name = "Tool",
                Profile = "custom",
                Args = "\"C:\\Program Files\\tool\\run.cmd\" --flag \"two words\"",
                WorkingDirectory = dir,
                SetupSteps = "set A=1\r\n\r\n  set B=two words  ",
                WindowTitle = "ignored inside a tab",
            };
            var line = TerminalStartLine.For(s, null);
            Assert.Equal(dir, line.WorkingDirectory);
            Assert.StartsWith("cmd.exe /d /s /c \"\"", line.CommandLine);
            Assert.EndsWith(".cmd\"\"", line.CommandLine);

            string script = line.CommandLine["cmd.exe /d /s /c \"\"".Length..^2];
            var lines = File.ReadAllLines(script);
            Assert.Equal(new[] { "set A=1", "set B=two words", "\"C:\\Program Files\\tool\\run.cmd\" --flag \"two words\"" }, lines);
            File.Delete(script);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void TheStartLine_TakesAChosenArgumentSet_AndPowerShell()
    {
        var s = new Shortcut { Id = "p1", Name = "N", Profile = "custom", Args = "default-cmd", Shell = LaunchShell.PowerShell, WorkingDirectory = "C:\\" };
        var line = TerminalStartLine.For(s, "chosen-cmd --watch");
        Assert.StartsWith("powershell.exe -NoLogo -ExecutionPolicy Bypass -File \"", line.CommandLine);
        string script = line.CommandLine.Split('"')[1];
        Assert.EndsWith(".ps1", script);
        Assert.Equal(new[] { "chosen-cmd --watch" }, File.ReadAllLines(script));
        File.Delete(script);
    }

    [Fact]
    public void AClaudeShortcut_KeepsItsContinueFallback()
    {
        var s = new Shortcut { Id = "c1", Name = "Claude", Profile = "claude", Args = "--permission-mode auto --continue", WorkingDirectory = "C:\\" };
        var line = TerminalStartLine.For(s, null);
        string script = line.CommandLine["cmd.exe /d /s /c \"\"".Length..^2];
        Assert.Equal(new[] { "(claude --permission-mode auto --continue || claude --permission-mode auto)" }, File.ReadAllLines(script));
        File.Delete(script);
    }

    [Fact]
    public void TheShortcutForACommand_IsTheMatchingArgumentSet()
    {
        var s = new Shortcut
        {
            Id = "d1", Name = "Api", Profile = "custom", Args = "dotnet run",
            ArgVariants = new() { new ArgVariant { Name = "watch", Args = "dotnet watch run" } },
        };
        Assert.Same(s, ConsolidatedLauncherForm.ForCommand(s, null));
        Assert.Same(s, ConsolidatedLauncherForm.ForCommand(s, "something else"));
        Assert.Equal("dotnet watch run", ConsolidatedLauncherForm.ForCommand(s, "dotnet watch run").Args);
    }

    // ---- the row's process ---------------------------------------------------------

    [Fact]
    public void TheProgramOfATree_IsTheNearestNonShellDescendant()
    {
        var snap = new Dictionary<int, (int Parent, string Name)>
        {
            [100] = (1, "cmd.exe"),          // the holder's start
            [110] = (100, "conhost.exe"),
            [120] = (100, "cmd.exe"),        // the claude.cmd shim
            [130] = (120, "node.exe"),       // the program
            [140] = (130, "git.exe"),        // something it started
            [900] = (5, "node.exe"),         // a foreign node: never picked
        };
        Assert.Equal(130, ProcessProbe.MainOfTree(100, snap));
    }

    [Fact]
    public void APlainShell_IsItsOwnProgram()
    {
        var snap = new Dictionary<int, (int Parent, string Name)>
        {
            [100] = (1, "cmd.exe"),
            [110] = (100, "conhost.exe"),
            [900] = (5, "node.exe"),
        };
        Assert.Equal(100, ProcessProbe.MainOfTree(100, snap));
        Assert.Equal(777, ProcessProbe.MainOfTree(777, snap));   // not in the snapshot at all
    }

    // ---- shipped files -------------------------------------------------------------

    [Fact]
    public void TheThirdPartyScreenFiles_AreThePinnedOnes()
    {
        foreach (var (name, sha) in TerminalPage.ThirdParty)
            Assert.Equal(sha, Convert.ToHexString(SHA256.HashData(TerminalPage.Asset(name))).ToLowerInvariant());
    }

    [Fact]
    public void ThePage_HoldsEverything_AndLoadsNothingFromOutside()
    {
        string html = TerminalPage.Html();
        Assert.Contains("FitAddon", html);
        Assert.Contains("postMessageWithAdditionalObjects", html);
        Assert.Contains("<div id=\"t\">", html);
        Assert.DoesNotContain("<script src", html);
        Assert.DoesNotContain("<link", html);
        Assert.InRange(Encoding.UTF8.GetByteCount(html), 400_000, 1_500_000);   // under the 2 MB a page string may be
    }

    [Fact]
    public void TheShippedConsoleFiles_AreThePinnedOnes()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "termhost");
        Assert.Equal(ConPtySha, Sha(Path.Combine(folder, "conpty.dll")));
        Assert.Equal(OpenConsoleSha, Sha(Path.Combine(folder, "OpenConsole.exe")));
    }

    private const string ConPtySha = "e971856f89748dc3b458125e9afdd79b5e9574a7c937676116d3cbbd3b71f492";
    private const string OpenConsoleSha = "b17e48b07ef153b420f0a6e178bacd31fb4c3390e21ae746586213fc0719a775";

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
}
