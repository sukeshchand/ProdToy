using ProdToy.Term;

namespace ProdToy.Plugins.ShortCutManager.Terminal;

/// <summary>
/// The plugin's one connection to the terminal holder, shared by every open
/// launcher window. The holder is started on first use; when it goes away
/// (it ended after its last terminal, or it crashed) the next use connects or
/// starts again.
/// </summary>
static class TerminalHub
{
    private static readonly SemaphoreSlim s_lock = new(1, 1);
    private static TermHostClient? s_client;

    /// <summary>The app's root folder (set when the plugin starts): where the
    /// plugin's files are and where the holder's run folders go.</summary>
    public static string AppRoot { get; set; } = "";

    /// <summary>A terminal's program ended (terminal id, exit code). Raised on
    /// a background thread.</summary>
    public static event Action<int, int>? Exited;

    /// <summary>The holder went away: every terminal is gone. Background thread.</summary>
    public static event Action? HolderGone;

    /// <summary>The live connection, or null when there is none right now.</summary>
    public static TermHostClient? Current => s_client is { Connected: true } c ? c : null;

    private static string? LogFile
        => AppRoot.Length == 0 ? null : Path.Combine(AppRoot, "logs", "termhost.log");

    /// <summary>
    /// The connection to the holder. With <paramref name="start"/> false it only
    /// connects to a holder that already runs (null = none): looking never
    /// starts a background process.
    /// </summary>
    public static async Task<TermHostClient?> GetAsync(bool start)
    {
        if (Current is { } live) return live;
        await s_lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Current is { } again) return again;
            s_client?.Dispose();
            s_client = null;

            TermHostClient? client = start
                ? await TermHostLauncher.ConnectOrStartAsync(AppRoot, logFile: LogFile).ConfigureAwait(false)
                : await TermHostClient.TryConnectAsync(TermHostClient.DefaultPipeName(), 250).ConfigureAwait(false);
            if (client == null) return null;

            client.Exited += (id, code) => Exited?.Invoke(id, code);
            client.Disconnected += () =>
            {
                if (ReferenceEquals(s_client, client)) HolderGone?.Invoke();
            };
            s_client = client;
            return client;
        }
        finally
        {
            s_lock.Release();
        }
    }

    /// <summary>What the Doctor and the launcher show: is a holder running, and
    /// what does it hold. Never starts one.</summary>
    public static async Task<HolderStatus> StatusAsync()
    {
        try
        {
            var client = await GetAsync(start: false).ConfigureAwait(false);
            if (client == null) return new HolderStatus(false, "", TermProtocol.Version, new List<TermInfo>());
            var list = await client.ListAsync().ConfigureAwait(false);
            return new HolderStatus(true, client.Holder.HolderVersion, client.Holder.Protocol, list);
        }
        catch (TermHostException)
        {
            return new HolderStatus(false, "", TermProtocol.Version, new List<TermInfo>());
        }
    }

    /// <summary>Asks a running holder to end every terminal (the uninstaller's
    /// and "End all" paths). False = no holder was running.</summary>
    public static async Task<bool> EndAllAsync()
    {
        var client = await GetAsync(start: false).ConfigureAwait(false);
        if (client == null) return false;
        try { await client.EndAllAsync().ConfigureAwait(false); }
        catch (TermHostException) { }
        return true;
    }
}

/// <summary>A snapshot of the holder for the Doctor and the launcher's list.</summary>
sealed record HolderStatus(bool Running, string Version, int Protocol, List<TermInfo> Terminals)
{
    public int RunningCount => Terminals.Count(t => t.Running);

    /// <summary>The holder speaks an older message set than this app: what
    /// runs keeps running, newer features wait until it ended.</summary>
    public bool Older => Running && Protocol < TermProtocol.Version;

    /// <summary>The holder speaks a newer message set than this app knows.</summary>
    public bool Newer => Running && Protocol > TermProtocol.Version;

    public string Summary()
    {
        if (!Running) return "not running";
        string text = $"running (version {Version}), {RunningCount} terminal{(RunningCount == 1 ? "" : "s")}";
        if (Older) text += " — an older holder: new terminal features are available after its terminals ended";
        if (Newer) text += " — a newer holder than this app: update the app, or end its terminals";
        return text;
    }
}
