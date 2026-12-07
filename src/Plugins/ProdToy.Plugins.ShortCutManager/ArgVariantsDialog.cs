using System.Drawing;
using ProdToy.Sdk;

namespace ProdToy.Plugins.ShortCutManager;

/// <summary>
/// Modal editor for a shortcut's argument sets. The first row is always the
/// "Default" set — the shortcut's main Args field, shown/edited/cleared here
/// like any other row (its name is fixed and it can't be removed, only
/// emptied). The remaining rows are the extra named <see cref="ArgVariant"/>s
/// offered by the launch-options pickers (Shortcuts row "▾" and the
/// Consolidated Launcher's "Args ▾"). Works on copies — the caller reads
/// <see cref="DefaultArgs"/> + <see cref="Variants"/> only on OK.
/// </summary>
class ArgVariantsDialog : Form
{
    private readonly PluginTheme _theme;
    private readonly LaunchProfile _profile;
    private readonly string _shortcutName;
    private readonly ListView _list;
    private readonly List<ArgVariant> _variants;
    private string _defaultArgs;

    /// <summary>The (possibly edited) default arguments — the caller writes
    /// this back into the main Args textbox on OK.</summary>
    public string DefaultArgs => _defaultArgs;
    public List<ArgVariant> Variants => _variants;

    public ArgVariantsDialog(PluginTheme theme, LaunchProfile profile, string shortcutName,
        string defaultArgs, List<ArgVariant> current)
    {
        _theme = theme;
        _profile = profile;
        _shortcutName = shortcutName;
        _defaultArgs = defaultArgs?.Trim() ?? "";
        _variants = current.Select(v => v with { }).ToList();

        Text = "Argument sets";
        Icon = IconHelper.CreateAppIcon(theme.Primary);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(680, 440);
        BackColor = theme.BgDark;
        ForeColor = theme.TextPrimary;
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;

        int pad = 16;

        var hint = new Label
        {
            Text = "Argument sets shown by the launch-options picker (▾ next to Launch). " +
                   "\"Default\" is the shortcut's main Args field — edit or clear it here; the rest are extra named sets.",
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
            Size = new Size(ClientSize.Width - pad * 2, 250),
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
        var cloneBtn = MakeSmallButton("⧉ Clone", new Point(pad + 172, btnY));
        cloneBtn.Click += (_, _) => CloneSelected();
        var removeBtn = MakeSmallButton("🗑 Remove", new Point(pad + 258, btnY));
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
        // Row 0 is always the Default set (the main Args field).
        _list.Items.Add(new ListViewItem(new[]
        {
            "Default",
            _defaultArgs.Length == 0 ? "(no args)" : _defaultArgs,
        })
        { Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold) });
        foreach (var v in _variants)
            _list.Items.Add(new ListViewItem(new[] { v.Name, v.Args }));
        _list.EndUpdate();
    }

    private void AddNew()
    {
        var edited = ArgVariantEditDialog.Prompt(this, _theme, _profile, _shortcutName,
            null, TakenNames(exceptIndex: -1), nameLocked: false);
        if (edited == null) return;
        _variants.Add(edited);
        RefreshList();
        _list.Items[^1].Selected = true;
    }

    private void EditSelected()
    {
        if (_list.SelectedIndices.Count == 0) return;
        int i = _list.SelectedIndices[0];

        if (i == 0)
        {
            // Default row: args editable, name fixed.
            var editedDefault = ArgVariantEditDialog.Prompt(this, _theme, _profile, _shortcutName,
                new ArgVariant { Name = "Default", Args = _defaultArgs },
                TakenNames(exceptIndex: -1), nameLocked: true);
            if (editedDefault == null) return;
            _defaultArgs = editedDefault.Args;
            RefreshList();
            _list.Items[0].Selected = true;
            return;
        }

        int vi = i - 1;
        var edited = ArgVariantEditDialog.Prompt(this, _theme, _profile, _shortcutName,
            _variants[vi], TakenNames(exceptIndex: vi), nameLocked: false);
        if (edited == null) return;
        _variants[vi] = edited;
        RefreshList();
        _list.Items[i].Selected = true;
    }

    /// <summary>Duplicate the selected set (Default included) into a new named
    /// set — the editor opens pre-filled with the source's args and a unique
    /// "&lt;name&gt; (copy)" suggestion so it can be adjusted before saving.</summary>
    private void CloneSelected()
    {
        if (_list.SelectedIndices.Count == 0) return;
        int i = _list.SelectedIndices[0];
        var source = i == 0
            ? new ArgVariant { Name = "Default", Args = _defaultArgs }
            : _variants[i - 1];

        var taken = TakenNames(exceptIndex: -1);
        string baseName = $"{source.Name} (copy)";
        string candidate = baseName;
        int n = 2;
        while (taken.Contains(candidate)) candidate = $"{baseName} {n++}";

        var edited = ArgVariantEditDialog.Prompt(this, _theme, _profile, _shortcutName,
            source with { Name = candidate }, taken, nameLocked: false);
        if (edited == null) return;
        _variants.Add(edited);
        RefreshList();
        _list.Items[^1].Selected = true;
    }

    private void RemoveSelected()
    {
        if (_list.SelectedIndices.Count == 0) return;
        int i = _list.SelectedIndices[0];
        if (i == 0)
        {
            // The Default set can't be removed — clearing its args empties the
            // main Args textbox when the dialog is confirmed.
            _defaultArgs = "";
            RefreshList();
            _list.Items[0].Selected = true;
            return;
        }
        _variants.RemoveAt(i - 1);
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

/// <summary>
/// Editor for one argument set: name + arguments, with the same suggestion
/// chips as the main edit form's args box (toggle a token, ✓ when applied).
/// For the Default set the name is locked.
/// </summary>
class ArgVariantEditDialog : Form
{
    private readonly PluginTheme _theme;
    private readonly string _shortcutName;
    private readonly TextBox _nameBox;
    private readonly TextBox _argsBox;
    private readonly FlowLayoutPanel _chipPanel;
    private readonly HashSet<string> _takenNames;
    private readonly bool _nameLocked;

    private ArgVariantEditDialog(PluginTheme theme, LaunchProfile profile, string shortcutName,
        ArgVariant? existing, HashSet<string> takenNames, bool nameLocked)
    {
        _theme = theme;
        _shortcutName = shortcutName;
        _takenNames = takenNames;
        _nameLocked = nameLocked;

        Text = nameLocked ? "Edit default arguments"
            : existing == null ? "Add argument set" : "Edit argument set";
        Icon = IconHelper.CreateAppIcon(theme.Primary);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(620, 360);
        BackColor = theme.BgDark;
        ForeColor = theme.TextPrimary;
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;

        int pad = 18;
        int inputX = pad + 92;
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
        _nameBox.ReadOnly = nameLocked;
        if (nameLocked) _nameBox.ForeColor = theme.TextSecondary;
        Controls.Add(_nameBox);

        Controls.Add(new Label
        {
            Text = "Arguments",
            AutoSize = true,
            Location = new Point(pad, pad + 38),
            BackColor = Color.Transparent,
        });
        _argsBox = MakeBox(theme, new Point(inputX, pad + 34), inputW);
        _argsBox.Text = existing?.Args ?? "";
        Controls.Add(_argsBox);

        // Same hint + suggestion chips as the main form's args box.
        Controls.Add(new Label
        {
            Text = profile.ArgsHint,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Italic),
            ForeColor = theme.TextSecondary,
            AutoSize = false,
            Size = new Size(ClientSize.Width - pad * 2, 30),
            Location = new Point(pad, pad + 68),
            BackColor = Color.Transparent,
        });

        _chipPanel = new FlowLayoutPanel
        {
            Location = new Point(pad, pad + 100),
            Size = new Size(ClientSize.Width - pad * 2, 96),
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoScroll = false,
            BackColor = Color.Transparent,
            Margin = new Padding(0),
        };
        Controls.Add(_chipPanel);
        BuildChips(profile);
        _argsBox.TextChanged += (_, _) => RefreshChipStates();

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

    /// <summary>Suggestion chips identical to the main form's: click toggles the
    /// token in the args box; "/rename &lt;name&gt;" inserts the shortcut's name.</summary>
    private void BuildChips(LaunchProfile profile)
    {
        foreach (var option in profile.SuggestedTokens)
        {
            string token = option.Label;
            var chip = new RoundedButton
            {
                Text = token,
                Tag = token,
                Font = new Font("Consolas", 9f),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 0, 6, 6),
                Padding = new Padding(8, 2, 8, 2),
                FlatStyle = FlatStyle.Flat,
                BackColor = _theme.PrimaryDim,
                ForeColor = _theme.TextPrimary,
                Cursor = Cursors.Hand,
            };
            chip.FlatAppearance.BorderSize = 0;
            chip.FlatAppearance.MouseOverBackColor = _theme.PrimaryLight;
            string captured = token;
            chip.Click += (_, _) =>
            {
                _argsBox.Text = captured.Contains("<name>")
                    ? ShortcutEditForm.ToggleRenameDirective(_argsBox.Text, _shortcutName)
                    : ShortcutEditForm.ToggleArgsToken(_argsBox.Text, captured);
                _argsBox.Focus();
                _argsBox.SelectionStart = _argsBox.Text.Length;
                RefreshChipStates();
            };
            _chipPanel.Controls.Add(chip);
        }
        RefreshChipStates();
    }

    private void RefreshChipStates()
    {
        foreach (Control c in _chipPanel.Controls)
        {
            if (c is not RoundedButton chip || chip.Tag is not string token) continue;
            bool active = token.Contains("<name>")
                ? ShortcutEditForm._renameRx.IsMatch(_argsBox.Text ?? "")
                : ShortcutEditForm.ArgsHasToken(_argsBox.Text, token);
            chip.Text = active ? "✓ " + token : token;
            chip.BackColor = active ? _theme.Primary : _theme.PrimaryDim;
            chip.ForeColor = active ? Color.White : _theme.TextPrimary;
        }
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
        if (!_nameLocked)
        {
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
        }
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>Shows the editor; returns the resulting variant, or null on cancel.
    /// With <paramref name="nameLocked"/> the name is fixed (the Default set).</summary>
    public static ArgVariant? Prompt(IWin32Window owner, PluginTheme theme, LaunchProfile profile,
        string shortcutName, ArgVariant? existing, HashSet<string> takenNames, bool nameLocked)
    {
        using var dlg = new ArgVariantEditDialog(theme, profile, shortcutName, existing, takenNames, nameLocked);
        if (dlg.ShowDialog(owner) != DialogResult.OK) return null;
        return new ArgVariant
        {
            Name = nameLocked ? (existing?.Name ?? "Default") : dlg._nameBox.Text.Trim(),
            Args = dlg._argsBox.Text.Trim(),
        };
    }
}
