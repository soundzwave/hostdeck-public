using System.Globalization;
using Hostdeck.Terminal;

namespace Hostdeck.UI;

/// <summary>Bottom line of an SSH tab, as in MobaXterm: CPU, memory, disk, network and uptime of the host.</summary>
sealed class MonitorBar : Control
{
    const TextFormatFlags Flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                                  TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    readonly ToolTip tip = new() { InitialDelay = 400, AutoPopDelay = 20000 };
    HostStats? stats;
    string? message;

    public MonitorBar()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Theme.Strip;
        Font = new Font("Segoe UI", 8.5F);
        Height = 24;
    }

    int S(int v) => LogicalToDeviceUnits(v);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Height = S(24);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Height = S(24);
    }

    public void SetStats(HostStats value)
    {
        stats = value;
        message = null;
        Visible = true;
        // Where CPU time and memory go (Linux), to compare with top/htop; the same text is not set again
        // every 5 s, so an open tooltip stays put.
        var text = value.Detail.Length > 0 ? value.Detail : null;
        if (tip.GetToolTip(this) != (text ?? "")) tip.SetToolTip(this, text);
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) tip.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>A dim note instead of the figures ("connecting…", "not available: …").</summary>
    public void SetMessage(string text)
    {
        stats = null;
        message = text;
        Visible = true;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Strip);
        using (var line = new Pen(Theme.Border)) g.DrawLine(line, 0, 0, Width, 0);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var x = S(10);
        if (message != null)
        {
            Draw(g, message, ref x, Theme.TextDim);
            return;
        }
        if (stats is not { } s) return;

        void Item(string label, double? percent, string value)
        {
            Draw(g, label, ref x, Theme.TextDim);
            x += S(6);
            if (percent is { } p)
            {
                Meter(g, new Rectangle(x, (Height - S(6)) / 2 + 1, S(36), S(6)), p);
                x += S(36) + S(6);
            }
            Draw(g, value, ref x, Theme.Text);
            x += S(20);
        }

        if (s.Cpu is { } cpu) Item("CPU", cpu, $"{cpu:0}%");
        else if (s.Load != null) Item("CPU", null, "…");
        if (s.Load is { } la) Item("LA", null, string.Join("  ", la.Select(v => v.ToString("0.00", Inv))));
        if (s.MemTotal is > 0 and { } memTotal && s.MemUsed is { } memUsed)
            Item("RAM", 100.0 * memUsed / memTotal, $"{Bytes(memUsed)} / {Bytes(memTotal)}");
        if (s.DiskTotal is > 0 and { } diskTotal && s.DiskUsed is { } diskUsed)
            Item(Lang.T("Disk"), 100.0 * diskUsed / diskTotal, $"{Bytes(diskUsed)} / {Bytes(diskTotal)}");
        if (s.RxRate is { } rx && s.TxRate is { } tx) Item(Lang.T("Network"), null, $"↓ {Bits(rx)}   ↑ {Bits(tx)}");
        if (s.Uptime is { } up) Item(Lang.T("Uptime"), null, Uptime(up));

        // The system on the right, if it fits.
        var width = TextRenderer.MeasureText(g, s.System, Font, Size.Empty, Flags).Width;
        var left = Width - width - S(12);
        if (s.System.Length > 0 && left > x) Draw(g, s.System, ref left, Theme.TextDim);
    }

    void Draw(Graphics g, string text, ref int x, Color color)
    {
        var width = TextRenderer.MeasureText(g, text, Font, Size.Empty, Flags).Width;
        TextRenderer.DrawText(g, text, Font, new Rectangle(x, 1, width + S(2), Height - 1), color, Flags);
        x += width;
    }

    void Meter(Graphics g, Rectangle r, double percent)
    {
        using (var track = Theme.RoundRect(r, r.Height / 2f))
        using (var b = new SolidBrush(Theme.Hover))
            g.FillPath(b, track);
        var w = (float)(r.Width * Math.Clamp(percent, 0, 100) / 100);
        if (w < 1) return;
        using var fill = Theme.RoundRect(new RectangleF(r.Left, r.Top, Math.Max(w, r.Height), r.Height), r.Height / 2f);
        using var brush = new SolidBrush(percent < 70 ? Theme.Ssh : percent < 90 ? Theme.Busy : Theme.Bad);
        g.FillPath(brush, fill);
    }

    /// <summary>212 MiB, 1.0 GiB.</summary>
    static string Bytes(double n)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var i = 0;
        while (n >= 1024 && i < units.Length - 1)
        {
            n /= 1024;
            i++;
        }
        return (n < 10 && i > 0 ? n.ToString("0.0", Inv) : n.ToString("0", Inv)) + " " + units[i];
    }

    /// <summary>Bytes per second as bits per second: 340 kbit/s, 1.2 Mbit/s.</summary>
    static string Bits(double bytesPerSecond)
    {
        var n = bytesPerSecond * 8;
        string[] units = ["bit/s", "kbit/s", "Mbit/s", "Gbit/s"];
        var i = 0;
        while (n >= 1000 && i < units.Length - 1)
        {
            n /= 1000;
            i++;
        }
        return (n < 10 && i > 0 ? n.ToString("0.0", Inv) : n.ToString("0", Inv)) + " " + units[i];
    }

    static string Uptime(TimeSpan t) =>
        t.TotalDays >= 1 ? Lang.T("{0}d {1}h", (int)t.TotalDays, t.Hours)
        : t.TotalHours >= 1 ? Lang.T("{0}h {1}m", t.Hours, t.Minutes)
        : Lang.T("{0}m", t.Minutes);
}
