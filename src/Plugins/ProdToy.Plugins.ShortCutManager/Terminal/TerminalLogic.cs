using System.Drawing;
using System.Text;
using System.Text.Json.Nodes;
using ProdToy.Sdk;
using ProdToy.Term;

namespace ProdToy.Plugins.ShortCutManager.Terminal;

/// <summary>
/// Which bytes a key becomes. The pseudo console can ask the screen for
/// "win32 input mode" (<c>ESC [ ? 9001 h</c>): keys then travel as full key
/// events, so a combination the plain terminal language cannot express
/// (Ctrl+Enter) still arrives as the real key. This class watches the output
/// for that switch and encodes the keys the screen hands over.
/// </summary>
sealed class TerminalKeys
{
    private const string On = "\u001b[?9001h";
    private const string Off = "\u001b[?9001l";
    private string _carry = "";

    /// <summary>The program's console asked for full key events.</summary>
    public bool Win32InputMode { get; private set; }

    /// <summary>Feed every output chunk through here. The switch may be cut
    /// across two chunks, so the last few bytes are kept for the next call.</summary>
    public void Watch(ReadOnlySpan<byte> output)
    {
        // The sequences are plain ASCII: Latin-1 keeps one byte = one char.
        string text = _carry + Encoding.Latin1.GetString(output);
        int on = text.LastIndexOf(On, StringComparison.Ordinal);
        int off = text.LastIndexOf(Off, StringComparison.Ordinal);
        if (on >= 0 || off >= 0) Win32InputMode = on > off;
        int keep = Math.Min(text.Length, On.Length - 1);
        _carry = text[^keep..];
    }

    /// <summary>A new program starts with the mode off.</summary>
    public void Reset()
    {
        Win32InputMode = false;
        _carry = "";
    }

    /// <summary>
    /// Enter with a modifier.
    ///   Shift+Enter → ESC CR, in both modes: the "new line, do not send"
    ///   key of command-line programs that read lines themselves. A real
    ///   Shift+Enter key event would reach such a program as a plain Enter.
    ///   Ctrl+Enter (with or without Shift) → the real key event in win32
    ///   input mode; a line feed otherwise.
    /// </summary>
    public byte[] Enter(bool ctrl, bool shift)
    {
        if (!ctrl) return shift ? new byte[] { 0x1b, 0x0d } : new byte[] { 0x0d };
        if (!Win32InputMode) return new byte[] { 0x0a };

        const int vkReturn = 13, scanReturn = 28, leftCtrl = 0x0008, shiftState = 0x0010;
        int state = leftCtrl | (shift ? shiftState : 0);
        return Encoding.ASCII.GetBytes(
            Win32Key(vkReturn, scanReturn, '\n', down: true, state) + Win32Key(vkReturn, scanReturn, '\n', down: false, state));
    }

    /// <summary>One key event in win32 input mode:
    /// <c>ESC [ Vk ; Sc ; Uc ; Kd ; Cs ; Rc _</c>.</summary>
    public static string Win32Key(int virtualKey, int scanCode, char unicodeChar, bool down, int controlState, int repeat = 1)
        => $"\u001b[{virtualKey};{scanCode};{(int)unicodeChar};{(down ? 1 : 0)};{controlState};{repeat}_";

    /// <summary>What Ctrl+V sends when the clipboard holds no text (a picture):
    /// the key itself, so the program reads the clipboard on its own.</summary>
    public static byte[] CtrlV => new byte[] { 0x16 };
}

/// <summary>Files dropped on a terminal become their paths, typed in — quoted
/// when a path has a space, several paths separated by one space.</summary>
static class TerminalDrop
{
    public static string PathsAsText(IEnumerable<string> paths)
        => string.Join(" ", paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Quote));

    private static string Quote(string path)
        => path.Any(c => char.IsWhiteSpace(c) || c is '&' or '(' or ')' or '^' or ';' or ',' or '=') ? "\"" + path + "\"" : path;
}

/// <summary>
/// How a terminal looks: font and colours from the shortcut's Windows Terminal
/// profile and its colour scheme when both are known, the app's theme
/// otherwise.
/// </summary>
sealed record TerminalLook(string FontFamily, int FontSize, IReadOnlyDictionary<string, string> Theme)
{
    public const string FallbackFonts = "Cascadia Mono, Consolas, monospace";

    public static TerminalLook From(WtProfileDraft? profile, WtSchemeDraft? scheme, PluginTheme theme)
    {
        string font = string.IsNullOrWhiteSpace(profile?.FontFace)
            ? FallbackFonts
            : "'" + profile!.FontFace.Replace("'", "").Replace("\\", "") + "', " + FallbackFonts;
        int size = profile?.FontSize is int s && s is >= 6 and <= 40 ? (int)Math.Round(s * 96.0 / 72.0) : 13;

        var colors = new Dictionary<string, string>();
        if (scheme != null)
        {
            void Set(string name, string value)
            {
                if (IsColor(value)) colors[name] = value;
            }
            Set("foreground", scheme.Foreground);
            Set("background", scheme.Background);
            Set("cursor", scheme.CursorColor);
            Set("black", scheme.Black);
            Set("red", scheme.Red);
            Set("green", scheme.Green);
            Set("yellow", scheme.Yellow);
            Set("blue", scheme.Blue);
            Set("magenta", scheme.Purple);
            Set("cyan", scheme.Cyan);
            Set("white", scheme.White);
            Set("brightBlack", scheme.BrightBlack);
            Set("brightRed", scheme.BrightRed);
            Set("brightGreen", scheme.BrightGreen);
            Set("brightYellow", scheme.BrightYellow);
            Set("brightBlue", scheme.BrightBlue);
            Set("brightMagenta", scheme.BrightPurple);
            Set("brightCyan", scheme.BrightCyan);
            Set("brightWhite", scheme.BrightWhite);
            // Windows Terminal draws the selection as a see-through layer.
            if (IsColor(scheme.SelectionBackground)) colors["selectionBackground"] = scheme.SelectionBackground + "55";
        }
        else
        {
            colors["foreground"] = Hex(theme.TextPrimary);
            colors["background"] = Hex(theme.BgDark);
            colors["cursor"] = Hex(theme.Primary);
            colors["selectionBackground"] = Hex(theme.Primary) + "55";
        }
        return new TerminalLook(font, size, colors);
    }

    public static bool IsColor(string? value)
        => value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);

    public static string Hex(Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";

    /// <summary>The message the screen applies.</summary>
    public JsonObject ToMessage()
    {
        var theme = new JsonObject();
        foreach (var pair in Theme) theme[pair.Key] = pair.Value;
        return new JsonObject { ["t"] = "look", ["fontFamily"] = FontFamily, ["fontSize"] = FontSize, ["theme"] = theme };
    }
}

/// <summary>What the holder is asked to start for a shortcut: the same parts
/// as the outside start (folder, set-up steps, command, arguments, continue
/// fallback), as a launch script run by the shortcut's shell.</summary>
sealed record TerminalStartLine(string CommandLine, string WorkingDirectory)
{
    public static TerminalStartLine For(Shortcut shortcut, string? commandOverride)
    {
        string script = ShortcutLauncher.WriteLaunchScript(shortcut, includeTitle: false, commandOverride);
        string line = shortcut.Shell == LaunchShell.PowerShell
            ? TermProtocol.PowerShellScriptCommandLine(script)
            : TermProtocol.CmdScriptCommandLine(script);
        return new TerminalStartLine(line, shortcut.WorkingDirectory ?? "");
    }
}
