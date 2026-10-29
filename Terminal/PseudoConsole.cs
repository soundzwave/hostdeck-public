using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Hostdeck.Terminal;

/// <summary>A console program attached to a Windows pseudo console (ConPTY, Windows 10 1809+): VT in, VT out.</summary>
sealed class PseudoConsoleProcess : IDisposable
{
    const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    const int STARTF_USESTDHANDLES = 0x00000100;
    static readonly IntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;

    readonly IntPtr console;
    int closed;
    int exitCode = int.MinValue;

    /// <summary>Keystrokes for the program (UTF-8, VT sequences).</summary>
    public Stream Input { get; }
    /// <summary>The program's screen output as VT; ends after the program exits.</summary>
    public Stream Output { get; }

    PseudoConsoleProcess(IntPtr console, SafeWaitHandle process, Stream input, Stream output)
    {
        this.console = console;
        Input = input;
        Output = output;
        // The output pipe only ends once the pseudo console is closed, so close it when the program exits.
        // This thread owns the process handle; the exit code is recorded before the output ends.
        new Thread(() =>
        {
            try
            {
                using var wait = new ManualResetEvent(false) { SafeWaitHandle = process };
                wait.WaitOne();
                if (GetExitCodeProcess(process, out var code)) Volatile.Write(ref exitCode, (int)code);
            }
            catch { }
            finally
            {
                CloseConsole();
            }
        })
        { IsBackground = true, Name = "conpty wait" }.Start();
    }

    public static PseudoConsoleProcess Start(string commandLine, string workingDirectory, int cols, int rows)
    {
        if (!CreatePipe(out var inputRead, out var inputWrite, IntPtr.Zero, 0) ||
            !CreatePipe(out var outputRead, out var outputWrite, IntPtr.Zero, 0))
            throw new InvalidOperationException("CreatePipe failed: " + Marshal.GetLastWin32Error());

        var hr = CreatePseudoConsole(new COORD((short)cols, (short)rows), inputRead, outputWrite, 0, out var console);
        // The pseudo console keeps its own duplicates of its pipe ends.
        inputRead.Dispose();
        outputWrite.Dispose();
        if (hr != 0) throw new InvalidOperationException($"CreatePseudoConsole failed: 0x{hr:X8}");

        var size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var attributes = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size) ||
                !UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, console, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new InvalidOperationException("ProcThreadAttribute failed: " + Marshal.GetLastWin32Error());

            var startup = new STARTUPINFOEX();
            startup.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            // No inherited std handles: the program must talk to the pseudo console only.
            startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
            startup.lpAttributeList = attributes;
            if (!CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                    EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero, workingDirectory, ref startup, out var info))
            {
                var error = Marshal.GetLastWin32Error();
                ClosePseudoConsole(console);
                throw new InvalidOperationException(Lang.T("Could not start “{0}” (error {1}).", commandLine, error));
            }
            CloseHandle(info.hThread);
            return new PseudoConsoleProcess(console, new SafeWaitHandle(info.hProcess, ownsHandle: true),
                new FileStream(inputWrite, FileAccess.Write, 1), new FileStream(outputRead, FileAccess.Read, 1));
        }
        finally
        {
            DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
        }
    }

    public void Resize(int cols, int rows)
    {
        if (closed == 0) ResizePseudoConsole(console, new COORD((short)cols, (short)rows));
    }

    /// <summary>Known once the program has exited (by the time <see cref="Output"/> ends).</summary>
    public int? ExitCode => Volatile.Read(ref exitCode) is var code && code != int.MinValue ? code : null;

    void CloseConsole()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0) ClosePseudoConsole(console);
    }

    /// <summary>Closing the pseudo console ends the program (it gets CTRL_CLOSE_EVENT).</summary>
    public void Dispose()
    {
        CloseConsole();
        try { Input.Dispose(); } catch { }
        try { Output.Dispose(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    readonly struct COORD(short x, short y)
    {
        readonly short X = x;
        readonly short Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, int size);
    [DllImport("kernel32.dll")]
    static extern int CreatePseudoConsole(COORD size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr console);
    [DllImport("kernel32.dll")]
    static extern int ResizePseudoConsole(IntPtr console, COORD size);
    [DllImport("kernel32.dll")]
    static extern void ClosePseudoConsole(IntPtr console);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);
    [DllImport("kernel32.dll")]
    static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessW(string? application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref STARTUPINFOEX startup, out PROCESS_INFORMATION info);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")]
    static extern bool GetExitCodeProcess(SafeWaitHandle process, out uint code);
}
