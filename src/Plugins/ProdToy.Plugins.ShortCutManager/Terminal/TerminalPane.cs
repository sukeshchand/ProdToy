using System.Drawing;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using ProdToy.Sdk;

namespace ProdToy.Plugins.ShortCutManager.Terminal;

/// <summary>A pane of a split view: a browser pane or a terminal pane.</summary>
interface ISplitPane
{
    /// <summary>The ✕ (close this split) on the pane's toolbar was clicked.</summary>
    event Action? CloseRequested;

    void SetCloseButtonVisible(bool visible);
}

/// <summary>
/// One terminal on the right side of the Consolidated Launcher: a slim toolbar
/// and a real terminal screen. The program does not run here — it runs in the
/// terminal holder; this pane shows its output and sends it the keys. Nothing
/// the terminal shows is ever written to a file.
/// </summary>
sealed class TerminalPane : UserControl, ISplitPane
{
    private readonly PluginTheme _theme;
    private readonly WebView2 _webView;
    private readonly Label _nameLabel;
    private readonly Label _statusLabel;
    private readonly Button _runAgainBtn;
    private readonly Button _popOutBtn;
    private readonly Button _closeBtn;
    private readonly TerminalKeys _keys = new();
    private readonly List<byte[]> _pendingOut = new();
    private readonly TerminalLook _look;
    private bool _flushScheduled;
    private bool _pageReady;
    private bool _attached;
    private int _cols = 120, _rows = 30;
    private TermHostClient? _client;
    private int _terminalId;

    public event Action? CloseRequested;

    /// <summary>"Pop out": end it here and start it in its own window.</summary>
    public event Action? PopOutRequested;

    /// <summary>"Run again" on an ended terminal.</summary>
    public event Action? RunAgainRequested;

    /// <summary>The screen's size in characters, once it is known.</summary>
    public (int Cols, int Rows) Size => (_cols, _rows);

    public TerminalPane(PluginTheme theme, string name, TerminalLook look)
    {
        _theme = theme;
        _look = look;
        BackColor = theme.BgDark;

        _webView = new WebView2 { Dock = DockStyle.Fill, AllowExternalDrop = true };

        var toolbar = new Panel { Dock = DockStyle.Top, Height = 28, BackColor = theme.BgHeader };
        _nameLabel = new Label
        {
            Text = name,
            AutoSize = true,
            Location = new Point(8, 6),
            ForeColor = theme.TextPrimary,
            Font = new Font("Segoe UI Semibold", 9F),
            BackColor = Color.Transparent,
        };
        _statusLabel = new Label
        {
            Text = "starting…",
            AutoSize = true,
            ForeColor = theme.TextSecondary,
            Font = new Font("Segoe UI", 8.5F),
            BackColor = Color.Transparent,
        };
        _runAgainBtn = MakeButton("▶ Run again", 92, "Start this shortcut again in this tab");
        _runAgainBtn.Visible = false;
        _runAgainBtn.Click += (_, _) => RunAgainRequested?.Invoke();
        _popOutBtn = MakeButton("Pop out ↗", 78, "End it here and start it in its own window");
        _popOutBtn.Click += (_, _) => PopOutRequested?.Invoke();
        _closeBtn = MakeButton("✕", 24, "Close this split");
        _closeBtn.Visible = false;
        _closeBtn.Click += (_, _) => CloseRequested?.Invoke();

        toolbar.Controls.Add(_nameLabel);
        toolbar.Controls.Add(_statusLabel);
        toolbar.Controls.Add(_runAgainBtn);
        toolbar.Controls.Add(_popOutBtn);
        toolbar.Controls.Add(_closeBtn);
        toolbar.Resize += (_, _) => LayoutToolbar(toolbar);

        Controls.Add(_webView);
        Controls.Add(toolbar);
        LayoutToolbar(toolbar);
    }

    private Button MakeButton(string text, int width, string tooltip)
    {
        var b = new Button
        {
            Text = text,
            Size = new Size(width, 22),
            FlatStyle = FlatStyle.Flat,
            BackColor = _theme.BgDark,
            ForeColor = _theme.TextPrimary,
            Font = new Font("Segoe UI", 8.5F),
            Cursor = Cursors.Hand,
            TabStop = false,
        };
        b.FlatAppearance.BorderColor = _theme.Border;
        new ToolTip().SetToolTip(b, tooltip);
        return b;
    }

    private void LayoutToolbar(Panel toolbar)
    {
        int right = toolbar.ClientSize.Width - 4;
        foreach (var b in new[] { _closeBtn, _popOutBtn, _runAgainBtn })
        {
            if (!b.Visible) continue;
            right -= b.Width;
            b.Location = new Point(right, 3);
            right -= 4;
        }
        _statusLabel.Location = new Point(_nameLabel.Right + 8, 7);
    }

    public void SetCloseButtonVisible(bool visible)
    {
        _closeBtn.Visible = visible;
        if (_closeBtn.Parent is Panel toolbar) LayoutToolbar(toolbar);
    }

    public void SetStatus(string text) => _statusLabel.Text = text;

    /// <summary>Loads the screen. Safe to call once; the pane then waits for a
    /// terminal to be bound.</summary>
    public async Task InitAsync()
    {
        var environment = await ConsolidatedBrowserPane.GetSharedEnvironmentAsync();
        await _webView.EnsureCoreWebView2Async(environment);
        var settings = _webView.CoreWebView2.Settings;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;   // F5 / Ctrl+R belong to the program
        settings.AreDevToolsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        _webView.CoreWebView2.WebMessageReceived += OnWebMessage;
        _webView.CoreWebView2.NavigateToString(TerminalPage.Html());
    }

    /// <summary>Shows this terminal of the holder: repaints from its kept
    /// output, then follows it live.</summary>
    public void Bind(TermHostClient client, int terminalId)
    {
        Unbind();
        _client = client;
        _terminalId = terminalId;
        _attached = false;
        _keys.Reset();
        _runAgainBtn.Visible = false;
        if (_runAgainBtn.Parent is Panel toolbar) LayoutToolbar(toolbar);
        client.OutputReceived += OnOutput;
        if (_pageReady) _ = AttachAsync();
    }

    private void Unbind()
    {
        if (_client != null) _client.OutputReceived -= OnOutput;
        _client = null;
        lock (_pendingOut) _pendingOut.Clear();
    }

    private async Task AttachAsync()
    {
        var client = _client;
        if (client == null || _attached) return;
        _attached = true;
        Post(new JsonObject { ["t"] = "reset" });
        try
        {
            var attached = await client.AttachAsync(_terminalId);
            await client.ResizeAsync(_terminalId, _cols, _rows);
            if (attached.Running) SetStatus("running");
            else MarkEnded(attached.ExitCode);
            FocusTerminal();
        }
        catch (TermHostException ex)
        {
            SetStatus(ex.Message);
        }
    }

    /// <summary>The program ended: the last screen stays, with a line and a
    /// way to run it again.</summary>
    public void MarkEnded(int? exitCode)
    {
        string text = exitCode is int code ? $"ended, exit code {code}" : "ended";
        SetStatus(text);
        Post(new JsonObject { ["t"] = "note", ["s"] = "[" + text + "]" });
        Post(new JsonObject { ["t"] = "cursor", ["on"] = false });
        _runAgainBtn.Visible = true;
        if (_runAgainBtn.Parent is Panel toolbar) LayoutToolbar(toolbar);
    }

    /// <summary>The holder went away: nothing runs any more.</summary>
    public void MarkHolderGone()
    {
        Unbind();
        MarkEnded(null);
    }

    public void FocusTerminal()
    {
        if (!_pageReady) return;
        try
        {
            _webView.Focus();
            Post(new JsonObject { ["t"] = "focus" });
        }
        catch (Exception) { /* not shown yet */ }
    }

    // ---- output: holder → screen ---------------------------------------------------

    private void OnOutput(int terminalId, byte[] data)
    {
        if (terminalId != _terminalId) return;
        bool schedule;
        lock (_pendingOut)
        {
            _keys.Watch(data);
            _pendingOut.Add(data);
            schedule = !_flushScheduled;
            _flushScheduled = true;
        }
        if (!schedule) return;
        try { BeginInvoke(new Action(FlushOutput)); }
        catch (InvalidOperationException) { lock (_pendingOut) _flushScheduled = false; }
    }

    private void FlushOutput()
    {
        byte[] all;
        lock (_pendingOut)
        {
            _flushScheduled = false;
            if (_pendingOut.Count == 0) return;
            int total = _pendingOut.Sum(c => c.Length);
            all = new byte[total];
            int at = 0;
            foreach (var chunk in _pendingOut)
            {
                Buffer.BlockCopy(chunk, 0, all, at, chunk.Length);
                at += chunk.Length;
            }
            _pendingOut.Clear();
        }
        Post(new JsonObject { ["t"] = "out", ["d"] = Convert.ToBase64String(all) });
    }

    private void Post(JsonObject message)
    {
        if (!_pageReady || IsDisposed) return;
        try { _webView.CoreWebView2?.PostWebMessageAsJson(message.ToJsonString()); }
        catch (Exception) { /* the page is closing */ }
    }

    // ---- input: screen → holder ----------------------------------------------------

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonElement m;
        try { m = JsonDocument.Parse(e.WebMessageAsJson).RootElement; }
        catch (Exception) { return; }
        if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("t", out var type)) return;

        switch (type.GetString())
        {
            case "ready":
                ReadSize(m);
                _pageReady = true;
                Post(_look.ToMessage());
                if (_client != null) _ = AttachAsync();
                break;

            case "size":
                ReadSize(m);
                if (_attached) _ = _client?.ResizeAsync(_terminalId, _cols, _rows);
                break;

            case "in":
                if (m.TryGetProperty("d", out var d) && d.GetString() is { } b64)
                {
                    try { Send(Convert.FromBase64String(b64)); }
                    catch (FormatException) { }
                }
                break;

            case "key":
                if (m.TryGetProperty("k", out var k) && k.GetString() == "Enter")
                    Send(_keys.Enter(Flag(m, "c"), Flag(m, "s")));
                break;

            case "copy":
                if (m.TryGetProperty("s", out var s) && s.GetString() is { Length: > 0 } text)
                {
                    try { Clipboard.SetText(text); } catch (Exception) { /* clipboard busy */ }
                }
                break;

            case "paste":
                Paste();
                break;

            case "drop":
                var paths = new List<string>();
                foreach (var o in e.AdditionalObjects)
                    if (o is CoreWebView2File file && !string.IsNullOrEmpty(file.Path)) paths.Add(file.Path);
                if (paths.Count > 0)
                {
                    Post(new JsonObject { ["t"] = "paste", ["s"] = TerminalDrop.PathsAsText(paths) });
                    FocusTerminal();
                }
                break;
        }
    }

    private void ReadSize(JsonElement m)
    {
        if (m.TryGetProperty("cols", out var c) && c.TryGetInt32(out int cols) && cols > 0) _cols = cols;
        if (m.TryGetProperty("rows", out var r) && r.TryGetInt32(out int rows) && rows > 0) _rows = rows;
    }

    private static bool Flag(JsonElement m, string name)
        => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private void Paste()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                // The screen wraps it as a paste, so a program never mistakes a
                // pasted line break for Enter.
                Post(new JsonObject { ["t"] = "paste", ["s"] = Clipboard.GetText() });
            }
            else if (Clipboard.ContainsImage())
            {
                // No text to paste: hand the key to the program, which reads the
                // picture from the clipboard itself.
                Send(TerminalKeys.CtrlV);
            }
        }
        catch (Exception) { /* clipboard busy */ }
    }

    private void Send(byte[] data)
    {
        if (data.Length == 0 || !_attached) return;
        _ = _client?.InputAsync(_terminalId, data);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            var client = _client;
            int id = _terminalId;
            Unbind();
            if (client != null && id != 0) _ = client.DetachAsync(id);
            try { _webView.Dispose(); } catch (Exception) { }
        }
        base.Dispose(disposing);
    }
}

/// <summary>The terminal screen's page, put together from the files embedded
/// in the plugin. Nothing is loaded from the internet.</summary>
static class TerminalPage
{
    /// <summary>The shipped third-party files and their SHA-256, pinned: a
    /// changed file fails the unit test before it can ship.</summary>
    public static readonly (string Name, string Sha256)[] ThirdParty =
    {
        ("xterm.js", "14903579ff54664cd72f8e8699e6961a6272c21863ec1c3b118cdc8af5d4a972"),
        ("xterm.css", "854a7c0fb70e8b1a083c16797ab827299fb18744f5ad34f227b48337e33293c6"),
        ("addon-fit.js", "ba3ea256ce0620a0992a197d6c9baea64823fc93d8da07a9e366ca9943c18527"),
    };

    public static byte[] Asset(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ProdToy.Term." + name)
            ?? throw new InvalidOperationException("The terminal screen's file is missing from the plugin: " + name);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static string Text(string name) => Encoding.UTF8.GetString(Asset(name)).TrimStart('﻿');

    public static string Html()
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html><head><meta charset=\"utf-8\"><style>");
        sb.Append(Text("xterm.css"));
        sb.Append("html,body{height:100%;margin:0;background:#0c0c0c;overflow:hidden}");
        sb.Append("#t{position:absolute;top:4px;left:6px;right:0;bottom:0}");
        sb.Append("</style></head><body><div id=\"t\"></div><script>");
        sb.Append(Text("xterm.js"));
        sb.Append("</script><script>");
        sb.Append(Text("addon-fit.js"));
        sb.Append("</script><script>");
        sb.Append(Text("terminal.js"));
        sb.Append("</script></body></html>");
        return sb.ToString();
    }
}
