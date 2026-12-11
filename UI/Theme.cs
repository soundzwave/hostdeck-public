using System.Drawing.Drawing2D;

namespace Hostdeck.UI;

/// <summary>Native colours; web/home.css and the terminal pages use the same palette.</summary>
static class Theme
{
    public static readonly Color Strip = Color.FromArgb(0x10, 0x12, 0x17);
    public static readonly Color Back = Color.FromArgb(0x16, 0x18, 0x1d);
    public static readonly Color Panel = Color.FromArgb(0x1b, 0x1e, 0x24);
    public static readonly Color Hover = Color.FromArgb(0x2a, 0x2f, 0x38);
    public static readonly Color Border = Color.FromArgb(0x2f, 0x35, 0x40);
    public static readonly Color Input = Color.FromArgb(0x12, 0x14, 0x1a);
    public static readonly Color Text = Color.FromArgb(0xe6, 0xe8, 0xee);
    public static readonly Color TextDim = Color.FromArgb(0x8e, 0x96, 0xa8);
    public static readonly Color Accent = Color.FromArgb(0x4f, 0x8c, 0xff);

    // The selected tab is light, so the active session stands out in the dark strip.
    public static readonly Color TabActive = Color.FromArgb(0xd5, 0xd9, 0xe0);
    public static readonly Color TabActiveText = Color.FromArgb(0x14, 0x16, 0x1b);
    public static readonly Color TabActiveDim = Color.FromArgb(0x55, 0x5c, 0x69);
    public static readonly Color TabActiveHover = Color.FromArgb(0xb8, 0xbe, 0xc8);

    public static readonly Color Ssh = Color.FromArgb(0x3e, 0xcf, 0x8e);
    public static readonly Color Shell = Color.FromArgb(0x4f, 0xc1, 0xe9);
    public static readonly Color WinBox = Color.FromArgb(0x5b, 0x9b, 0xff);
    public static readonly Color Rdp = Color.FromArgb(0xb5, 0x8c, 0xf5);
    public static readonly Color Vnc = Color.FromArgb(0xf0, 0x9a, 0x5c);
    public static readonly Color Telnet = Color.FromArgb(0xd8, 0xc0, 0x6a);
    public static readonly Color Serial = Color.FromArgb(0xe8, 0x7f, 0xb8);
    public static readonly Color Sftp = Color.FromArgb(0x5f, 0xd3, 0xb4);
    public static readonly Color Web = Color.FromArgb(0x8c, 0x9e, 0xff);
    public static readonly Color Diag = Color.FromArgb(0xa6, 0xd8, 0x5b);
    public static readonly Color Servers = Color.FromArgb(0xff, 0xd1, 0x66);
    public static readonly Color MultiExec = Color.FromArgb(0xf5, 0xa6, 0x23);
    public static readonly Color Busy = Color.FromArgb(0xe6, 0xb4, 0x50);
    public static readonly Color Idle = Color.FromArgb(0x6b, 0x70, 0x79);
    public static readonly Color Bad = Color.FromArgb(0xf0, 0x71, 0x7b);

    public static readonly ToolStripRenderer Renderer = new DarkRenderer();

    /// <summary>Submenus get the default renderer otherwise, not the dark menu's.</summary>
    public static void StyleDropDown(ToolStripMenuItem item)
    {
        item.DropDown.Renderer = Renderer;
        item.DropDown.BackColor = Panel;
        item.DropDown.ForeColor = Text;
        foreach (ToolStripItem child in item.DropDownItems) child.ForeColor = Text;
    }

    public static void DarkTitleBar(Form form, Color? caption = null)
    {
        var on = 1;
        Native.DwmSetWindowAttribute(form.Handle, 20, ref on, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
        if (caption is { } c)
        {
            // Windows 11: paint the title bar in the tab strip colour so they read as one surface.
            var colorRef = c.R | c.G << 8 | c.B << 16;
            Native.DwmSetWindowAttribute(form.Handle, 35, ref colorRef, sizeof(int)); // DWMWA_CAPTION_COLOR
        }
    }

    /// <summary>Dark scrollbars and expand glyphs for common controls (ListView and friends).</summary>
    public static void DarkControl(Control c) => Native.SetWindowTheme(c.Handle, "DarkMode_Explorer", null);

    /// <summary>Restyles standard controls of a dialog for the dark theme.</summary>
    public static void StyleControls(Control root, Button? primary)
    {
        foreach (Control c in root.Controls)
        {
            switch (c)
            {
                case TextBox t:
                    t.BackColor = Input;
                    t.ForeColor = Text;
                    t.BorderStyle = BorderStyle.FixedSingle;
                    break;
                case NumericUpDown n:
                    n.BackColor = Input;
                    n.ForeColor = Text;
                    n.BorderStyle = BorderStyle.FixedSingle;
                    break;
                case ComboBox cb:
                    cb.FlatStyle = FlatStyle.Flat;
                    cb.BackColor = Input;
                    cb.ForeColor = Text;
                    break;
                case Button b:
                    var main = b == primary;
                    b.FlatStyle = FlatStyle.Flat;
                    b.UseVisualStyleBackColor = false;
                    b.BackColor = main ? Accent : Hover;
                    b.ForeColor = main ? Color.White : Text;
                    b.FlatAppearance.BorderColor = main ? Accent : Border;
                    b.FlatAppearance.MouseOverBackColor = main ? ControlPaint.Light(Accent, 0.15f) : Border;
                    b.Padding = new Padding(10, 2, 10, 2);
                    break;
                case ListView lv:
                    lv.BackColor = Input;
                    lv.ForeColor = Text;
                    lv.BorderStyle = BorderStyle.FixedSingle;
                    if (lv.IsHandleCreated) DarkControl(lv);
                    else lv.HandleCreated += (_, _) => DarkControl(lv);
                    break;
                case CheckedListBox cl:
                    cl.BackColor = Input;
                    cl.ForeColor = Text;
                    cl.BorderStyle = BorderStyle.FixedSingle;
                    break;
            }
            StyleControls(c, primary);
        }
    }

    public static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        var d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static readonly Lazy<Icon> Icon_ = new(() => new Icon(typeof(Theme).Assembly.GetManifestResourceStream("app.ico")!));

    /// <summary>assets/app.ico (all sizes); Windows picks the right one for the title bar and taskbar.</summary>
    public static Icon AppIcon() => Icon_.Value;

    sealed class DarkRenderer : ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Text : TextDim;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Text;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            using var pen = new Pen(Accent, 2) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawLines(pen, new[]
            {
                new PointF(r.Left + r.Width * 0.2f, r.Top + r.Height * 0.55f),
                new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.75f),
                new PointF(r.Left + r.Width * 0.8f, r.Top + r.Height * 0.3f),
            });
        }
    }

    sealed class DarkColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Panel;
        public override Color ImageMarginGradientBegin => Panel;
        public override Color ImageMarginGradientMiddle => Panel;
        public override Color ImageMarginGradientEnd => Panel;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Panel;
        public override Color MenuItemPressedGradientMiddle => Panel;
        public override Color MenuItemPressedGradientEnd => Panel;
        public override Color CheckBackground => Panel;
        public override Color CheckSelectedBackground => Hover;
        public override Color CheckPressedBackground => Hover;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Panel;
    }
}
