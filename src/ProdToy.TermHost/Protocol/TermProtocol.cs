using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProdToy.Term;

/// <summary>
/// The messages between the terminal holder (the small background process that
/// owns every pseudo console) and a viewer (the Consolidated Launcher). This
/// file is compiled into both sides, so they can never disagree on the bytes.
///
/// One frame on the pipe: a 4-byte little-endian length (of type + payload),
/// one type byte, the payload. Control frames carry UTF-8 JSON; the two data
/// frames (<see cref="TermMsg.Output"/>, <see cref="TermMsg.Input"/>) carry a
/// 4-byte terminal id followed by raw bytes.
///
/// Compatibility rule: a side skips a frame type it does not know, and JSON
/// readers ignore unknown properties. New features are new types or new
/// properties — an older holder keeps working with a newer viewer.
/// </summary>
static class TermProtocol
{
    /// <summary>Raised only for a change an older side cannot skip.</summary>
    public const int Version = 1;

    /// <summary>A frame larger than this is a broken or hostile peer: the
    /// connection is dropped instead of allocating it.</summary>
    public const int MaxFrame = 8 * 1024 * 1024;

    /// <summary>How much of a terminal's latest output the holder keeps (in
    /// memory only) to repaint a viewer that attaches later.</summary>
    public const int TailBytes = 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The pipe of one Windows user. The SID keeps two users on the
    /// same PC apart; the pipe itself is opened for the current user only.</summary>
    public static string PipeNameFor(string userSid) => "ProdToy.TermHost." + userSid;

    /// <summary>A frame around bytes that are already the payload.</summary>
    public static byte[] RawFrame(TermMsg type, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, 1 + payload.Length);
        frame[4] = (byte)type;
        payload.CopyTo(frame.AsSpan(5));
        return frame;
    }

    /// <summary>A control frame: the body as JSON.</summary>
    public static byte[] Frame<T>(TermMsg type, T body) where T : class
        => RawFrame(type, JsonSerializer.SerializeToUtf8Bytes(body, Json));

    /// <summary>A data frame: the terminal id, then the bytes as they are.</summary>
    public static byte[] DataFrame(TermMsg type, int terminalId, ReadOnlySpan<byte> data)
    {
        var frame = new byte[9 + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, 5 + data.Length);
        frame[4] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(5), terminalId);
        data.CopyTo(frame.AsSpan(9));
        return frame;
    }

    /// <summary>Splits a data frame's payload. False = too short to hold an id.</summary>
    public static bool TryReadData(ReadOnlySpan<byte> payload, out int terminalId, out ReadOnlySpan<byte> data)
    {
        if (payload.Length < 4)
        {
            terminalId = 0;
            data = default;
            return false;
        }
        terminalId = BinaryPrimitives.ReadInt32LittleEndian(payload);
        data = payload[4..];
        return true;
    }

    public static T? Read<T>(ReadOnlySpan<byte> payload) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(payload, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>Reads one frame. Null = the peer closed the pipe (or sent a
    /// frame that cannot be valid).</summary>
    public static async Task<(TermMsg Type, byte[] Payload)?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var head = new byte[5];
        if (!await ReadExactAsync(stream, head, ct).ConfigureAwait(false)) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (length < 1 || length > MaxFrame) return null;
        var payload = new byte[length - 1];
        if (payload.Length > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false)) return null;
        return ((TermMsg)head[4], payload);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    /// <summary>
    /// The command line that runs a launch script in the shell, quoted so a
    /// path with spaces (and a .cmd behind it) starts correctly:
    /// <c>cmd.exe /d /s /c ""C:\path with space\run.cmd""</c>. With /s, cmd
    /// strips exactly the outer pair of quotes and runs the rest as written.
    /// </summary>
    public static string CmdScriptCommandLine(string scriptPath)
        => "cmd.exe /d /s /c \"\"" + scriptPath + "\"\"";

    /// <summary>The same for a PowerShell launch script.</summary>
    public static string PowerShellScriptCommandLine(string scriptPath)
        => "powershell.exe -NoLogo -ExecutionPolicy Bypass -File \"" + scriptPath + "\"";

    /// <summary>The Unicode environment block CreateProcess takes: sorted
    /// NAME=value pairs, each ended by a zero, the block by one more.</summary>
    public static string EnvironmentBlock(IReadOnlyDictionary<string, string> env)
    {
        var sb = new StringBuilder();
        foreach (var pair in env.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (pair.Key.Length == 0 || pair.Key.Contains('\0') || pair.Value.Contains('\0')) continue;
            sb.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }
        sb.Append('\0');
        return sb.ToString();
    }
}

/// <summary>The frame types. Numbers are fixed for ever; add, never reuse.</summary>
enum TermMsg : byte
{
    Hello = 1,
    HelloOk = 2,

    Start = 10,
    Started = 11,
    Error = 12,
    List = 13,
    ListResult = 14,
    Attach = 15,
    Attached = 16,
    Detach = 17,
    Resize = 18,
    End = 19,
    Ended = 20,
    Remove = 21,
    EndAll = 22,

    Output = 30,
    Input = 31,
    Exited = 32,
}

sealed record TermHello(int Protocol, string App);

sealed record TermHelloOk(int Protocol, string HolderVersion, int Pid);

/// <summary>Start a program in a new terminal. <see cref="Key"/> is the
/// viewer's own name for it (the shortcut): a key that already runs is not
/// started twice — the running one is returned.</summary>
sealed record TermStart(
    int RequestId,
    string Key,
    string Name,
    string CommandLine,
    string WorkingDirectory,
    int Cols,
    int Rows,
    Dictionary<string, string>? Environment = null,
    string? Group = null);

sealed record TermStarted(int RequestId, int Id, int Pid, bool AlreadyRunning);

sealed record TermError(int RequestId, string Message);

sealed record TermRequest(int RequestId, int Id = 0);

sealed record TermInfo(
    int Id,
    string Key,
    string Name,
    int Pid,
    DateTime StartedUtc,
    bool Running,
    int? ExitCode,
    int Cols,
    int Rows,
    string? Group = null);

sealed record TermListResult(int RequestId, List<TermInfo> Terminals);

sealed record TermAttached(int RequestId, int Id, int Cols, int Rows, bool Running, int? ExitCode);

sealed record TermResize(int Id, int Cols, int Rows);

sealed record TermExited(int Id, int ExitCode);
