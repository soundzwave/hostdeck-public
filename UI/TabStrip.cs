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
    }

    readonly List<Tab> tabs = new();
    Tab? hover;
    bool hoverClose;
    // Dragging: the pressed tab follows the cursor (dragLeft) and swaps places with neighbours it passes.
    Tab? drag;
    Point dragStart;
    bool dragActive;
    int dragOffset, dragLeft, dragMin, dragMax;
    int scroll;
    Rectangle plusBounds, multiBounds, snipBounds, sideBounds;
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
    }

    public void Add(Tab tab)
    {
        tabs.Add(tab);
        tab.Content.Changed += Invalidate;
        Select(tab);
        LayoutTabs();
    }

    public void Remove(Tab tab)
    {
        var index = tabs.IndexOf(tab);
        if (index < 0 || tab.Pinned) return;
        tabs.RemoveAt(index);
        tab.Content.Changed -= Invalidate;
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
        Invalidate();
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
        var available = snipBounds.Left - S(48) - sideBounds.Right;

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

        var x = sideBounds.Right + S(6) - scroll;
        var top = S(7);
        var c = S(18);
        for (var i = 0; i < tabs.Count; i++)
        {
            var t = tabs[i];
            t.Bounds = new Rectangle(x, top, widths[i], Height - top);
            t.CloseBounds = t.Pinned ? Rectangle.Empty : new Rectangle(t.Bounds.Right - c - S(8), t.Bounds.Top + (t.Bounds.Height - c) / 2, c, c);
            x += widths[i] + S(4);
        }
        if (dragActive && drag != null && tabs.Count > 0)
        {
            // The dragged tab is drawn where the cursor holds it, within the movable range.
            dragMin = tabs.FirstOrDefault(t => !t.Pinned)?.Bounds.Left ?? drag.Bounds.Left;
            dragMax = tabs[^1].Bounds.Right - drag.Bounds.Width;
            dragLeft = Math.Clamp(dragLeft, dragMin, Math.Max(dragMin, dragMax));
            drag.Bounds = drag.Bounds with { X = dragLeft };
            drag.CloseBounds = new Rectangle(drag.Bounds.Right - c - S(8), drag.Bounds.Top + (drag.Bounds.Height - c) / 2, c, c);
        }
        var plus = S(26);
        plusBounds = new Rectangle(Math.Min(x + S(2), available + S(10)), top + (Height - top - plus) / 2, plus, plus);
        Invalidate();
    }

    void EnsureVisible(Tab? tab)
    {
        if (tab == null) return;
        LayoutTabs();
        var right = snipBounds.Left - S(48);
        var left = sideBounds.Right + S(6);
        if (tab.Bounds.Left < left) scroll += tab.Bounds.Left - left;
        else if (tab.Bounds.Right > right) scroll += tab.Bounds.Right - right;
        LayoutTabs();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutTabs();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        LayoutTabs();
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

        var clip = Rectangle.FromLTRB(sideBounds.Right + S(2), 0, snipBounds.Left - S(44), Height);

        g.SetClip(clip);
        // The dragged tab is painted last so it slides over its neighbours.
        foreach (var t in dragActive && drag != null ? tabs.Where(x => x != drag).Append(drag) : tabs)
        {
            var r = t.Bounds;
            if (r.Right < 0 || r.Left > clip.Right) continue;
            var selected = t == Selected;
            var hot = t == hover;

            if (selected || hot)
            {
                using var path = TopRounded(r, S(9));
                using var brush = new SolidBrush(selected ? Theme.TabActive : Theme.Hover);
                g.FillPath(brush, path);
            }
            if (t.Broadcast && multiExec)
            {
                using var mark = new SolidBrush(Theme.MultiExec);
                g.FillRectangle(mark, r.Left + S(10), r.Bottom - S(3), r.Width - S(20), S(2));
            }

            int textLeft;
            if (t.Pinned)
            {
                DrawGridIcon(g, new Rectangle(r.Left + S(12), r.Top + (r.Height - S(14)) / 2, S(14), S(14)), selected ? Theme.Accent : Theme.TextDim);
                textLeft = r.Left + S(32);
            }
            else
            {
                var dot = S(8);
                var dotRect = new Rectangle(r.Left + S(13), r.Top + (r.Height - dot) / 2, dot, dot);
                using var b = new SolidBrush(t.Content.State switch
                {
                    TabState.Connected => t.Accent,
                    TabState.Starting => Theme.Busy,
                    _ => Theme.Idle,
                });
                g.FillEllipse(b, dotRect);
                textLeft = dotRect.Right + S(9);
            }

            var showClose = !t.Pinned && (selected || hot);
            var textRect = Rectangle.FromLTRB(textLeft, r.Top, (showClose ? t.CloseBounds.Left : r.Right) - S(6), r.Bottom);
            TextRenderer.DrawText(g, t.Content.Title, Font, textRect, selected ? Theme.TabActiveText : Theme.TextDim,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

            if (showClose)
            {
                var c = t.CloseBounds;
                if (hot && hoverClose)
                {
                    using var hb = new SolidBrush(selected ? Theme.TabActiveHover : Theme.Border);
                    g.FillEllipse(hb, c);
                }
                using var pen = new Pen(selected ? Theme.TabActiveDim : Theme.TextDim, Math.Max(1.2f, S(12) / 10f));
                var pad = S(6);
                g.DrawLine(pen, c.Left + pad, c.Top + pad, c.Right - pad, c.Bottom - pad);
                g.DrawLine(pen, c.Right - pad, c.Top + pad, c.Left + pad, c.Bottom - pad);
            }
        }

        // "+" — new local terminal
        if (hoverButton == "plus")
        {
            using var hb = new SolidBrush(Theme.Hover);
            g.FillEllipse(hb, plusBounds);
        }
        using (var pen = new Pen(Theme.TextDim, Math.Max(1.5f, S(15) / 10f)))
        {
            var cx = plusBounds.Left + plusBounds.Width / 2f;
            var cy = plusBounds.Top + plusBounds.Height / 2f;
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
        p.X > sideBounds.Right && p.X < snipBounds.Left - S(44) ? tabs.FirstOrDefault(t => t.Bounds.Contains(p)) : null;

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
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hover = null;
        hoverClose = false;
        hoverButton = null;
        Invalidate();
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
