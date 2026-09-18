using System.Drawing;
using ProdToy.Sdk;

namespace ProdToy.Plugins.ShortCutManager;

/// <summary>
/// Modal editor for a shortcut's extra argument sets (<see cref="ArgVariant"/>).
/// The shortcut's main Args field is always the default launch option; the sets
/// managed here appear as additional choices in the launch-options pickers
/// (Shortcuts row "▾" and the Consolidated Launcher's "Args ▾").
/// Works on a copy — the caller reads <see cref="Variants"/> only on OK.
/// </summary>
class ArgVariantsDialog : Form
{
    private readonly PluginTheme _theme;
    private readonly ListView _list;
    private readonly List<ArgVariant> _variants;

    public List<ArgVariant> Variants => _variants;

    public ArgVariantsDialog(PluginTheme theme, List<ArgVariant> current)
    {
        _theme = theme;
        _variants = current.Select(v => v with { }).ToList();

        Text = "Argument sets";
        Icon = IconHelper.CreateAppIcon(theme.Primary);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(640, 430);
        BackColor = theme.BgDark;
        ForeColor = theme.TextPrimary;
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;

        int pad = 16;

        var hint = new Label
        {
            Text = "Named argument sets shown by the launch-options picker (▾ next to Launch). " +
                   "The Args field on the shortcut is always the \"Default\" option.",
            Font = new Font("Segoe UI", 8.5f, FontStyle.Italic),
            ForeColor = theme.TextSecondary,
            AutoSize = false,
            Size = new Size(ClientSize.Width - pad * 2, 32),
            Location = new Point(pad, pad),
            BackColor = Color.Transparent,
        };
        Controls.Add(hint);

        _list = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            BackColor = theme.BgHeader,
            ForeColor = theme.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Location = new Point(pad, pad + 38),
            Size = new Size(ClientSize.Width - pad * 2, 240),
        };
        _list.Columns.Add("Name", 150);
        _list.Columns.Add("Arguments", _list.Width - 158);
        _list.DoubleClick += (_, _) => EditSelected();
        Controls.Add(_list);

        int btnY = _list.Bottom + 10;
        var addBtn = MakeSmallButton("＋ Add", new Point(pad, btnY));
        addBtn.Click += (_, _) => AddNew();
        var editBtn = MakeSmallButton("✎ Edit", new Point(pad + 86, btnY));
        editBtn.Click += (_, _) => EditSelected();
        var removeBtn = MakeSmallButton("🗑 Remove", new Point(pad + 172, btnY));
        removeBtn.Click += (_, _) => RemoveSelected();

        var ok = new RoundedButton
        {
            Text = "OK",
            Font = new Font("Segoe UI Semibold", 10f, FontStyle.Bold),
            Size = new Size(90, 32),
            Location = new Point(ClientSize.Width - pad - 90, ClientSize.Height - 48),
            FlatStyle = FlatStyle.Flat,
            BackColor = theme.Primary,
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
        };
        ok.FlatAppearance.BorderSize = 0;
        ok.FlatAppearance.MouseOverBackColor = theme.PrimaryLight;
        ok.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };
        Controls.Add(ok);

        var cancel = new RoundedButton
        {
            Text = "Cancel",
            Font = new Font("Segoe UI", 9.5f),
            Size = new Size(80, 32),
            Location = new Point(ok.Left - 10 - 80, ok.Top),
            FlatStyle = FlatStyle.Flat,
            BackColor = theme.PrimaryDim,
            ForeColor = theme.TextSecondary,
            Cursor = Cursors.Hand,
        };
        cancel.FlatAppearance.BorderSize = 0;
        cancel.FlatAppearance.MouseOverBackColor = theme.Primary;
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        Controls.Add(cancel);

        AcceptButton = ok;
        CancelButton = cancel;

        RefreshList();
    }

    private RoundedButton MakeSmallButton(string text, Point location)
    {
        var b = new RoundedButton
        {
            Text = text,
            Font = new Font("Segoe UI", 9f),
            Size = new Size(80, 28),
            Location = location,
            FlatStyle = FlatStyle.Flat,
            BackColor = _theme.PrimaryDim,
            ForeColor = _theme.TextPrimary,
            Cursor = Cursors.Hand,
            TabStop = false,
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = _theme.PrimaryLight;
        Controls.Add(b);
        return b;
    }

    private void RefreshList()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var v in _variants)
            _list.Items.Add(new ListViewItem(new[] { v.Name, v.Args }));
        _list.EndUpdate();
    }

    private void AddNew()
    {
        var edited = ArgVariantEditDialog.Prompt(this, _theme, null, TakenNames(exceptIndex: -1));
        if (edited == null) return;
        _variants.Add(edited);
        RefreshList();
        _list.Items[^1].Selected = true;
    }

    private void EditSelected()
    {
        if (_list.SelectedIndices.Count == 0) return;
        int i = _list.SelectedIndices[0];
        var edited = ArgVariantEditDialog.Prompt(this, _theme, _variants[i], TakenNames(exceptIndex: i));
        if (edited == null) return;
        _variants[i] = edited;
        RefreshList();
        _list.Items[i].Selected = true;
    }

    private void RemoveSelected()
    {
        if (_list.SelectedIndices.Count == 0) return;
        int i = _list.SelectedIndices[0];
        _variants.RemoveAt(i);
        RefreshList();
    }

    private HashSet<string> TakenNames(int exceptIndex)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Default" };
        for (int i = 0; i < _variants.Count; i++)
            if (i != exceptIndex) taken.Add(_variants[i].Name);
        return taken;
    }
}

/// <summary>Two-field (name + arguments) editor for one <see cref="ArgVariant"/>.</summary>
class ArgVariantEditDialog : Form
{
    private readonly TextBox _nameBox;
    private readonly TextBox _argsBox;
    private readonly HashSet<string> _takenNames;

    private ArgVariantEditDialog(PluginTheme theme, ArgVariant? existing, HashSet<string> takenNames)
    {
        _takenNames = takenNames;

        Text = existing == null ? "Add argument set" : "Edit argument set";
        Icon = IconHelper.CreateAppIcon(theme.Primary);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(560, 240);
        BackColor = theme.BgDark;
        ForeColor = theme.TextPrimary;
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;

        int pad = 18;
        int inputX = pad + 90;
        int inputW = ClientSize.Width - inputX - pad;

        Controls.Add(new Label
        {
            Text = "Name",
            AutoSize = true,
            Location = new Point(pad, pad + 4),
            BackColor = Color.Transparent,
        });
        _nameBox = MakeBox(theme, new Point(inputX, pad), inputW);
        _nameBox.Text = existing?.Name ?? "";

        Controls.Add(new Label
        {
            Text = "Arguments",
            AutoSize = true,
            Location = new Point(pad, pad + 38),
            BackColor = Color.Transparent,
        });
        _argsBox = MakeBox(theme, new Point(inputX, pad + 34), inputW);
        _argsBox.Text = existing?.Args ?? "";

        Controls.Add(new Label
        {
            Text = "e.g. Name \"watch\" with arguments \"watch run\", or \"Release\" with \"run -c Release\".",
            Font = new Font("Segoe UI", 8.5f, FontStyle.Italic),
            ForeColor = theme.TextSecondary,
            AutoSize = false,
            Size = new Size(ClientSize.Width - pad * 2, 30),
            Location = new Point(pad, pad + 70),
            BackColor = Color.Transparent,
        });

        var ok = new RoundedButton
        {
            Text = "OK",
            Font = new Font("Segoe UI Semibold", 10f, FontStyle.Bold),
            Size = new Size(90, 32),
            Location = new Point(ClientSize.Width - pad - 90, ClientSize.Height - 48),
            FlatStyle = FlatStyle.Flat,
            BackColor = theme.Primary,
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
        };
        ok.FlatAppearance.BorderSize = 0;
        ok.FlatAppearance.MouseOverBackColor = theme.PrimaryLight;
        ok.Click += (_, _) => Commit();
        Controls.Add(ok);

        var cancel = new RoundedButton
        {
            Text = "Cancel",
            Font = new Font("Segoe UI", 9.5f),
            Size = new Size(80, 32),
            Location = new Point(ok.Left - 10 - 80, ok.Top),
            FlatStyle = FlatStyle.Flat,
            BackColor = theme.PrimaryDim,
            ForeColor = theme.TextSecondary,
            Cursor = Cursors.Hand,
        };
        cancel.FlatAppearance.BorderSize = 0;
        cancel.FlatAppearance.MouseOverBackColor = theme.Primary;
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        Controls.Add(cancel);

        AcceptButton = ok;
        CancelButton = cancel;
    }

    private static TextBox MakeBox(PluginTheme theme, Point location, int width) => new()
    {
        Font = new Font("Segoe UI", 10f),
        BackColor = theme.BgHeader,
        ForeColor = theme.TextPrimary,
        BorderStyle = BorderStyle.FixedSingle,
        Size = new Size(width, 26),
        Location = location,
    };

    private void Commit()
    {
        string name = _nameBox.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "Name is required.", "Argument set",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (_takenNames.Contains(name))
        {
            MessageBox.Show(this, $"The name \"{name}\" is already used (\"Default\" is reserved).",
                "Argument set", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>Shows the editor; returns the resulting variant, or null on cancel.</summary>
    public static ArgVariant? Prompt(IWin32Window owner, PluginTheme theme,
        ArgVariant? existing, HashSet<string> takenNames)
    {
        using var dlg = new ArgVariantEditDialog(theme, existing, takenNames);
        if (dlg.ShowDialog(owner) != DialogResult.OK) return null;
        return new ArgVariant { Name = dlg._nameBox.Text.Trim(), Args = dlg._argsBox.Text.Trim() };
    }
}
