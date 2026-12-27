namespace SteamDelta;

sealed class Prompt : Window
{
    readonly TextBox value;
    readonly TextBox? password;
    readonly CheckBox? remember;
    public string Value => value.Text.Trim();
    public string Password => password?.Text ?? "";
    public bool Remember => remember?.Checked == true;
    public bool Reuse { get; private set; }
    public bool Anonymous { get; private set; }

    public Prompt(string title, bool login = false) : base("Account", 410, login ? 336 : 186, true)
    {
        Place(Caption(title, Bold), (w, _) => new(20, 12, w - 40, 26));
        value = Place(Input(), (w, _) => new(20, 44, w - 40, 29));
        var submit = Place(Button(login ? "Sign in" : "Continue", "", title, () =>
        {
            if (Value.Length == 0 || login && Password.Length == 0) { Say("Enter the required fields.", Ink.Amber); return; }
            DialogResult = DialogResult.OK;
        }, true), (w, h) => new(w - 136, h - 97, 116, 36));
        AcceptButton = submit;
        if (login)
        {
            Place(Caption("Password", Small, Ink.Dim), (w, _) => new(20, 79, w - 40, 23));
            password = Place(Input(), (w, _) => new(20, 106, w - 40, 30));
            password.UseSystemPasswordChar = true;
            remember = Place(new CheckBox { Text = "Remember session for this Windows user" }, (w, _) => new(20, 143, w - 40, 29));
            var reuse = Place(Button("Saved session", "user-round", "Use saved Windows-protected session", () =>
            {
                Reuse = true;
                DialogResult = DialogResult.OK;
            }), (_, _) => new(20, 183, 181, 35));
            var forget = Place(Button("Forget", "trash-2", "Delete saved Steam session", () =>
            {
                File.Delete(Steam.Ticket);
                reuse.Enabled = false;
                Say("Saved session removed.");
            }), (_, _) => new(211, 183, 132, 35));
            forget.Enabled = reuse.Enabled = File.Exists(Steam.Ticket);
            Place(Button("Anonymous", "", "Use anonymous Steam access", () =>
            {
                Anonymous = true;
                DialogResult = DialogResult.OK;
            }), (_, h) => new(20, h - 97, 143, 36));
            Say("Steam Guard codes are requested when needed.");
        }
    }

    static TextBox Input() => new() { BorderStyle = BorderStyle.FixedSingle, BackColor = Ink.Panel, ForeColor = Ink.Paper };
}

sealed class Preferences : Window
{
    public Preferences(Store store) : base("Settings", 460, 282, true)
    {
        Place(Caption("Output folder for patches and games", Bold), (w, _) => new(20, 14, w - 40, 25));
        string output = store.Output;
        Tile? path = null;
        path = Place(Button(output, "folder", "Choose output folder", () =>
        {
            if (Folder("Output folder") is { } p) path!.Text = output = p;
        }), (w, _) => new(20, 47, w - 40, 39));
        path.Field = true;
        Place(Caption("Concurrent chunks"), (w, _) => new(20, 112, w - 120, 33));
        var count = Place(new NumericUpDown
        {
            Minimum = 1,
            Maximum = 16,
            Value = store.Parallel,
            BackColor = Ink.Panel,
            ForeColor = Ink.Paper,
            BorderStyle = BorderStyle.FixedSingle
        }, (w, _) => new(w - 96, 115, 76, 30));
        AcceptButton = Place(Button("Save", "", "Save settings", () =>
        {
            Directory.CreateDirectory(output);
            store.Output = output;
            store.Parallel = (int)count.Value;
            store.Save();
            DialogResult = DialogResult.OK;
        }, true), (w, h) => new(w - 125, h - 97, 105, 36));
        Say("Existing jobs keep their original output location.");
    }
}

sealed class DownloadDialog : Window
{
    readonly TextBox query, language;
    readonly ListBox results;
    readonly Tile search, select;
    public uint App { get; private set; }
    public string Language => language.Text.Trim().ToLowerInvariant();

    readonly CheckBox addons, acf;
    public bool Addons => addons.Checked;
    public bool AcfOnly => acf.Checked;

    public DownloadDialog() : base("Download game", 500, 455, true)
    {
        Place(Caption("Steam game name or AppID", Bold), (w, _) => new(20, 12, w - 40, 26));
        query = Place(new TextBox { BackColor = Ink.Panel, ForeColor = Ink.Paper, BorderStyle = BorderStyle.FixedSingle },
            (w, _) => new(20, 48, w - 164, 28));
        search = Place(Button("Find", "file-search", "Search the Steam Store or enter an AppID", Find),
            (w, _) => new(w - 134, 42, 114, 34));
        results = Place(new ListBox
        {
            BackColor = Ink.Panel,
            ForeColor = Ink.Paper,
            BorderStyle = BorderStyle.None,
            IntegralHeight = false,
            HorizontalScrollbar = true
        }, (w, _) => new(20, 88, w - 40, 152));
        Place(Caption("Steam language", Small, Ink.Dim), (_, _) => new(20, 255, 140, 28));
        language = Place(new TextBox { Text = "english", BackColor = Ink.Panel, ForeColor = Ink.Paper, BorderStyle = BorderStyle.FixedSingle },
            (w, _) => new(165, 256, w - 185, 28));
        addons = Place(new CheckBox { Text = "Choose licensed DLC", ForeColor = Ink.Paper },
            (_, _) => new(20, 294, 200, 28));
        acf = Place(new CheckBox { Text = "ACF only (pending install)", ForeColor = Ink.Paper },
            (w, _) => new(229, 294, w - 249, 28));
        select = Place(Button("Review download", "gamepad-2", "Review the exact Steam build before queuing", Choose, true),
            (w, h) => new(w - 214, h - 99, 194, 36));
        acf.CheckedChanged += (_, _) => { select.Text = acf.Checked ? "Review ACF" : "Review download"; select.Invalidate(); };
        select.Enabled = false;
        results.SelectedIndexChanged += (_, _) => select.Enabled = results.SelectedItem is SearchHit;
        results.DoubleClick += (_, _) => Choose();
        query.TextChanged += (_, _) => { results.Items.Clear(); select.Enabled = false; };
        AcceptButton = search;
        Say("Windows · Public branch · Full downloads include an ACF");
    }

    async void Find()
    {
        if (Busy || query.Text.Trim() == "") return;
        running = new();
        query.Enabled = search.Enabled = select.Enabled = false;
        results.Items.Clear();
        Say("Looking up game…");
        try
        {
            var hits = await Catalog.Search(query.Text.Trim(), running.Token);
            results.Items.AddRange(hits);
            results.SelectedIndex = 0;
            Say("Confirm the name, build and size on the next step.");
        }
        catch (Exception ex) { Fail(ex); }
        finally
        {
            running.Dispose(); running = null;
            query.Enabled = search.Enabled = true;
        }
    }

    void Choose()
    {
        if (results.SelectedItem is not SearchHit item || Language.Length == 0) return;
        App = item.Id;
        DialogResult = DialogResult.OK;
    }
}

sealed class DlcDialog : Window
{
    readonly DataGridView grid;
    public uint[] Selected => grid.Rows.Cast<DataGridViewRow>()
        .Where(r => r.Tag is DlcChoice { CanAdd: true } && r.Cells[0].Value is true)
        .Select(r => ((DlcChoice)r.Tag!).Id).ToArray();
    public uint[] Skipped => grid.Rows.Cast<DataGridViewRow>()
        .Where(r => r.Tag is DlcChoice { Installed: true } && r.Cells[0].Value is not true)
        .Select(r => ((DlcChoice)r.Tag!).Id).Order().ToArray();
    public bool Checklist { get; private set; }

    public DlcDialog(Game game, DlcChoice[] items, bool clean = false) : base("Choose DLC", 906, 510, true)
    {
        Place(Caption(game.Name + "   ·   Downloadable content", Bold), (w, _) => new(20, 12, w - 40, 27));
        Place(Caption(clean ? "Choose add-ons for this Windows download. Leave all unchecked for the base game." : "The game is always included. Uncheck DLC to skip it for this transfer.  !  marks an update, staged change or file issue.", Small, Ink.Dim),
            (w, _) => new(20, 43, w - 40, 26));
        grid = Place(new DataGridView
        {
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            RowHeadersVisible = false, MultiSelect = false, EnableHeadersVisualStyles = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            EditMode = DataGridViewEditMode.EditOnEnter,
            BackgroundColor = Ink.Panel, GridColor = Ink.Border, BorderStyle = BorderStyle.None,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            ColumnHeadersHeight = ScalePx(32),
            ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Ink.Border, ForeColor = Ink.Paper, Font = Small },
            DefaultCellStyle = new DataGridViewCellStyle { BackColor = Ink.Panel, ForeColor = Ink.Paper, SelectionBackColor = Ink.Selected, SelectionForeColor = Ink.Paper, Font = Small }
        }, (w, h) => new(20, 78, w - 40, h - 197));
        grid.RowTemplate.Height = ScalePx(34);
        grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Include", FillWeight = 10, SortMode = DataGridViewColumnSortMode.NotSortable });
        foreach (var (title, weight) in new[] { ("DLC", 34), ("AppID", 11), ("Account", 17), ("Client ACF", 14), ("Update / files", 28) })
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = title, FillWeight = weight, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable });
        foreach (var item in items)
        {
            var row = grid.Rows[grid.Rows.Add(item.Installed || item.Staged && item.CanAdd, item.Name, item.Id, item.License, item.Client, item.Status)];
            row.Tag = item;
            row.Cells[1].ToolTipText = item.Name;
            row.Cells[0].ReadOnly = !item.Editable;
            row.Cells[5].ToolTipText = item.Needed
                ? $"{item.State}. Skipping this item can leave the update incomplete."
                : item.Installed ? "File sizes cannot confirm contents. Export checks for full verification." : item.State;
            var color = item.Needed ? Ink.Amber : item.CanAdd ? Ink.Green : Ink.Dim;
            row.Cells[5].Style.ForeColor = row.Cells[5].Style.SelectionForeColor = color;
            if (!item.Editable) row.DefaultCellStyle.ForeColor = Ink.Dim;
        }
        if (clean) grid.Columns[4].Visible = false;
        DlcChoice[] Omitted() => grid.Rows.Cast<DataGridViewRow>()
            .Where(r => r.Cells[0].Value is not true && r.Tag is DlcChoice c && (c.Installed || c.Needed))
            .Select(r => (DlcChoice)r.Tag!).OrderByDescending(c => c.Needed).ToArray();
        void Accept(bool checklist)
        {
            grid.EndEdit();
            var omitted = Omitted();
            if (omitted.Length > 0)
            {
                var names = string.Join("\n", omitted.Take(10).Select(c => $"• {c.Name}  ·  {c.Status}"));
                if (omitted.Length > 10) names += $"\n… plus {omitted.Length - 10} more";
                string warning = omitted.Any(c => c.Needed) ? "Marked DLC may leave the update incomplete. " : "";
                if (!Confirm($"Skip these items for this transfer?\n\n{names}\n\n{warning}Steam may download them later. Skipping installed DLC disables Sync Steam.")) return;
            }
            Checklist = checklist;
            DialogResult = DialogResult.OK;
        }
        if (!clean) Place(Button("Export checks", "file-output", "Verify only the game and checked DLC", () => Accept(true)),
            (w, h) => new(w - 395, h - 100, 170, 36));
        Place(Button(clean ? "Continue" : "Review patch", "package-open", "Review the game and selected DLC", () => Accept(false), true),
            (w, h) => new(w - 215, h - 100, 195, 36));
        var count = Place(Caption("", Bold), (w, h) => new(20, h - 100, w - 430, 36));
        void RefreshCount()
        {
            int skipped = Skipped.Length, added = Selected.Length;
            int warnings = Omitted().Count(c => c.Needed);
            int kept = items.Count(c => c.Installed) - skipped;
            count.Text = $"{(kept + added == 0 ? "Base game only" : $"Game + {kept + added} DLC")}   ·   {added} new   ·   {skipped} skipped";
            if (clean) { count.Text = $"Base game + {added} DLC"; Say("Steam checks access to each selected depot before download."); }
            else if (warnings > 0) Say($"Warning! {warnings} marked item(s) excluded. Steam may still need files after this update.", Ink.Amber);
            else if (skipped > 0) Say("Skipped DLC stays on disk. Sync Steam is unavailable for partial transfers.", Ink.Amber);
            else Say("Installed reflects the client ACF. Export checks to verify file contents, including same-size changes.");
        }
        grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (grid.IsCurrentCellDirty) grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        grid.CellValueChanged += (_, _) => RefreshCount();
        RefreshCount();
    }
}

sealed class InstallReview : Window
{
    public InstallReview(Game game, Plan plan, List<string> rows, string action, string output)
        : base("Review Windows files", 720, 442, true)
    {
        Place(Caption($"{game.Name}  ·  {game.App}  ·  Build {game.Build}  ·  {game.Language}", Bold), (w, _) => new(20, 12, w - 40, 28));
        Place(Caption("Depot ID   ·   Content   ·   Download   ·   Installed   ·   Manifest ID", Small, Ink.Dim), (w, _) => new(20, 44, w - 40, 24));
        var list = Place(new ListBox { BackColor = Ink.Panel, ForeColor = Ink.Paper, HorizontalScrollbar = true,
            BorderStyle = BorderStyle.None, IntegralHeight = false }, (w, _) => new(20, 72, w - 40, 182));
        list.Items.AddRange(rows.ToArray());
        Place(Caption($"Game download {Ink.Size(plan.Download)}    ·    Installed {Ink.Size(plan.Total)}", Bold),
            (w, _) => new(20, 263, w - 40, 28));
        Place(Caption(action, Small), (w, _) => new(20, 300, w - 40, 27));
        Place(Button("Cancel", "x", "Cancel", () => DialogResult = DialogResult.Cancel),
            (w, _) => new(w - 309, 340, 125, 36));
        Place(Button("Confirm", "shield-check", "Confirm selection", () => DialogResult = DialogResult.OK, true),
            (w, _) => new(w - 176, 340, 156, 36));
        Say(output);
    }
}

sealed class EditionDialog : Window
{
    readonly ListBox editions;
    public int Selection => editions.SelectedIndex;

    public EditionDialog(EditionChoice choice) : base("Choose a licensed edition", 660, 342, true)
    {
        Place(Caption("Steam lists two licensed editions with conflicting files.", Bold), (w, _) => new(20, 12, w - 40, 26));
        Place(Caption("Select the edition you recognize or cancel and check your Steam package.", Small),
            (w, _) => new(20, 40, w - 40, 24));
        editions = Place(new ListBox { AccessibleName = "Licensed editions", BackColor = Ink.Panel,
            ForeColor = Ink.Paper, HorizontalScrollbar = true, IntegralHeight = false, BorderStyle = BorderStyle.None },
            (w, _) => new(20, 78, w - 40, 137));
        foreach (var (plan, layout) in choice.Choices)
            editions.Items.Add($"Install depots {string.Join(", ", plan.To.Depots.Keys)}   ·   Skip {layout.Alternative}   ·   {Ink.Size(plan.Total)} installed");
        CancelButton = Place(Button("Cancel", "x", "Cancel selection", () => DialogResult = DialogResult.Cancel),
            (w, h) => new(w - 309, h - 100, 125, 36));
        var review = Place(Button("Review", "file-search", "Review selected edition", () => DialogResult = DialogResult.OK, true),
            (w, h) => new(w - 176, h - 100, 156, 36));
        review.Enabled = false;
        editions.SelectedIndexChanged += (_, _) => review.Enabled = Selection >= 0;
        Say(choice.Message, Ink.Amber);
    }
}
