using Hostdeck.Terminal;

namespace Hostdeck.UI;

/// <summary>A local shell this machine can start in a tab.</summary>
sealed record LocalShell(string Id, string Title, string CommandLine)
{
    public static IReadOnlyList<LocalShell> Available()
    {
        var list = new List<LocalShell>();
        var pwsh = FindPwsh();
        if (pwsh != null) list.Add(new LocalShell("pwsh", "PowerShell 7", $"\"{pwsh}\" -NoLogo"));
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        list.Add(new LocalShell("powershell", "Windows PowerShell", $"\"{Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe")}\" -NoLogo"));
        list.Add(new LocalShell("cmd", Lang.T("Command Prompt"), $"\"{Environment.GetEnvironmentVariable("ComSpec") ?? Path.Combine(system, "cmd.exe")}\""));
        return list;
    }

    public static LocalShell? Find(string id) => Available().FirstOrDefault(s => s.Id == id);

    static string? FindPwsh()
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var fixedPath = Path.Combine(programs, "PowerShell", "7", "pwsh.exe");
        if (File.Exists(fixedPath)) return fixedPath;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "pwsh.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }
}

/// <summary>cmd / PowerShell on this machine through ConPTY.</summary>
sealed class LocalShellView : TerminalView
{
    readonly LocalShell shell;
    PseudoConsoleProcess? process;
    Task writes = Task.CompletedTask;

    public LocalShell Shell => shell;
    public override string Title => shell.Title;
    protected override string EndedMessage =>
        lastExitCode is int code
            ? Lang.T("Process exited (code {0}). Press Enter to start again.", code)
            : Lang.T("Process exited. Press Enter to start again.");
    int? lastExitCode;

    public LocalShellView(LocalShell shell, AppData data) : base(data) => this.shell = shell;

    protected override void Start()
    {
        _ = StopAsync();
        var session = BeginSession();
        try
        {
            var p = PseudoConsoleProcess.Start(shell.CommandLine, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), (int)Cols, (int)Rows);
            process = p;
            SetState(TabState.Connected);
            StartReader(new ExitCodeStream(p, code => lastExitCode = code), session, "shell " + shell.Id);
        }
        catch (Exception ex)
        {
            Info(ex.Message, "error");
            SetState(TabState.Closed);
        }
    }

    protected override void Write(byte[] bytes)
    {
        var p = process;
        if (p == null) return;
        writes = writes.ContinueWith(_ =>
        {
            try
            {
                p.Input.Write(bytes);
                p.Input.Flush();
            }
            catch { }
        }, TaskScheduler.Default);
    }

    protected override void ResizeTerminal(uint cols, uint rows) => process?.Resize((int)cols, (int)rows);

    protected override Task StopAsync()
    {
        EndSessions();
        var p = process;
        process = null;
        return p == null ? Task.CompletedTask : Task.Run(p.Dispose);
    }

    /// <summary>Output stream that records the exit code when the program's output ends.</summary>
    sealed class ExitCodeStream(PseudoConsoleProcess process, Action<int?> ended) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = process.Output.Read(buffer, offset, count);
            if (n == 0) ended(process.ExitCode);
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
