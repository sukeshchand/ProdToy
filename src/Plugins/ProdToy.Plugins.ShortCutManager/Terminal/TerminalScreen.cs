using System.Text;

namespace ProdToy.Plugins.ShortCutManager.Terminal;

/// <summary>
/// A small terminal screen in memory: the kept output of a terminal is played
/// through it and the result read as plain text (no colours) - the screen and
/// its scroll back. It knows what full-screen programs use to draw: cursor
/// moves, erase, scroll regions, insert / delete, the second screen. Colours
/// and the rest are skipped. Nothing is written anywhere.
/// </summary>
sealed class TerminalScreen
{
    public const int ScrollbackMax = 2000;

    private readonly int _cols;
    private readonly int _rows;
    private char[][] _main;
    private char[][]? _alt;
    private readonly List<string> _scrollback = new();
    private int _x, _y, _savedX, _savedY, _top, _bottom;
    private bool _pendingWrap;
    private readonly Decoder _utf8 = Encoding.UTF8.GetDecoder();

    // escape sequence state
    private enum Mode { Text, Esc, Csi, Osc, OscEsc, Skip, SkipEsc, Charset }
    private Mode _mode;
    private readonly StringBuilder _csi = new();

    public TerminalScreen(int cols, int rows)
    {
        _cols = Math.Clamp(cols, 10, 500);
        _rows = Math.Clamp(rows, 3, 300);
        _main = Blank();
        _bottom = _rows - 1;
    }

    private char[][] Screen => _alt ?? _main;

    private char[][] Blank()
    {
        var s = new char[_rows][];
        for (int i = 0; i < _rows; i++) s[i] = NewLine();
        return s;
    }

    private char[] NewLine()
    {
        var l = new char[_cols];
        Array.Fill(l, ' ');
        return l;
    }

    /// <summary>Plays output bytes through the screen (UTF-8, cut anywhere).</summary>
    public void Feed(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[_utf8.GetCharCount(bytes, flush: false)];
        int n = _utf8.GetChars(bytes, chars, flush: false);
        for (int i = 0; i < n; i++) Put(chars[i]);
    }

    public void Feed(string text)
    {
        foreach (char c in text) Put(c);
    }

    /// <summary>The scroll back and the screen as lines, trailing spaces and
    /// trailing empty lines removed.</summary>
    public IReadOnlyList<string> Lines()
    {
        var lines = new List<string>(_scrollback);
        lines.AddRange(Screen.Select(l => new string(l).TrimEnd()));
        int end = lines.Count;
        while (end > 0 && lines[end - 1].Length == 0) end--;
        return lines.Take(end).ToList();
    }

    private void Put(char c)
    {
        switch (_mode)
        {
            case Mode.Text:
                Text(c);
                return;
            case Mode.Esc:
                Escape(c);
                return;
            case Mode.Csi:
                if (c >= 0x40 && c <= 0x7e)
                {
                    _mode = Mode.Text;
                    Csi(_csi.ToString(), c);
                    _csi.Clear();
                }
                else if (_csi.Length < 64) _csi.Append(c);
                else { _mode = Mode.Text; _csi.Clear(); }
                return;
            case Mode.Osc:
                if (c == '\a') _mode = Mode.Text;
                else if (c == '\u001b') _mode = Mode.OscEsc;
                return;
            case Mode.OscEsc:
                _mode = c == '\\' ? Mode.Text : Mode.Osc;
                return;
            case Mode.Skip:
                if (c == '\u001b') _mode = Mode.SkipEsc;
                return;
            case Mode.SkipEsc:
                _mode = c == '\\' ? Mode.Text : Mode.Skip;
                return;
            case Mode.Charset:
                _mode = Mode.Text;
                return;
        }
    }

    private void Text(char c)
    {
        switch (c)
        {
            case '\u001b': _mode = Mode.Esc; return;
            case '\r': _x = 0; _pendingWrap = false; return;
            case '\n': case '\v': case '\f': LineFeed(); return;
            case '\b': if (_x > 0) _x--; _pendingWrap = false; return;
            case '\t': _x = Math.Min(_cols - 1, (_x / 8 + 1) * 8); return;
            case '\a': return;
        }
        if (char.IsControl(c) || char.IsLowSurrogate(c)) return;
        if (_pendingWrap)
        {
            _x = 0;
            LineFeed();
            _pendingWrap = false;
        }
        Screen[_y][_x] = char.IsHighSurrogate(c) ? '?' : c;
        if (_x == _cols - 1) _pendingWrap = true;
        else _x++;
    }

    private void Escape(char c)
    {
        _mode = Mode.Text;
        switch (c)
        {
            case '[': _mode = Mode.Csi; _csi.Clear(); break;
            case ']': _mode = Mode.Osc; break;
            case 'P': case 'X': case '^': case '_': _mode = Mode.Skip; break;
            case '(': case ')': case '*': case '+': _mode = Mode.Charset; break;
            case '7': _savedX = _x; _savedY = _y; break;
            case '8': _x = _savedX; _y = _savedY; _pendingWrap = false; break;
            case 'D': LineFeed(); break;
            case 'E': _x = 0; LineFeed(); break;
            case 'M': ReverseIndex(); break;
            case 'c': Reset(); break;
        }
    }

    private void Reset()
    {
        _main = Blank();
        _alt = null;
        _x = _y = 0;
        _top = 0;
        _bottom = _rows - 1;
        _pendingWrap = false;
    }

    private void Csi(string p, char final)
    {
        bool priv = p.StartsWith('?') || p.StartsWith('>') || p.StartsWith('=');
        string body = priv ? p[1..] : p;
        var args = body.Split(';').Select(a => int.TryParse(a.Split(':')[0], out int v) ? v : 0).ToArray();
        int A(int i, int fallback) => i < args.Length && args[i] > 0 ? args[i] : fallback;
        _pendingWrap = false;

        if (priv)
        {
            if (p[0] == '?' && (final == 'h' || final == 'l'))
                foreach (int m in args) if (m is 1049 or 1047 or 47) AltScreen(final == 'h');
            return;
        }

        switch (final)
        {
            case 'A': _y = Math.Max(_y >= _top ? _top : 0, _y - A(0, 1)); break;
            case 'B': case 'e': _y = Math.Min(_y <= _bottom ? _bottom : _rows - 1, _y + A(0, 1)); break;
            case 'C': case 'a': _x = Math.Min(_cols - 1, _x + A(0, 1)); break;
            case 'D': _x = Math.Max(0, _x - A(0, 1)); break;
            case 'E': _x = 0; _y = Math.Min(_rows - 1, _y + A(0, 1)); break;
            case 'F': _x = 0; _y = Math.Max(0, _y - A(0, 1)); break;
            case 'G': case '`': _x = Math.Clamp(A(0, 1) - 1, 0, _cols - 1); break;
            case 'd': _y = Math.Clamp(A(0, 1) - 1, 0, _rows - 1); break;
            case 'H': case 'f':
                _y = Math.Clamp(A(0, 1) - 1, 0, _rows - 1);
                _x = Math.Clamp(A(1, 1) - 1, 0, _cols - 1);
                break;
            case 'J': Erase(args.Length > 0 ? args[0] : 0); break;
            case 'K': EraseLine(args.Length > 0 ? args[0] : 0); break;
            case 'X': for (int i = _x; i < Math.Min(_cols, _x + A(0, 1)); i++) Screen[_y][i] = ' '; break;
            case 'P':
            {
                int n = Math.Min(A(0, 1), _cols - _x);
                var line = Screen[_y];
                Array.Copy(line, _x + n, line, _x, _cols - _x - n);
                for (int i = _cols - n; i < _cols; i++) line[i] = ' ';
                break;
            }
            case '@':
            {
                int n = Math.Min(A(0, 1), _cols - _x);
                var line = Screen[_y];
                Array.Copy(line, _x, line, _x + n, _cols - _x - n);
                for (int i = _x; i < _x + n; i++) line[i] = ' ';
                break;
            }
            case 'L': if (_y >= _top && _y <= _bottom) for (int i = 0; i < A(0, 1); i++) ScrollDown(_y, _bottom); break;
            case 'M': if (_y >= _top && _y <= _bottom) for (int i = 0; i < A(0, 1); i++) ScrollUp(_y, _bottom, keep: false); break;
            case 'S': for (int i = 0; i < A(0, 1); i++) ScrollUp(_top, _bottom, keep: _top == 0); break;
            case 'T': for (int i = 0; i < A(0, 1); i++) ScrollDown(_top, _bottom); break;
            case 'r':
                _top = Math.Clamp(A(0, 1) - 1, 0, _rows - 1);
                _bottom = Math.Clamp(A(1, _rows) - 1, _top, _rows - 1);
                _x = 0;
                _y = 0;
                break;
            case 's': _savedX = _x; _savedY = _y; break;
            case 'u': _x = _savedX; _y = _savedY; break;
        }
    }

    private void AltScreen(bool on)
    {
        if (on && _alt == null)
        {
            _savedX = _x;
            _savedY = _y;
            _alt = Blank();
        }
        else if (!on && _alt != null)
        {
            _alt = null;
            _x = _savedX;
            _y = _savedY;
        }
    }

    private void Erase(int how)
    {
        var s = Screen;
        if (how == 0)
        {
            EraseLine(0);
            for (int y = _y + 1; y < _rows; y++) Array.Fill(s[y], ' ');
        }
        else if (how == 1)
        {
            EraseLine(1);
            for (int y = 0; y < _y; y++) Array.Fill(s[y], ' ');
        }
        else
        {
            if (how == 3) _scrollback.Clear();
            for (int y = 0; y < _rows; y++) Array.Fill(s[y], ' ');
        }
    }

    private void EraseLine(int how)
    {
        var line = Screen[_y];
        if (how == 0) for (int i = _x; i < _cols; i++) line[i] = ' ';
        else if (how == 1) for (int i = 0; i <= Math.Min(_x, _cols - 1); i++) line[i] = ' ';
        else Array.Fill(line, ' ');
    }

    private void LineFeed()
    {
        if (_y == _bottom) ScrollUp(_top, _bottom, keep: _top == 0);
        else if (_y < _rows - 1) _y++;
    }

    private void ReverseIndex()
    {
        if (_y == _top) ScrollDown(_top, _bottom);
        else if (_y > 0) _y--;
    }

    /// <summary>Lines top..bottom move up one; the top line goes to the scroll
    /// back (only on the main screen and a region that starts at the top).</summary>
    private void ScrollUp(int top, int bottom, bool keep)
    {
        var s = Screen;
        if (keep && _alt == null)
        {
            _scrollback.Add(new string(s[top]).TrimEnd());
            if (_scrollback.Count > ScrollbackMax) _scrollback.RemoveAt(0);
        }
        for (int y = top; y < bottom; y++) s[y] = s[y + 1];
        s[bottom] = NewLine();
    }

    private void ScrollDown(int top, int bottom)
    {
        var s = Screen;
        for (int y = bottom; y > top; y--) s[y] = s[y - 1];
        s[top] = NewLine();
    }
}
