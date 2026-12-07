using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ProdToy.TermHost;

/// <summary>The Windows calls the holder needs: pipes, the pseudo console,
/// process creation with an attribute list, and job objects.</summary>
static class Native
{
    public const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    public const uint CREATE_SUSPENDED = 0x00000004;
    public const int STARTF_USESTDHANDLES = 0x00000100;
    public static readonly IntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = (IntPtr)0x00020016;
    public const uint INFINITE = 0xFFFFFFFF;
    public const int JobObjectExtendedLimitInformation = 9;
    public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    public struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, int nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessW(string? lpApplicationName, System.Text.StringBuilder lpCommandLine, IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpInfo, int cbInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    public static Win32Exception LastError(string what)
        => new(Marshal.GetLastWin32Error(), what + " failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
}

/// <summary>
/// The pseudo console calls, from the console package shipped beside the
/// holder (conpty.dll, which starts the OpenConsole.exe next to it) when it is
/// there, otherwise from Windows itself. The shipped one behaves the same on
/// every Windows build; the built-in one of an older build drops some replies.
/// </summary>
sealed class PseudoConsoleApi
{
    private delegate int CreateFn(Native.COORD size, IntPtr hInput, IntPtr hOutput, uint flags, out IntPtr hpc);
    private delegate int ResizeFn(IntPtr hpc, Native.COORD size);
    private delegate void CloseFn(IntPtr hpc);

    private readonly CreateFn? _create;
    private readonly ResizeFn? _resize;
    private readonly CloseFn? _close;

    /// <summary>"shipped" or "windows" — shown by the holder's status.</summary>
    public string Source { get; }

    private PseudoConsoleApi(CreateFn? create, ResizeFn? resize, CloseFn? close, string source)
    {
        _create = create;
        _resize = resize;
        _close = close;
        Source = source;
    }

    public static PseudoConsoleApi Load(string folder)
    {
        string dll = Path.Combine(folder, "conpty.dll");
        string host = Path.Combine(folder, "OpenConsole.exe");
        if (Environment.Is64BitProcess && RuntimeInformation.ProcessArchitecture == Architecture.X64
            && File.Exists(dll) && File.Exists(host)
            && NativeLibrary.TryLoad(dll, out IntPtr lib)
            && NativeLibrary.TryGetExport(lib, "ConptyCreatePseudoConsole", out IntPtr create)
            && NativeLibrary.TryGetExport(lib, "ConptyResizePseudoConsole", out IntPtr resize)
            && NativeLibrary.TryGetExport(lib, "ConptyClosePseudoConsole", out IntPtr close))
        {
            return new PseudoConsoleApi(
                Marshal.GetDelegateForFunctionPointer<CreateFn>(create),
                Marshal.GetDelegateForFunctionPointer<ResizeFn>(resize),
                Marshal.GetDelegateForFunctionPointer<CloseFn>(close),
                "shipped");
        }
        return new PseudoConsoleApi(null, null, null, "windows");
    }

    public IntPtr Create(short cols, short rows, SafeFileHandle input, SafeFileHandle output)
    {
        var size = new Native.COORD { X = cols, Y = rows };
        IntPtr hpc;
        int hr = _create != null
            ? _create(size, input.DangerousGetHandle(), output.DangerousGetHandle(), 0, out hpc)
            : Native.CreatePseudoConsole(size, input, output, 0, out hpc);
        if (hr != 0) throw new InvalidOperationException($"The pseudo console could not be created (0x{hr:X8}).");
        return hpc;
    }

    public void Resize(IntPtr hpc, short cols, short rows)
    {
        var size = new Native.COORD { X = cols, Y = rows };
        if (_resize != null) _resize(hpc, size);
        else Native.ResizePseudoConsole(hpc, size);
    }

    public void Close(IntPtr hpc)
    {
        if (_close != null) _close(hpc);
        else Native.ClosePseudoConsole(hpc);
    }
}
