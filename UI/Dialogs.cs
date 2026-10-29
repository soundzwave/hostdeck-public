using Hostdeck.Security;
using Hostdeck.WinBox;

namespace Hostdeck.UI;

/// <summary>Dark label/field grid with OK/Cancel; sizes are in 96-DPI units and scaled on load.</summary>
abstract class DialogBase : Form
{
    readonly TableLayoutPanel root = new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 1,
        Location = Point.Empty,
    };

    protected readonly TableLayoutPanel Grid = new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 2,
        Padding = new Padding(18, 16, 18, 4),
    };

    readonly FlowLayoutPanel buttons = new()
    {
        AutoSize = true,
        FlowDirection = FlowDirection.RightToLeft,
        Dock = DockStyle.Fill,
        Padding = new Padding(14, 10, 14, 14),
    };

    protected DialogBase(string title)
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9.5F);
        Text = title;
        Icon = Theme.AppIcon();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.Panel;
        ForeColor = Theme.Text;
        root.Controls.Add(Grid);
        root.Controls.Add(buttons);
        Controls.Add(root);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(this);
    }

    protected override void OnLoad(EventArgs e)
    {
        Theme.StyleControls(this, AcceptButton as Button);
        base.OnLoad(e);
    }

    protected T Row<T>(string label, T control, int width = 300) where T : Control
    {
        Grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 7, 14, 7) });
        if (width > 0) control.Width = width;
        control.Margin = new Padding(0, 4, 0, 4);
        control.Anchor = AnchorStyles.Left;
        Grid.Controls.Add(control);
        return control;
    }

    protected void Wide(Control control)
    {
        Grid.Controls.Add(control);
        Grid.SetColumnSpan(control, 2);
    }

    protected Label Paragraph(string text, bool bold = false)
    {
        var l = new Label { Text = text, AutoSize = true, MaximumSize = new Size(440, 0), Margin = new Padding(0, 2, 0, 10) };
        if (bold) l.Font = new Font(Font.FontFamily, 11F, FontStyle.Bold);
        Wide(l);
        return l;
    }

    protected Label Hint(string text)
    {
        var l = new Label { Text = text, AutoSize = true, ForeColor = Theme.TextDim, MaximumSize = new Size(440, 0), Margin = new Padding(0, 2, 0, 6) };
        Wide(l);
        return l;
    }

    protected static CheckBox ShowPassword(TextBox box)
    {
        var cb = new CheckBox { Text = Lang.T("Show password"), AutoSize = true };
        cb.CheckedChanged += (_, _) => box.UseSystemPasswordChar = !cb.Checked;
        return cb;
    }

    protected Button AddButton(string text, EventHandler onClick)
    {
        var b = new Button { Text = text, AutoSize = true, MinimumSize = new Size(96, 30) };
        b.Click += onClick;
        buttons.Controls.Add(b);
        return b;
    }

    protected void Finish(string okText = "OK", string? cancelText = null)
    {
        var cancel = new Button { Text = cancelText ?? Lang.T("Cancel"), AutoSize = true, MinimumSize = new Size(96, 30), DialogResult = DialogResult.Cancel };
        var ok = new Button { Text = okText, AutoSize = true, MinimumSize = new Size(96, 30) };
        ok.Click += async (_, _) =>
        {
            ok.Enabled = false;
            try
            {
                if (await AcceptAsync()) DialogResult = DialogResult.OK;
            }
            finally
            {
                if (!IsDisposed) ok.Enabled = true;
            }
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        AcceptButton = ok;
        CancelButton = cancel;
        ResumeLayout(false);
        PerformLayout();
    }

    /// <summary>Validates input and applies it; false keeps the dialog open.</summary>
    protected virtual Task<bool> AcceptAsync() => Task.FromResult(true);
}

sealed class CredentialsDialog : DialogBase
{
    readonly TextBox user = new();
    readonly TextBox password = new() { UseSystemPasswordChar = true };
    readonly CheckBox save = new() { Text = Lang.T("Save in the vault for this host"), AutoSize = true };
    readonly bool passwordOnly;

    public string User => user.Text.Trim();
    public string Password => password.Text;
    public bool SaveToDevice => save.Checked;

    public CredentialsDialog(string target, string? user, string? password, bool canSave, bool passwordOnly = false)
        : base(passwordOnly ? Lang.T("VNC password") : Lang.T("Log in"))
    {
        this.passwordOnly = passwordOnly;
        Paragraph(target, bold: true);
        if (!passwordOnly) Row(Lang.T("User"), this.user, 260);
        Row(Lang.T("Password"), this.password, 260);
        Row("", ShowPassword(this.password), 0);
        Row("", save, 0);
        this.user.Text = user ?? "";
        this.password.Text = password ?? "";
        save.Enabled = canSave;
        Finish(Lang.T("Connect"));
        Shown += (_, _) => (passwordOnly || this.user.Text.Length > 0 ? this.password : this.user).Focus();
    }

    protected override Task<bool> AcceptAsync()
    {
        if (passwordOnly || User.Length > 0) return Task.FromResult(true);
        user.Focus();
        return Task.FromResult(false);
    }
}

/// <summary>Creates the vault: master password, optionally Windows Hello.</summary>
sealed class VaultSetupDialog : DialogBase
{
    readonly TextBox password = new() { UseSystemPasswordChar = true };
    readonly TextBox repeat = new() { UseSystemPasswordChar = true };
    readonly CheckBox hello = new() { Text = Lang.T("Unlock with Windows Hello (PIN, fingerprint, face)"), AutoSize = true, Checked = true };
    readonly Label error;

    public VaultSetupDialog(int legacyPasswords, bool helloAvailable) : base(Lang.T("Password vault"))
    {
        Paragraph(Lang.T("Secure password vault"), bold: true);
        Paragraph(legacyPasswords > 0
            ? Lang.T("Saved passwords found: {0}. Set a master password — they will move into the encrypted vault, " +
                     "and identical logins with passwords will become shared accounts.", legacyPasswords)
            : Lang.T("Passwords and SSH keys are stored encrypted (AES-256). Set a master password."));
        Row(Lang.T("Master password"), password, 260);
        Row(Lang.T("Repeat"), repeat, 260);
        Row("", ShowPassword(password), 0);
        Row("", hello, 0);
        hello.Enabled = helloAvailable;
        hello.Checked = helloAvailable;
        Hint(Lang.T("The master password cannot be recovered: if you forget it, the saved passwords are lost. " +
                    "Windows Hello unlocks the vault without the master password, but only on this computer."));
        error = Hint("");
        error.ForeColor = Theme.Bad;
        Finish(Lang.T("Create"), legacyPasswords > 0 ? Lang.T("Later") : Lang.T("Cancel"));
        repeat.TextChanged += (_, _) => repeat.UseSystemPasswordChar = password.UseSystemPasswordChar;
    }

    protected override async Task<bool> AcceptAsync()
    {
        error.Text = "";
        if (password.Text.Length < 8)
        {
            error.Text = Lang.T("The master password must be at least 8 characters.");
            password.Focus();
            return false;
        }
        if (password.Text != repeat.Text)
        {
            error.Text = Lang.T("The passwords do not match.");
            repeat.Focus();
            return false;
        }
        UseWaitCursor = true;
        try
        {
            await Vault.CreateAsync(password.Text);
            if (hello.Checked && !await Vault.EnableHelloAsync())
                MessageBox.Show(this, Lang.T("Windows Hello was not set up (cancelled or unavailable). The vault is created and unlocks with the master password; " +
                                             "Windows Hello can be turned on later in the settings."), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }
        finally
        {
            UseWaitCursor = false;
        }
    }
}

sealed class UnlockDialog : DialogBase
{
    readonly TextBox password = new() { UseSystemPasswordChar = true };
    readonly Label error;
    bool helloRunning;

    public UnlockDialog() : base(Lang.T("Vault locked"))
    {
        Paragraph(Lang.T("The password vault is locked"), bold: true);
        Row(Lang.T("Master password"), password, 260);
        error = Hint("");
        error.ForeColor = Theme.Bad;
        if (Vault.HelloEnabled) AddButton("Windows Hello", (_, _) => _ = HelloAsync());
        Finish(Lang.T("Unlock"));
        Shown += (_, _) =>
        {
            password.Focus();
            // Windows Hello starts by itself, but from here: a Hello prompt that never shows up (or opens
            // behind other windows) leaves the master password usable instead of blocking the unlock.
            if (Vault.HelloEnabled) _ = HelloAsync();
        };
    }

    async Task HelloAsync()
    {
        if (helloRunning) return;
        helloRunning = true;
        error.Text = "";
        try
        {
            var ok = await Vault.UnlockWithHelloAsync();
            if (IsDisposed || !Visible) return;
            if (ok || Vault.IsUnlocked) DialogResult = DialogResult.OK;
            else error.Text = Lang.T("Windows Hello did not confirm the sign-in — enter the master password.");
        }
        finally
        {
            helloRunning = false;
        }
    }

    protected override async Task<bool> AcceptAsync()
    {
        UseWaitCursor = true;
        var ok = await Vault.UnlockAsync(password.Text);
        UseWaitCursor = false;
        if (ok) return true;
        error.Text = Lang.T("Wrong master password.");
        password.SelectAll();
        password.Focus();
        return false;
    }
}

sealed class ChangePasswordDialog : DialogBase
{
    readonly TextBox current = new() { UseSystemPasswordChar = true };
    readonly TextBox password = new() { UseSystemPasswordChar = true };
    readonly TextBox repeat = new() { UseSystemPasswordChar = true };
    readonly Label error;

    public ChangePasswordDialog() : base(Lang.T("Change master password"))
    {
        Row(Lang.T("Current"), current, 260);
        Row(Lang.T("New"), password, 260);
        Row(Lang.T("Repeat"), repeat, 260);
        error = Hint("");
        error.ForeColor = Theme.Bad;
        Finish(Lang.T("Change"));
    }

    protected override async Task<bool> AcceptAsync()
    {
        error.Text = "";
        if (password.Text.Length < 8 || password.Text != repeat.Text)
        {
            error.Text = password.Text.Length < 8 ? Lang.T("The new password must be at least 8 characters.") : Lang.T("The passwords do not match.");
            return false;
        }
        UseWaitCursor = true;
        try
        {
            if (!await Vault.UnlockAsync(current.Text))
            {
                error.Text = Lang.T("The current master password is wrong.");
                return false;
            }
            await Vault.ChangePasswordAsync(password.Text);
            return true;
        }
        finally
        {
            UseWaitCursor = false;
        }
    }
}

/// <summary>Picks already open WinBox windows to move into tabs.</summary>
sealed class CaptureDialog : DialogBase
{
    readonly CheckedListBox list = new() { CheckOnClick = true, IntegralHeight = false, Height = 220 };
    List<WinBoxWindow> windows = new();

    public IEnumerable<WinBoxWindow> Selected => list.CheckedIndices.Cast<int>().Select(i => windows[i]);

    public CaptureDialog() : base(Lang.T("Capture WinBox windows"))
    {
        Hint(Lang.T("Open WinBox windows. The checked ones move into tabs; “Detach window” in the tab menu puts a window back."));
        Wide(list);
        list.Width = 520;
        var refresh = new Button { Text = Lang.T("Refresh list"), AutoSize = true };
        refresh.Click += (_, _) => Fill();
        Wide(refresh);
        Fill();
        Finish(Lang.T("Capture"));
    }

    void Fill()
    {
        windows = WinBoxWindows.Enumerate();
        list.Items.Clear();
        foreach (var w in windows)
            list.Items.Add($"{(w.Title.Length > 0 ? w.Title : Lang.T("(untitled)"))}   — PID {w.Pid}", true);
        if (windows.Count == 0) list.Items.Add(Lang.T("No open WinBox windows."), false);
    }

    protected override Task<bool> AcceptAsync() => Task.FromResult(windows.Count > 0);
}

/// <summary>A row offered for import; <see cref="Exists"/> rows start unchecked and greyed out.</summary>
sealed record ImportRow(object Item, string[] Cells, bool Exists);

/// <summary>Checklist of entries to import (WinBox address book, MobaXterm sessions).</summary>
sealed class ImportDialog : DialogBase
{
    /// <summary>Result when the user asks to pick another file.</summary>
    public const DialogResult OtherFile = DialogResult.Retry;

    readonly ListView list = new()
    {
        View = View.Details,
        CheckBoxes = true,
        FullRowSelect = true,
        ShowItemToolTips = true,
        Width = 680,
        Height = 320,
    };
    readonly CheckBox? passwords;

    public bool WithPasswords => passwords?.Checked == true;
    public IEnumerable<object> Selected => list.CheckedItems.Cast<ListViewItem>().Select(i => i.Tag!);

    public ImportDialog(string title, string source, string[] columns, IReadOnlyList<ImportRow> rows, string hint,
        string? passwordOption = null, bool allowOtherFile = false) : base(title)
    {
        Hint(source);
        foreach (var c in columns) list.Columns.Add(c);
        foreach (var r in rows)
            list.Items.Add(new ListViewItem(r.Cells)
            {
                Tag = r.Item,
                Checked = !r.Exists,
                ForeColor = r.Exists ? Theme.TextDim : Theme.Text,
                ToolTipText = r.Exists ? Lang.T("Already in the list") : "",
            });
        list.AutoResizeColumns(ColumnHeaderAutoResizeStyle.ColumnContent);
        foreach (ColumnHeader c in list.Columns)
            c.Width = Math.Max(c.Width + 12, TextRenderer.MeasureText(c.Text, list.Font).Width + 24);

        var all = new CheckBox { Text = Lang.T("Check all"), AutoSize = true };
        all.CheckedChanged += (_, _) =>
        {
            list.BeginUpdate();
            foreach (ListViewItem i in list.Items) i.Checked = all.Checked;
            list.EndUpdate();
        };
        Wide(list);
        Wide(all);
        if (passwordOption != null)
        {
            passwords = new CheckBox { Text = passwordOption, AutoSize = true, Checked = true };
            Wide(passwords);
        }
        Hint(hint);
        if (allowOtherFile)
        {
            var other = new Button { Text = Lang.T("Another file…"), AutoSize = true };
            other.Click += (_, _) => DialogResult = OtherFile;
            Wide(other);
        }
        Finish(Lang.T("Import"));
    }

    protected override Task<bool> AcceptAsync() => Task.FromResult(list.CheckedItems.Count > 0);
}
