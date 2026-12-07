using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ProdToy.Term;

namespace ProdToy.TermHost;

/// <summary>
/// One program behind one pseudo console. The holder is its parent; the whole
/// process tree sits in one job, so ending the terminal ends everything it
/// started. The latest output is kept in memory (never on disk) to repaint a
/// viewer that attaches later.
/// </summary>
sealed class HeldTerminal : IDisposable
{
    private readonly PseudoConsoleApi _api;
    private readonly object _gate = new();
    private readonly byte[] _tail = new byte[TermProtocol.TailBytes];
    private int _tailStart;
    private int _tailLength;
    private IntPtr _hpc;
    private IntPtr _process;
    private IntPtr _job;
    private FileStream? _input;
    private FileStream? _output;
    private bool _closed;
    private bool _waiting;

    public int Id { get; }
    public string Key { get; }
    public string Name { get; }
    public string? Group { get; }
    public int Pid { get; private set; }
    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public bool Running { get; private set; }
    public int? ExitCode { get; private set; }

    /// <summary>This terminal's secret, given to its program as
    /// <see cref="TermProtocol.TerminalEnvVar"/>: a request that carries it
    /// comes from inside this terminal. Never logged, never listed.</summary>
    public string Secret { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    /// <summary>When a person last typed into it (a key from a viewer, not a delivery).</summary>
    public DateTime? LastInputUtc { get; private set; }

    /// <summary>The program asked for bracketed paste (watched in its output).</summary>
    public bool BracketedPaste { get; private set; }

    private string _pasteCarry = "";
    private readonly object _deliverGate = new();

    /// <summary>Output as it arrives (called on the reader thread, inside the
    /// same lock that guards the tail, so a viewer that attaches gets the tail
    /// and then every later byte, with none lost or doubled).</summary>
    public event Action<HeldTerminal, byte[]>? Output;

    /// <summary>The program ended and its last output was read.</summary>
    public event Action<HeldTerminal>? Exited;

    public HeldTerminal(PseudoConsoleApi api, int id, string key, string name, string? group)
    {
        _api = api;
        Id = id;
        Key = key;
        Name = name;
        Group = group;
    }

    public TermInfo Info() => new(Id, Key, Name, Pid, StartedUtc, Running, ExitCode, Cols, Rows, Group)
    {
        LastInputUtc = LastInputUtc,
        BracketedPaste = BracketedPaste,
    };

    public void Start(string commandLine, string workingDirectory, int cols, int rows, IReadOnlyDictionary<string, string>? environment)
    {
        Cols = Clamp(cols, 20, 500, 120);
        Rows = Clamp(rows, 5, 300, 30);

        if (!Native.CreatePipe(out var inRead, out var inWrite, IntPtr.Zero, 0)) throw Native.LastError("CreatePipe");
        if (!Native.CreatePipe(out var outRead, out var outWrite, IntPtr.Zero, 0))
        {
            inRead.Dispose();
            inWrite.Dispose();
            throw Native.LastError("CreatePipe");
        }

        IntPtr attributes = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;
        var pi = default(Native.PROCESS_INFORMATION);
        try
        {
            _hpc = _api.Create((short)Cols, (short)Rows, inRead, outWrite);

            IntPtr size = IntPtr.Zero;
            Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            if (!Native.InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) throw Native.LastError("InitializeProcThreadAttributeList");
            if (!Native.UpdateProcThreadAttribute(attributes, 0, Native.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, _hpc, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw Native.LastError("UpdateProcThreadAttribute");

            var startup = new Native.STARTUPINFOEX { lpAttributeList = attributes };
            startup.StartupInfo.cb = Marshal.SizeOf<Native.STARTUPINFOEX>();
            // No std handles of ours: the program gets the pseudo console's.
            startup.StartupInfo.dwFlags = Native.STARTF_USESTDHANDLES;

            // The program's environment always carries this terminal's secret.
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (environment is { Count: > 0 })
            {
                foreach (var pair in environment) env[pair.Key] = pair.Value;
            }
            else
            {
                foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                    if (e.Key is string k && e.Value is string v) env[k] = v;
            }
            env[TermProtocol.TerminalEnvVar] = Secret;
            envBlock = Marshal.StringToHGlobalUni(TermProtocol.EnvironmentBlock(env));

            _job = Native.CreateJobObjectW(IntPtr.Zero, null);
            if (_job == IntPtr.Zero) throw Native.LastError("CreateJobObject");
            var limits = new Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            limits.BasicLimitInformation.LimitFlags = Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            if (!Native.SetInformationJobObject(_job, Native.JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
                throw Native.LastError("SetInformationJobObject");

            string? cwd = Directory.Exists(workingDirectory) ? workingDirectory : null;
            // Suspended, so it is inside the job before it can start a child.
            uint flags = Native.EXTENDED_STARTUPINFO_PRESENT | Native.CREATE_UNICODE_ENVIRONMENT | Native.CREATE_SUSPENDED;
            if (!Native.CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false, flags, envBlock, cwd, ref startup, out pi))
                throw Native.LastError("The program could not be started: CreateProcess");

            if (!Native.AssignProcessToJobObject(_job, pi.hProcess))
            {
                var error = Native.LastError("AssignProcessToJobObject");
                Native.TerminateProcess(pi.hProcess, 1);
                throw error;
            }

            _process = pi.hProcess;
            Pid = pi.dwProcessId;
            Running = true;
            _input = new FileStream(inWrite, FileAccess.Write, 1, false);
            _output = new FileStream(outRead, FileAccess.Read, 1, false);
            inWrite = null!;
            outRead = null!;

            Native.ResumeThread(pi.hThread);
            Native.CloseHandle(pi.hThread);
            pi.hThread = IntPtr.Zero;

            _waiting = true;
            new Thread(ReadLoop) { IsBackground = true, Name = "term-out-" + Id }.Start();
            new Thread(WaitLoop) { IsBackground = true, Name = "term-wait-" + Id }.Start();
        }
        catch
        {
            if (pi.hThread != IntPtr.Zero) Native.CloseHandle(pi.hThread);
            Dispose();
            throw;
        }
        finally
        {
            // The pseudo console holds its own copies of these two ends.
            inRead.Dispose();
            outWrite.Dispose();
            inWrite?.Dispose();
            outRead?.Dispose();
            if (attributes != IntPtr.Zero)
            {
                Native.DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
            if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
        }
    }

    private static int Clamp(int value, int min, int max, int fallback)
        => value <= 0 ? fallback : Math.Min(max, Math.Max(min, value));

    private void ReadLoop()
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                int n = _output!.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                var chunk = buffer.AsSpan(0, n).ToArray();
                lock (_gate)
                {
                    AppendTail(chunk);
                    WatchPaste(chunk);
                    Output?.Invoke(this, chunk);
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }

        lock (_gate) Running = false;
        Exited?.Invoke(this);
    }

    private void WaitLoop()
    {
        IntPtr process = _process;
        if (process == IntPtr.Zero) return;
        Native.WaitForSingleObject(process, Native.INFINITE);
        if (Native.GetExitCodeProcess(process, out uint code)) ExitCode = unchecked((int)code);
        lock (_gate) _process = IntPtr.Zero;
        Native.CloseHandle(process);
        // The root program is gone: end what it left behind, then close the
        // console so the reader sees the end of the output.
        ClosePseudoConsole();
    }

    private void ClosePseudoConsole()
    {
        IntPtr hpc, job;
        lock (_gate)
        {
            hpc = _hpc;
            _hpc = IntPtr.Zero;
            job = _job;
        }
        if (job != IntPtr.Zero) Native.TerminateJobObject(job, 1);
        if (hpc != IntPtr.Zero)
        {
            try { _api.Close(hpc); } catch { }
        }
    }

    private void AppendTail(byte[] chunk)
    {
        int length = chunk.Length;
        int offset = 0;
        if (length >= _tail.Length)
        {
            offset = length - _tail.Length;
            length = _tail.Length;
            _tailStart = 0;
            _tailLength = 0;
        }
        for (int i = 0; i < length; i++)
        {
            int at = (_tailStart + _tailLength) % _tail.Length;
            _tail[at] = chunk[offset + i];
            if (_tailLength < _tail.Length) _tailLength++;
            else _tailStart = (_tailStart + 1) % _tail.Length;
        }
    }

    /// <summary>Follows the program's bracketed-paste switch; the switch may be
    /// cut across two chunks, so the last bytes are kept for the next one.</summary>
    private void WatchPaste(byte[] chunk)
    {
        const string on = "\u001b[?2004h", off = "\u001b[?2004l";
        string text = _pasteCarry + Encoding.Latin1.GetString(chunk);
        int a = text.LastIndexOf(on, StringComparison.Ordinal);
        int b = text.LastIndexOf(off, StringComparison.Ordinal);
        if (a >= 0 || b >= 0) BracketedPaste = a > b;
        _pasteCarry = text.Length > 8 ? text[^8..] : text;
    }

    /// <summary>A person's keys from a viewer: written, and the time kept (a
    /// delivery waits while the person has an unfinished line).</summary>
    public void WriteFromPerson(ReadOnlySpan<byte> data)
    {
        LastInputUtc = DateTime.UtcNow;
        Write(data);
    }

    /// <summary>
    /// A marked message from another terminal: one bracketed paste, a short
    /// pause, then Enter. Refused when the program ended, when a person typed
    /// after <paramref name="idleSinceUtc"/>, or when a text of several lines
    /// would arrive line by line (the program has no bracketed paste).
    /// </summary>
    public (bool Done, string Reason) Deliver(string text, DateTime idleSinceUtc)
    {
        lock (_deliverGate)
        {
            if (!Running) return (false, "ended");
            if (LastInputUtc is { } typed && typed > idleSinceUtc) return (false, "typing");
            string clean = TermText.Clean(text).Replace("\n", "\r");
            if (clean.Contains('\r') && !BracketedPaste) return (false, "no-paste");

            string block = BracketedPaste ? TermProtocol.PasteStart + clean + TermProtocol.PasteEnd : clean;
            Write(Encoding.UTF8.GetBytes(block));
            Thread.Sleep(150); // the program reads the block before the Enter that sends it
            if (LastInputUtc is { } late && late > idleSinceUtc) return (false, "typing");
            Write(new byte[] { 0x0d });
            return (true, "");
        }
    }

    /// <summary>Runs <paramref name="withTail"/> with the kept output while no
    /// new output can arrive: what it registers there (a subscriber) gets
    /// exactly the bytes after the tail.</summary>
    public void WithTail(Action<byte[]> withTail)
    {
        lock (_gate)
        {
            var copy = new byte[_tailLength];
            for (int i = 0; i < _tailLength; i++) copy[i] = _tail[(_tailStart + i) % _tail.Length];
            withTail(copy);
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        var input = _input;
        if (input == null || !Running) return;
        try
        {
            lock (input)
            {
                input.Write(data);
                input.Flush();
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public void Resize(int cols, int rows)
    {
        cols = Clamp(cols, 20, 500, Cols);
        rows = Clamp(rows, 5, 300, Rows);
        lock (_gate)
        {
            if (_hpc == IntPtr.Zero || (cols == Cols && rows == Rows)) return;
            Cols = cols;
            Rows = rows;
            _api.Resize(_hpc, (short)cols, (short)rows);
        }
    }

    /// <summary>Ends the program and everything it started.</summary>
    public void End()
    {
        IntPtr job;
        lock (_gate) job = _job;
        if (job != IntPtr.Zero) Native.TerminateJobObject(job, 1);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
        }
        ClosePseudoConsole();
        try { _input?.Dispose(); } catch { }
        try { _output?.Dispose(); } catch { }
        IntPtr job, process;
        lock (_gate)
        {
            job = _job;
            _job = IntPtr.Zero;
            process = _process;
            if (!_waiting) _process = IntPtr.Zero;
        }
        // Closing the job ends anything still in it (kill on close).
        if (job != IntPtr.Zero) Native.CloseHandle(job);
        // Once the wait thread runs, it owns the process handle and closes it.
        if (process != IntPtr.Zero && !_waiting) Native.CloseHandle(process);
    }
}
