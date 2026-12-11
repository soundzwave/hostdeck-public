using System.Drawing.Drawing2D;

namespace Hostdeck.UI;

enum TabState { Starting, Connected, Closed }

/// <summary>Content shown under a tab: the hosts page, a terminal, an embedded WinBox window…</summary>
interface ITabContent
{
    string Title { get; }
    TabState State { get; }
    Device? Device { get; }
    /// <summary>Title or state changed.</summary>
    event Action? Changed;
    void Activate();
    Task CloseAsync();
}

/// <summary>
/// Tab headers only. Content controls live in a separate panel and are shown/hidden by the owner,
/// so reordering or restyling tabs never re-creates the window that hosts an embedded WinBox.
/// </summary>
sealed class TabStrip : Control
{
    public sealed class Tab(ITabContent content, Color accent)
    {
        public ITabContent Content { get; } = content;
        public Control View => (Control)Content;
        public Color Accent { get; } = accent;
        /// <summary>The hosts tab: always first, cannot be closed or moved.</summary>
        public bool Pinned { get; init; }
        /// <summary>Receives MultiExec input (drawn with an orange mark).</summary>
        public bool Broadcast { get; set; }
        internal Rectangle Bounds;
        internal Rectangle CloseBounds;
        // What is drawn: the left edge and width glide towards Bounds, the backgrounds fade (0..1).
        internal float X, W, Hot, Active;
        internal bool Placed;
        /// <summary>Closed: still drawn while it shrinks away; the content may be disposed by now.</summary>
        internal string? GoneTitle;
    }

    readonly List<Tab> tabs = new();
    readonly List<Tab> leaving = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 15 };
    long lastTick;
    float plusX;
    bool animations = true;
    Tab? hover;
    bool hoverClose;
    // Dragging: the pressed tab follows the cursor (dragLeft) and swaps places with neighbours it passes.
    Tab? drag;
    Point dragStart;
    bool dragActive;
    int dragOffset, dragLeft, dragMin, dragMax;
    int scroll;
    Rectangle plusBounds, multiBounds, snipBounds, sideBounds;
    /// <summary>Where the tab area ends; "+" sits past it.</summary>
    int tabsRight;
    string? hoverButton;
    bool multiExec;
    bool snippets;
    bool sidebar = true;

    /// <summary>Whether the session panel is shown (the toggle at the left edge is lit).</summary>
    public bool SidebarOn
    {
        get => sidebar;
        set
        {
            sidebar = value;
            Invalidate();
        }
    }

    public event Action? SidebarToggled;

    /// <summary>Tabs glide to their places, grow in and shrink away, hover and selection fade, a connecting dot pulses.</summary>
    public bool Animations
    {
        get => animations;
        set
        {
            animations = value;
            if (!value) Snap();
        }
    }

    public IReadOnlyList<Tab> Tabs => tabs;
    public Tab? Selected { get; private set; }

    public bool MultiExecOn
    {
        get => multiExec;
        set
        {
            multiExec = value;
            Invalidate();
        }
    }

    /// <summary>The selected tab is a terminal, so the snippets button works (dimmed otherwise).</summary>
    public bool SnippetsAvailable
    {
        get => snippets;
        set
        {
            if (snippets == value) return;
            snippets = value;
            Invalidate();
        }
    }

    /// <summary>The mouse is down on a tab: the owner waits for the release before moving focus into the content.</summary>
    public bool PointerDown { get; private set; }

    public event EventHandler? SelectedChanged;
    /// <summary>Tab order changed (drag or keyboard).</summary>
    public event Action? Reordered;
    public event Action? PointerReleased;
    public event Action<Tab>? CloseRequested;
    public event Action<Tab, Point>? MenuRequested;
    public event Action<Point>? NewTabRequested;
    public event Action? MultiExecToggled;
    public event Action? SnippetsRequested;

    public TabStrip()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        Height = 42;
        BackColor = Theme.Strip;
        ForeColor = Theme.Text;
        timer.Tick += (_, _) => Tick();
    }

    public void Add(Tab tab)
    {
        tabs.Add(tab);
        tab.Content.Changed += ContentChanged;
        Select(tab);
        LayoutTabs();
    }

    public void Remove(Tab tab)
    {
        var index = tabs.IndexOf(tab);
        if (index < 0 || tab.Pinned) return;
        tabs.RemoveAt(index);
        tab.Content.Changed -= ContentChanged;
        if (Moving)
        {
            tab.GoneTitle = tab.Content.Title;
            leaving.Add(tab);
        }
        if (hover == tab) hover = null;
        if (drag == tab)
        {
            drag = null;
            dragActive = false;
        }
        if (Selected == tab) Select(tabs.Count == 0 ? null : tabs[Math.Min(index, tabs.Count - 1)]);
        LayoutTabs();
    }

    public void Select(Tab? tab)
    {
        if (Selected == tab) return;
        Selected = tab;
        EnsureVisible(tab);
        Animate();
        SelectedChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SelectNext(int delta)
    {
        if (tabs.Count == 0) return;
        var i = Selected == null ? 0 : tabs.IndexOf(Selected);
        Select(tabs[((i + delta) % tabs.Count + tabs.Count) % tabs.Count]);
    }

    /// <summary>Moves the selected tab left (-1) or right (+1); the pinned hosts tab stays first.</summary>
    public void MoveSelected(int delta)
    {
        if (Selected is not { Pinned: false } tab) return;
        var from = tabs.IndexOf(tab);
        var first = tabs.Count(t => t.Pinned);
        var to = Math.Clamp(from + delta, first, tabs.Count - 1);
        if (to == from) return;
        tabs.RemoveAt(from);
        tabs.Insert(to, tab);
        EnsureVisible(tab);
        Reordered?.Invoke();
    }

    int S(int v) => LogicalToDeviceUnits(v);

    void LayoutTabs()
    {
        var multiWidth = TextRenderer.MeasureText("MultiExec", Font).Width + S(28);
        multiBounds = new Rectangle(Width - multiWidth - S(10), (Height - S(26)) / 2 + S(1), multiWidth, S(26));
        var snipWidth = TextRenderer.MeasureText(Lang.T("Snippets"), Font).Width + S(14) + S(34);
        snipBounds = multiBounds with { X = multiBounds.Left - S(8) - snipWidth, Width = snipWidth };
        sideBounds = new Rectangle(S(6), (Height - S(28)) / 2 + S(2), S(30), S(28));
        var plus = S(26);
        var tabsLeft = sideBounds.Right + S(6);
        // "+" keeps its own place at the right end: tabs that do not fit stop (and scroll) before it, never under it.
        tabsRight = snipBounds.Left - S(16) - plus;
        var available = tabsRight - tabsLeft;

        var widths = tabs.Select(t => t.Pinned
            ? TextRenderer.MeasureText(t.Content.Title, Font).Width + S(44)
            : Math.Clamp(TextRenderer.MeasureText(t.Content.Title, Font).Width + S(58), S(120), S(230))).ToArray();
        var total = widths.Sum() + S(4) * tabs.Count;
        if (total > available && tabs.Count > 1)
        {
            var pinned = tabs.Where(t => t.Pinned).Sum(t => widths[tabs.IndexOf(t)]);
            var each = Math.Max(S(96), (available - pinned) / Math.Max(1, tabs.Count(t => !t.Pinned)) - S(4));
            for (var i = 0; i < widths.Length; i++)
                if (!tabs[i].Pinned) widths[i] = Math.Min(widths[i], each);
            total = widths.Sum() + S(4) * tabs.Count;
        }
        scroll = Math.Clamp(scroll, 0, Math.Max(0, total - available));

        var x = tabsLeft - scroll;
        var top = S(7);
        var c = S(18);
        for (var i = 0; i < tabs.Count; i++)
        {
            var t = tabs[i];
            t.Bounds = new Rectangle(x, top, widths[i], Height - top);
            t.CloseBounds = t.Pinned ? Rectangle.Empty : new Rectangle(t.Bounds.Right - c - S(8), t.Bounds.Top + (t.Bounds.Height - c) / 2, c, c);
            x += widths[i] + S(4);
            if (!t.Placed)
            {
                // A new tab grows in from its left edge.
                t.Placed = true;
                t.X = t.Bounds.X;
                t.W = Moving ? 0 : t.Bounds.Width;
            }
        }
        if (dragActive && drag != null && tabs.Count > 0)
        {
            // The dragged tab is drawn where the cursor holds it, within the movable range.
            dragMin = tabs.FirstOrDefault(t => !t.Pinned)?.Bounds.Left ?? drag.Bounds.Left;
            dragMax = tabs[^1].Bounds.Right - drag.Bounds.Width;
            dragLeft = Math.Clamp(dragLeft, dragMin, Math.Max(dragMin, dragMax));
            drag.Bounds = drag.Bounds with { X = dragLeft };
            drag.CloseBounds = new Rectangle(drag.Bounds.Right - c - S(8), drag.Bounds.Top + (drag.Bounds.Height - c) / 2, c, c);
            drag.X = dragLeft; // follows the cursor without lag; its neighbours glide
        }
        // Right after the last tab, or at the end of the tab area when the tabs overflow it.
        plusBounds = new Rectangle(Math.Min(x, tabsRight) + S(2), top + (Height - top - plus) / 2, plus, plus);
        Animate();
    }

    // ── animation ──

    /// <summary>Animations are on and there is something to see (a hidden strip just jumps to the end).</summary>
    bool Moving => animations && Visible && IsHandleCreated;

    void Animate()
    {
        if (!Moving)
        {
            Snap();
            return;
        }
        if (!timer.Enabled)
        {
            lastTick = Environment.TickCount64;
            timer.Start();
        }
        Invalidate();
    }

    void Snap()
    {
        timer.Stop();
        leaving.Clear();
        foreach (var t in tabs)
        {
            t.X = t.Bounds.X;
            t.W = t.Bounds.Width;
            t.Hot = t == hover ? 1 : 0;
            t.Active = t == Selected ? 1 : 0;
        }
        plusX = plusBounds.X;
        Invalidate();
    }

    void Tick()
    {
        var now = Environment.TickCount64;
        var dt = Math.Clamp(now - lastTick, 1, 50);
        lastTick = now;
        var glide = 1 - MathF.Exp(-dt / 55f); // ~250 ms to settle
        var fade = 1 - MathF.Exp(-dt / 45f);
        var busy = false;
        foreach (var t in tabs)
        {
            busy |= Approach(ref t.X, t.Bounds.X, glide, .5f);
            busy |= Approach(ref t.W, t.Bounds.Width, glide, .5f);
            busy |= Approach(ref t.Hot, t == hover ? 1 : 0, fade, .02f);
            busy |= Approach(ref t.Active, t == Selected ? 1 : 0, fade, .02f);
        }
        foreach (var t in leaving)
        {
            Approach(ref t.W, 0, glide, .5f);
            Approach(ref t.Hot, 0, fade, .02f);
            Approach(ref t.Active, 0, fade, .02f);
        }
        leaving.RemoveAll(t => t.W < 1);
        busy |= Approach(ref plusX, plusBounds.X, glide, .5f);
        busy |= leaving.Count > 0;
        // A connecting tab's dot keeps pulsing until it connects.
        if (!busy && !tabs.Any(t => t.Content.State == TabState.Starting)) timer.Stop();
        timer.Interval = busy ? 15 : 33; // a pulse alone does not need 60 frames a second
        Invalidate();
    }

    static bool Approach(ref float value, float target, float step, float near)
    {
        if (Math.Abs(target - value) < near)
        {
            value = target;
            return false;
        }
        value += (target - value) * step;
        return true;
    }

    void ContentChanged()
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            if (IsHandleCreated) BeginInvoke(ContentChanged);
            return;
        }
        Animate();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        Snap();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }

    static Color Mix(Color from, Color to, float t) => Color.FromArgb(
        (int)(from.R + (to.R - from.R) * t), (int)(from.G + (to.G - from.G) * t), (int)(from.B + (to.B - from.B) * t));

    void EnsureVisible(Tab? tab)
    {
        if (tab == null) return;
        LayoutTabs();
        var left = sideBounds.Right + S(6);
        if (tab.Bounds.Left < left) scroll += tab.Bounds.Left - left;
        else if (tab.Bounds.Right > tabsRight) scroll += tab.Bounds.Right - tabsRight;
        LayoutTabs();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutTabs();
        Snap(); // the window is being resized: tabs follow at once
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        LayoutTabs();
        Snap();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Strip);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // Session panel toggle: a window outline with the left pane filled when the panel is shown.
        if (hoverButton == "side")
        {
            using var hb = new SolidBrush(Theme.Hover);
            using var hp = Theme.RoundRect(sideBounds, S(7));
            g.FillPath(hb, hp);
        }
        var icon = new Rectangle(sideBounds.Left + (sideBounds.Width - S(16)) / 2, sideBounds.Top + (sideBounds.Height - S(13)) / 2, S(16), S(13));
        var iconColor = sidebar ? Theme.Accent : Theme.TextDim;
        using (var pen = new Pen(iconColor, Math.Max(1.4f, S(14) / 10f)))
        using (var outline = Theme.RoundRect(icon, S(3)))
        {
            g.DrawPath(pen, outline);
            g.DrawLine(pen, icon.Left + icon.Width / 3f, icon.Top, icon.Left + icon.Width / 3f, icon.Bottom);
        }
        if (sidebar)
        {
            using var fill = new SolidBrush(Color.FromArgb(110, Theme.Accent));
            g.FillRectangle(fill, icon.Left + S(2), icon.Top + S(2), icon.Width / 3f - S(2), icon.Height - S(3));
        }

        var clip = Rectangle.FromLTRB(sideBounds.Right + S(2), 0, tabsRight, Height);

        g.SetClip(clip);
        // Closed tabs shrink away behind the rest; the dragged tab is painted last so it slides over its neighbours.
        foreach (var t in leaving.Concat(dragActive && drag != null ? tabs.Where(x => x != drag).Append(drag) : tabs))
        {
            var r = new Rectangle((int)MathF.Round(t.X), t.Bounds.Top, (int)MathF.Round(t.W), t.Bounds.Height);
            if (r.Width < 2 || r.Right < 0 || r.Left > clip.Right) continue;
            g.SetClip(Rectangle.Intersect(clip, r)); // a tab growing in or shrinking away shows only what fits
            var selected = t == Selected;
            var hot = t == hover;
            var gone = t.GoneTitle != null;

            // Hover lightens the strip, selection turns the tab light; both fade in and out.
            var fill = Mix(Mix(Theme.Strip, Theme.Hover, t.Hot), Theme.TabActive, t.Active);
            if (fill != Theme.Strip)
            {
                using var path = TopRounded(r, Math.Min(S(9), r.Width / 2));
                using var brush = new SolidBrush(fill);
                g.FillPath(brush, path);
            }
            if (t.Broadcast && multiExec && r.Width > S(24))
            {
                using var mark = new SolidBrush(Theme.MultiExec);
                g.FillRectangle(mark, r.Left + S(10), r.Bottom - S(3), r.Width - S(20), S(2));
            }

            int textLeft;
            if (t.Pinned)
            {
                DrawGridIcon(g, new Rectangle(r.Left + S(12), r.Top + (r.Height - S(14)) / 2, S(14), S(14)), Mix(Theme.TextDim, Theme.Accent, t.Active));
                textLeft = r.Left + S(32);
            }
            else
            {
                var dot = S(8);
                var dotRect = new Rectangle(r.Left + S(13), r.Top + (r.Height - dot) / 2, dot, dot);
                var state = gone ? TabState.Closed : t.Content.State;
                var color = state switch
                {
                    TabState.Connected => t.Accent,
                    TabState.Starting => Theme.Busy,
                    _ => Theme.Idle,
                };
                if (state == TabState.Starting && animations)
                {
                    // Connecting: a ring spreads from the dot and fades, once a second.
                    var phase = Environment.TickCount64 % 1100 / 1100f;
                    var grow = S(6) * phase;
                    using var ring = new Pen(Color.FromArgb((int)(170 * (1 - phase)), color), Math.Max(1.2f, S(12) / 10f));
                    g.DrawEllipse(ring, dotRect.Left - grow, dotRect.Top - grow, dot + 2 * grow, dot + 2 * grow);
                }
                using var b = new SolidBrush(color);
                g.FillEllipse(b, dotRect);
                textLeft = dotRect.Right + S(9);
            }

            var close = new Rectangle(r.Right - t.CloseBounds.Width - S(8), t.CloseBounds.Top, t.CloseBounds.Width, t.CloseBounds.Height);
            var showClose = !t.Pinned && !gone && (selected || hot) && r.Width >= S(60);
            var textRect = Rectangle.FromLTRB(textLeft, r.Top, (showClose ? close.Left : r.Right) - S(6), r.Bottom);
            if (textRect.Width > S(6))
                TextRenderer.DrawText(g, t.GoneTitle ?? t.Content.Title, Font, textRect, Mix(Theme.TextDim, Theme.TabActiveText, t.Active),
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine |
                    // GDI text ignores the Graphics clip without it: a half-scrolled tab's title would spill
                    // over the sidebar button on the left and under "+" on the right.
                    TextFormatFlags.PreserveGraphicsClipping);

            if (showClose)
            {
                if (hot && hoverClose)
                {
                    using var hb = new SolidBrush(selected ? Theme.TabActiveHover : Theme.Border);
                    g.FillEllipse(hb, close);
                }
                using var pen = new Pen(selected ? Theme.TabActiveDim : Theme.TextDim, Math.Max(1.2f, S(12) / 10f));
                var pad = S(6);
                g.DrawLine(pen, close.Left + pad, close.Top + pad, close.Right - pad, close.Bottom - pad);
                g.DrawLine(pen, close.Right - pad, close.Top + pad, close.Left + pad, close.Bottom - pad);
            }
        }

        // "+" — new local terminal; slides along as tabs open and close, in its own place past the tab area
        g.SetClip(Rectangle.FromLTRB(clip.Left, 0, snipBounds.Left - S(4), Height));
        var plusRect = plusBounds with { X = (int)MathF.Round(plusX) };
        if (hoverButton == "plus")
        {
            using var hb = new SolidBrush(Theme.Hover);
            g.FillEllipse(hb, plusRect);
        }
        using (var pen = new Pen(Theme.TextDim, Math.Max(1.5f, S(15) / 10f)))
        {
            var cx = plusRect.Left + plusRect.Width / 2f;
            var cy = plusRect.Top + plusRect.Height / 2f;
            var arm = S(6);
            g.DrawLine(pen, cx - arm, cy, cx + arm, cy);
            g.DrawLine(pen, cx, cy - arm, cx, cy + arm);
        }
        g.ResetClip();

        // MultiExec toggle
        using (var path = Theme.RoundRect(multiBounds, multiBounds.Height / 2f))
        {
            if (multiExec)
            {
                using var fill = new SolidBrush(Theme.MultiExec);
                g.FillPath(fill, path);
            }
            else
            {
                using var fill = new SolidBrush(hoverButton == "multi" ? Theme.Hover : Theme.Strip);
                g.FillPath(fill, path);
                using var border = new Pen(Theme.Border);
                g.DrawPath(border, path);
            }
        }
        TextRenderer.DrawText(g, "MultiExec", Font, multiBounds, multiExec ? Color.Black : Theme.TextDim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        // Snippets: opens the picker in the selected terminal (the same as Ctrl+Shift+S)
        var snipHot = hoverButton == "snip";
        using (var path = Theme.RoundRect(snipBounds, snipBounds.Height / 2f))
        {
            using var fill = new SolidBrush(snipHot ? Theme.Hover : Theme.Strip);
            g.FillPath(fill, path);
            using var border = new Pen(Theme.Border);
            g.DrawPath(border, path);
        }
        var snipColor = !snippets ? Theme.Idle : snipHot ? Theme.Text : Theme.TextDim;
        var snipText = Lang.T("Snippets");
        var textWidth = TextRenderer.MeasureText(snipText, Font).Width;
        var bolt = new Rectangle(snipBounds.Left + (snipBounds.Width - S(14) - S(4) - textWidth) / 2, snipBounds.Top + (snipBounds.Height - S(15)) / 2, S(14), S(15));
        DrawBolt(g, bolt, snipColor);
        TextRenderer.DrawText(g, snipText, Font, Rectangle.FromLTRB(bolt.Right + S(4), snipBounds.Top, snipBounds.Right, snipBounds.Bottom), snipColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    /// <summary>The lightning bolt of the sidebar's snippets button (Lucide "zap", 3..21 × 2..22 of 24).</summary>
    void DrawBolt(Graphics g, Rectangle r, Color color)
    {
        var f = r.Height / 20f;
        PointF P(float x, float y) => new(r.Left + (x - 3) * f, r.Top + (y - 2) * f);
        using var pen = new Pen(color, Math.Max(1.3f, S(14) / 10f)) { LineJoin = LineJoin.Round };
        g.DrawPolygon(pen, [P(13, 2), P(3, 14), P(12, 14), P(11, 22), P(21, 10), P(12, 10)]);
    }

    static void DrawGridIcon(Graphics g, Rectangle r, Color color)
    {
        using var b = new SolidBrush(color);
        var gap = Math.Max(2, r.Width / 7);
        var cell = (r.Width - gap) / 2f;
        for (var i = 0; i < 2; i++)
        for (var j = 0; j < 2; j++)
        {
            using var p = Theme.RoundRect(new RectangleF(r.Left + i * (cell + gap), r.Top + j * (cell + gap), cell, cell), cell / 4);
            g.FillPath(b, p);
        }
    }

    static GraphicsPath TopRounded(Rectangle r, int radius)
    {
        var d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddLine(r.Right, r.Bottom, r.Left, r.Bottom);
        p.CloseFigure();
        return p;
    }

    Tab? HitTest(Point p) =>
        p.X > sideBounds.Right && p.X < tabsRight ? tabs.FirstOrDefault(t => t.Bounds.Contains(p)) : null;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        // drag is set by our own mouse-down, so this does not depend on the button state Windows reports.
        if (drag != null && !drag.Pinned && (dragActive || Math.Abs(e.X - dragStart.X) > S(6)))
        {
            DragTo(e.X);
            return;
        }
        var h = HitTest(e.Location);
        var hc = h != null && h.CloseBounds.Contains(e.Location);
        var hb = plusBounds.Contains(e.Location) ? "plus"
            : multiBounds.Contains(e.Location) ? "multi"
            : snippets && snipBounds.Contains(e.Location) ? "snip"
            : sideBounds.Contains(e.Location) ? "side"
            : null;
        if (h != hover || hc != hoverClose || hb != hoverButton)
        {
            hover = h;
            hoverClose = hc;
            hoverButton = hb;
            Cursor = hb != null ? Cursors.Hand : Cursors.Default;
            Animate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hover = null;
        hoverClose = false;
        hoverButton = null;
        Animate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && plusBounds.Contains(e.Location))
        {
            NewTabRequested?.Invoke(PointToScreen(new Point(plusBounds.Left, plusBounds.Bottom)));
            return;
        }
        if (e.Button == MouseButtons.Left && multiBounds.Contains(e.Location))
        {
            MultiExecToggled?.Invoke();
            return;
        }
        if (e.Button == MouseButtons.Left && snipBounds.Contains(e.Location))
        {
            if (snippets) SnippetsRequested?.Invoke();
            return;
        }
        if (e.Button == MouseButtons.Left && sideBounds.Contains(e.Location))
        {
            SidebarToggled?.Invoke();
            return;
        }
        var t = HitTest(e.Location);
        if (t == null) return;
        if (e.Button == MouseButtons.Left)
        {
            if ((t == Selected || t == hover) && t.CloseBounds.Contains(e.Location)) return; // handled on mouse up
            PointerDown = true;
            drag = t;
            dragStart = e.Location;
            dragOffset = e.X - t.Bounds.Left;
            Select(t);
        }
        else if (e.Button == MouseButtons.Right)
        {
            Select(t);
            MenuRequested?.Invoke(t, PointToScreen(e.Location));
        }
    }

    void DragTo(int x)
    {
        dragActive = true;
        Cursor = Cursors.SizeWE;
        dragLeft = x - dragOffset;
        // Swap with a neighbour once the dragged tab's centre passes the neighbour's centre.
        var moved = false;
        for (var guard = 0; guard < tabs.Count; guard++)
        {
            var i = tabs.IndexOf(drag!);
            var center = dragLeft + drag!.Bounds.Width / 2;
            if (i + 1 < tabs.Count && center > tabs[i + 1].Bounds.Left + tabs[i + 1].Bounds.Width / 2)
                (tabs[i], tabs[i + 1]) = (tabs[i + 1], tabs[i]);
            else if (i > 0 && !tabs[i - 1].Pinned && center < tabs[i - 1].Bounds.Left + tabs[i - 1].Bounds.Width / 2)
                (tabs[i], tabs[i - 1]) = (tabs[i - 1], tabs[i]);
            else break;
            moved = true;
            LayoutTabs();
        }
        LayoutTabs();
        if (moved) Reordered?.Invoke();
    }

    void EndDrag()
    {
        var wasDragging = dragActive;
        dragActive = false;
        drag = null;
        Cursor = Cursors.Default;
        if (wasDragging) LayoutTabs();
        if (PointerDown)
        {
            PointerDown = false;
            PointerReleased?.Invoke();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        var t = HitTest(e.Location);
        if (t != null && !t.Pinned && !dragActive)
        {
            if (e.Button == MouseButtons.Left && drag == null && t.CloseBounds.Contains(e.Location)) CloseRequested?.Invoke(t);
            else if (e.Button == MouseButtons.Middle) CloseRequested?.Invoke(t);
        }
        EndDrag();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && (dragActive || PointerDown)) EndDrag();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        scroll -= e.Delta / 2;
        LayoutTabs();
    }
}
