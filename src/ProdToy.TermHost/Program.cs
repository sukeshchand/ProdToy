using System.Reflection;
using System.Security.Principal;
using ProdToy.Term;

namespace ProdToy.TermHost;

/// <summary>
/// The terminal holder: a small background process (no window) that owns the
/// pseudo consoles so the programs in them keep running while the app's
/// window is closed, restarted or updated. One per Windows user.
///
/// Arguments (all optional): <c>--pipe NAME</c> another pipe name (tests),
/// <c>--log FILE</c> where the small lifecycle log goes, <c>--grace SECONDS</c>
/// how long it stays after its last terminal ended.
/// </summary>
static class Program
{
    public static string Version =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    private static int Main(string[] args)
    {
        string? pipe = null, log = null;
        double grace = 10;
        for (int i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--pipe": pipe = args[++i]; break;
                case "--log": log = args[++i]; break;
                case "--grace":
                    if (double.TryParse(args[++i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double g) && g >= 0)
                        grace = g;
                    break;
            }
        }

        pipe ??= TermProtocol.PipeNameFor(WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName);

        // One holder per pipe name (= per user). A second start just leaves.
        using var mutex = new Mutex(true, @"Local\" + pipe, out bool first);
        if (!first) return 2;

        var api = PseudoConsoleApi.Load(AppContext.BaseDirectory);
        var server = new HolderServer(pipe, Version, api, new HolderLog(log), TimeSpan.FromSeconds(grace));
        server.RunAsync().GetAwaiter().GetResult();
        return 0;
    }
}
