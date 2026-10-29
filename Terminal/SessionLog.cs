using System.Text;

namespace Hostdeck.Terminal;

/// <summary>
/// Plain-text log of a terminal session: escape sequences removed, backspace and carriage return applied
/// to the current line, optional time stamps. Thread-safe; writes after Dispose are ignored.
/// </summary>
sealed class SessionLog : IDisposable
{
    enum Esc { None, Esc, Csi, Osc, OscEsc, Charset }

    readonly StreamWriter writer;
    readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    readonly StringBuilder line = new();
    readonly bool timestamps;
    readonly object gate = new();
    char[] chars = new char[8192];
    Esc esc;
    bool pendingCr, disposed;

    public string FilePath { get; }

    /// <summary>"2026-10-28 17-05-12 core-router.log" in <paramref name="folder"/>.</summary>
    public static string FileFor(string folder, string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(title.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (safe.Length > 60) safe = safe[..60];
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd HH-mm-ss} {safe}.log");
    }

    public SessionLog(string path, bool timestamps)
    {
        FilePath = path;
        this.timestamps = timestamps;
        writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
    }

    /// <summary>Terminal output as it arrived (UTF-8, may split characters and escape sequences).</summary>
    public void Write(byte[] buffer, int offset, int count)
    {
        lock (gate)
        {
            if (disposed) return;
            if (chars.Length < count + 4) chars = new char[count + 4];
            var n = decoder.GetChars(buffer, offset, count, chars, 0);
            for (var i = 0; i < n; i++) Feed(chars[i]);
            writer.Flush(); // readable while the session runs
        }
    }

    /// <summary>A line of Hostdeck' own, e.g. "connected", set apart from the device output.</summary>
    public void Note(string text)
    {
        lock (gate)
        {
            if (disposed) return;
            if (line.Length > 0) EndLine();
            WriteLine($"--- {text} ---");
            writer.Flush();
        }
    }

    void Feed(char c)
    {
        switch (esc)
        {
            case Esc.Esc:
                esc = c switch
                {
                    '[' => Esc.Csi,
                    ']' or 'P' or '_' or '^' => Esc.Osc, // OSC, DCS, APC, PM: up to BEL or ESC \
                    '(' or ')' or '*' or '+' or '#' or '%' => Esc.Charset,
                    _ => Esc.None,
                };
                return;
            case Esc.Csi:
                if (c is >= '@' and <= '~')
                {
                    esc = Esc.None;
                    // ConPTY and full-screen output move the cursor to the next line instead of sending CR LF.
                    if (c is 'H' or 'f' or 'E' or 'd' && line.Length > 0)
                    {
                        pendingCr = false;
                        EndLine();
                    }
                }
                return;
            case Esc.Osc:
                if (c == '\a') esc = Esc.None;
                else if (c == '\x1b') esc = Esc.OscEsc;
                return;
            case Esc.OscEsc:
            case Esc.Charset:
                esc = Esc.None;
                return;
        }

        if (c == '\n')
        {
            pendingCr = false;
            EndLine();
            return;
        }
        if (pendingCr && c != '\r')
        {
            // CR without LF: the line is redrawn from the start (progress, prompts after --More--).
            // "\r\r\n" stays one line end.
            pendingCr = false;
            line.Clear();
        }
        switch (c)
        {
            case '\r': pendingCr = true; break;
            case '\x1b': esc = Esc.Esc; break;
            case '\b':
                if (line.Length > 0) line.Length--;
                break;
            case '\t': line.Append(c); break;
            default:
                if (c >= ' ' && c != '\x7f' && c is not (>= '\x80' and <= '\x9f')) line.Append(c);
                break;
        }
    }

    void EndLine()
    {
        WriteLine(line.ToString().TrimEnd());
        line.Clear();
    }

    void WriteLine(string text) => writer.WriteLine(timestamps ? $"[{DateTime.Now:HH:mm:ss}] {text}" : text);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            if (line.Length > 0) EndLine();
            disposed = true;
            writer.Dispose();
        }
    }
}
