using System.Diagnostics;

namespace SteamDelta;

sealed class ServerWindow : Window
{
    readonly Store store = Store.Load();
    readonly DataGridView games, queue;
    readonly Tile account, check, generate, remove, manual, enqueue, open, start, pause, cancel, discard, retry, up, down, dlc;
    readonly List<Tile> idle = [];
    readonly Panel empty, waiting;
    readonly Label current;
    Steam? steam;
    Job? active;
    bool cancelJob, refreshing;
    Title? SelectedGame => games.CurrentRow?.Tag as Title;
    Job? SelectedJob => queue.CurrentRow?.Tag as Job;

    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        using var instance = new Mutex(true, @"Local\SteamDelta.Server", out bool first);
        if (!first) { MessageBox.Show("SteamDelta Server is already running."); return; }
        Application.Run(new ServerWindow());
    }

    ServerWindow() : base("Server", 974, 620)
    {
        Tile Tool(string name, string icon, string help, int right, int y, int width, Action run, bool primary = false)
        {
            var b = Place(Button(name, icon, help, run, primary), (w, h) => new(w - right - width, y < 0 ? h + y : y, width, 34));
            idle.Add(b);
            return b;
        }
        account = Tool("Sign in", "user-round", "Steam account or anonymous access", 64, 15, 155, Account);
        Tool("", "settings-2", "Settings", 20, 15, 36, () => { using var p = new Preferences(store); p.ShowDialog(this); });
        Tool("", "shield-check", "Verify a patch", 227, 15, 36, Verify);
        open = Tool("", "folder-open", "Open patch folder", 271, 15, 36, OpenFolder);
        Tile? checksButton = null;
        checksButton = Tool("Export checks", "file-output", "Create a .jcheck for the selected game or an existing patch", 315, 15, 152, () => CheckOptions(checksButton!));
        Tool("Download game", "gamepad-2", "Get clean Windows game files by name or AppID", 475, 15, 180, DownloadGame);
        dlc = Tool("DLC", "list-plus", "Choose which DLC to include with the game", 856, 68, 98, AddDlc);
        Tool("Load repair", "file-search", "Queue a .jrepair request offline", 700, 68, 148, () =>
        {
            if (Open("jrepair") is { } path) ImportRepair(path);
        });
        Tool("Import", "file-plus-2", "Import a .jinfo baseline or .jrepair request", 582, 68, 110, Import);
        Tool("Check all", "list-restart", "Resolve all updates now", 449, 68, 125, () => Check(true));
        check = Tool("Check", "refresh-cw", "Check selected game", 340, 68, 101, () => Check(false));
        manual = Tool("", "files", "Use another .jinfo as an exact target", 296, 68, 36, Manual);
        remove = Tool("", "trash-2", "Remove game", 252, 68, 36, RemoveGame);
        remove.Danger = true;
        enqueue = Tool("", "list-plus", "Add to queue without starting", 204, 68, 36, () => Add(false));
        generate = Tool("Generate patch", "package-open", "Queue and start processing", 20, 68, 176, () => Add(true), true);
        games = Place(Grid(("Game", 25), ("Installed", 13), ("Target", 13), ("Download", 13), ("Patch", 12), ("Status", 24)), (w, h) => new(20, 115, w - 40, h - 378));
        empty = Place(Empty("file-plus-2", "Import a .jinfo for updates. Repairs appear in the queue below."), (w, h) => new(22, 151, w - 44, h - 416));
        Place(Caption("Queue", new Font("Segoe UI Semibold", 12)), (_, h) => new(21, h - 250, 97, 34));
        current = Place(Caption("", Small, Ink.Dim), (w, h) => new(112, h - 250, w - 543, 34));
        up = Tool("", "arrow-up", "Move job up", 378, -250, 36, () => MoveJob(-1));
        down = Tool("", "arrow-down", "Move job down", 334, -250, 36, () => MoveJob(1));
        discard = Tool("", "trash-2", "Remove job and its partial download", 290, -250, 36, RemoveJob);
        discard.Danger = true;
        retry = Tool("", "rotate-ccw", "Retry selected job", 246, -250, 36, () => Start(SelectedJob));
        cancel = Tool("", "x", "Cancel operation", 202, -250, 36, () => Stop(true));
        cancel.Danger = true;
        pause = Tool("", "pause", "Pause after current requests finish", 158, -250, 36, () => Stop(false));
        start = Tool("Start", "play", "Run queue or resume a paused job", 20, -250, 130, () => Start(SelectedJob?.State == "Paused" ? SelectedJob : null));
        queue = Place(Grid(("Game", 29), ("Transition", 27), ("Status", 44)), (w, h) => new(20, h - 205, w - 40, 143));
        waiting = Place(Empty("layers", "Load or drop a .jrepair file to queue a repair"), (w, h) => new(22, h - 169, w - 44, 105));
        empty.BringToFront();
        waiting.BringToFront();
        games.SelectionChanged += (_, _) => ControlsState();
        queue.SelectionChanged += (_, _) => ControlsState();
        AllowDrop = true;
        DragEnter += (_, e) => e.Effect = !Busy && DroppedRepair(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) =>
        {
            if (!Busy && DroppedRepair(e) is { } path) ImportRepair(path);
        };
        FormClosed += (_, _) => steam?.Dispose();
        Render();
        Say("Manual checks only. Sign in to access Steam content.");
    }

    Panel Empty(string icon, string text)
    {
        var panel = new Panel { BackColor = Ink.Panel };
        var label = Caption(text, Small, Ink.Dim);
        label.TextAlign = ContentAlignment.MiddleCenter;
        var glyph = new PictureBox { Image = Ink.Glyph(icon), SizeMode = PictureBoxSizeMode.Zoom };
        panel.Controls.AddRange([label, glyph]);
        panel.Resize += (_, _) =>
        {
            int middle = panel.Height / 2, size = ScalePx(22);
            glyph.SetBounds((panel.Width - size) / 2, middle - ScalePx(26), size, size);
            label.SetBounds(0, middle + ScalePx(3), panel.Width, ScalePx(24));
        };
        return panel;
    }

    DataGridView Grid(params (string name, int weight)[] columns)
    {
        var grid = new DataGridView
        {
            ReadOnly = true,
            MultiSelect = false,
            AllowUserToResizeRows = false,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            BorderStyle = BorderStyle.None,
            BackgroundColor = Ink.Panel,
            EnableHeadersVisualStyles = false,
            GridColor = Ink.Border,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
            ColumnHeadersHeight = ScalePx(34),
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
            ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
            {
                BackColor = Color.FromArgb(41, 42, 55),
                ForeColor = Ink.Dim,
                SelectionBackColor = Color.FromArgb(41, 42, 55),
                Font = Small,
                Padding = new Padding(ScalePx(8), 0, 0, 0)
            },
            DefaultCellStyle = new DataGridViewCellStyle
            {
                BackColor = Ink.Panel,
                ForeColor = Ink.Paper,
                SelectionBackColor = Ink.Selected,
                SelectionForeColor = Ink.Paper,
                Font = Small,
                Padding = new Padding(ScalePx(8), 0, 0, 0)
            }
        };
        grid.RowTemplate.Height = ScalePx(35);
        foreach (var (name, weight) in columns)
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = name, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable });
        return grid;
    }

    void Render()
    {
        refreshing = true;
        var title = SelectedGame;
        var selected = SelectedJob;
        games.Rows.Clear();
        queue.Rows.Clear();
        foreach (var t in store.Games)
        {
            string size = t.Output != null && File.Exists(t.Output) ? Ink.Size(new FileInfo(t.Output).Length) : "—";
            var row = games.Rows[games.Rows.Add(t.Source.Name, t.Source.Build, t.Target?.Build.ToString() ?? "—",
                t.Download.HasValue ? Ink.Size(t.Download.Value) : "—", size, t.Status)];
            row.Tag = t;
            if (t == title) games.CurrentCell = row.Cells[0];
            row.Cells[5].Style.ForeColor = t.Status switch { "Ready" or "Current" or "Generated" => Ink.Green, "Imported" => Ink.Dim, _ => Ink.Amber };
        }
        foreach (var j in store.Queue)
        {
            string status = j.Error ?? j.State;
            if (j.Target.Partial) status += $" · {j.Target.SkippedDlc!.Length} DLC skipped";
            if (j.Repair is { } request && j.Error == null)
            {
                int missing = request.Files.Count(d => d.Actual == -1);
                status += $" · {missing} missing · {request.Files.Length - missing} changed";
            }
            var row = queue.Rows[queue.Rows.Add(j.Source.Name, j.Repair != null ? $"Repair · {j.Target.Build}" : j.Full ? $"Full game · {j.Target.Build}" : j.Target.Depots.Count > j.Source.Depots.Count ? $"Game + DLC · {j.Target.Build}" : $"{j.Source.Build}  →  {j.Target.Build}", status)];
            row.Cells[2].ToolTipText = status;
            row.Tag = j;
            if (j == selected) queue.CurrentCell = row.Cells[0];
            row.Cells[2].Style.ForeColor = j.State switch { "Failed" => Ink.Red, "Active" => Ink.Green, "Paused" => Ink.Amber, _ => Ink.Dim };
        }
        empty.Visible = store.Games.Count == 0;
        waiting.Visible = store.Queue.Count == 0;
        refreshing = false;
        ControlsState();
    }

    void ControlsState()
    {
        if (refreshing) return;
        foreach (var b in idle) b.Enabled = !Busy;
        var t = SelectedGame;
        var j = SelectedJob;
        dlc.Enabled = manual.Enabled = remove.Enabled = check.Enabled = !Busy && t != null;
        generate.Enabled = enqueue.Enabled = !Busy && t?.Target != null && t.Download != null && !t.Source.Matches(t.Target);
        pause.Enabled = active != null;
        cancel.Enabled = Busy;
        discard.Enabled = !Busy && j != null;
        retry.Enabled = !Busy && j?.State == "Failed";
        start.Text = j?.State == "Paused" ? "Resume" : "Start";
        start.Enabled = !Busy && (j?.State == "Paused" || store.Queue.Any(q => q.State == "Queued"));
        up.Enabled = !Busy && j != null && store.Queue.IndexOf(j) > 0;
        down.Enabled = !Busy && j != null && store.Queue.IndexOf(j) < store.Queue.Count - 1;
        account.Text = steam?.Online == true ? "Sign out" : "Sign in";
    }

    async Task Work(string stage, Func<CancellationToken, Task> run)
    {
        if (Busy) return;
        Record(stage);
        running = new();
        ResetBar();
        ControlsState();
        Say(stage + "…");
        try { await run(running.Token); }
        catch (Exception e) { Fail(e); }
        finally
        {
            running.Dispose();
            running = null;
            active = null;
            current.Text = "";
            try { store.Save(); } catch (Exception e) { Fail(e); }
            Render();
        }
    }

    bool Connected()
    {
        if (steam?.Online == true) return true;
        Say("Sign in to Steam first. Anonymous access is available for some depots.", Ink.Amber);
        ControlsState();
        return false;
    }

    async void Account()
    {
        if (steam?.Online == true)
        {
            steam.Dispose(); steam = null;
            ControlsState(); Say("Signed out. Use Sign in to manage saved sessions.");
            return;
        }
        using var login = new Prompt("Steam account name", true);
        if (login.ShowDialog(this) != DialogResult.OK) return;
        steam?.Dispose();
        steam = new();
        var guard = new Guard(title =>
        {
            var code = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            BeginInvoke(() =>
            {
                using var dialog = new Prompt(title);
                if (dialog.ShowDialog(this) == DialogResult.OK) code.SetResult(dialog.Value);
                else code.SetCanceled();
            });
            return code.Task;
        }, () =>
        {
            var choice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            BeginInvoke(() =>
            {
                bool accept = MessageBox.Show(this, "Approve in Steam Mobile? Choose No to enter a code instead, if supported.",
                    "Steam Guard", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes;
                if (accept) Say("Approve this sign-in in Steam Mobile…");
                choice.SetResult(accept);
            });
            return choice.Task;
        });
        await Work("Connecting to Steam", async token =>
        {
            try
            {
                string user = login.Anonymous ? "" : login.Value, password = login.Password;
                bool remember = login.Remember, reuse = login.Reuse;
                await Task.Run(() => steam.Login(user, password, remember, reuse, guard, token), token);
                Say(login.Anonymous ? "Connected anonymously." : "Signed in to Steam.", Ink.Green);
            }
            catch { steam.Dispose(); steam = null; throw; }
        });
    }

    static string? DroppedRepair(DragEventArgs e) =>
        e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files &&
        files[0].EndsWith(".jrepair", StringComparison.OrdinalIgnoreCase) ? files[0] : null;

    async void ImportRepair(string path)
    {
        Job? loaded = null;
        await Work("Reading repair request", async token =>
        {
            var job = await Task.Run(() => Job.LoadRepair(path, store.Output), token);
            token.ThrowIfCancellationRequested();
            store.Queue.Add(job);
            loaded = job;
            string action = steam?.Online == true ? "Click Start" : "Sign in and click Start";
            Say($"{job.Target.Name} · Repair queued for build {job.Target.Build}. {action} to review the download.", Ink.Green);
        });
        if (loaded != null) queue.CurrentCell = queue.Rows[store.Queue.IndexOf(loaded)].Cells[0];
    }

    async void Import()
    {
        using var pick = new OpenFileDialog
        {
            Filter = "SteamDelta imports (*.jinfo, *.jrepair)|*.jinfo;*.jrepair|Repair request (*.jrepair)|*.jrepair|Game information (*.jinfo)|*.jinfo"
        };
        if (pick.ShowDialog(this) != DialogResult.OK) return;
        string path = pick.FileName;
        if (path.EndsWith(".jrepair", StringComparison.OrdinalIgnoreCase))
        {
            ImportRepair(path);
            return;
        }
        await Work("Reading game information", async _ =>
        {
            ClientFiles? snapshot = null;
            var game = await Task.Run(() => Info.Import(path, Steam.ImportCache, files => snapshot = files));
            var old = store.Games.Find(t => t.Source.App == game.App);
            if (old != null)
            {
                if (!Confirm("Replace this baseline? Existing queued jobs retain their own manifest sets.")) return;
                store.Games.Remove(old);
            }
            store.Games.Add(new() { Source = game, Snapshot = snapshot });
            if (game.Dlc is { Count: > 0 } && snapshot?.Lengths == null)
                Say("Installed DLC imported. Export again with Client 1.2.6 for file sizes.", Ink.Amber);
            else Say(game.Label, Ink.Green);
        });
    }

    void RemoveGame()
    {
        if (SelectedGame is { } t && Confirm("Remove this game from the list? Queued jobs and patches will be kept."))
        { store.Games.Remove(t); store.Save(); Render(); }
    }

    void OpenFolder()
    {
        string folder = SelectedGame?.Output is { } path ? Path.GetDirectoryName(path)! : store.Output;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { folder } });
    }

    async void Verify()
    {
        if (Open("jpatch") is not { } p) return;
        var report = Reporter();
        await Work("Checking patch", async token =>
        {
            await Task.Run(() => { using var pkg = new Package(p); pkg.Verify(report, token); });
            Say("Index and payload checksums passed. This does not establish authenticity.", Ink.Green);
        });
    }

    void CheckOptions(Tile owner)
    {
        if (!Connected()) return;
        var menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            BackColor = Ink.Panel,
            ForeColor = Ink.Paper,
            Font = Font,
            RenderMode = ToolStripRenderMode.System
        };
        if (SelectedGame?.Source is { } game)
        {
            menu.Items.Add($"Latest build · {game.Name}", null, (_, _) => ExportChecks(game, true));
            if (game.PendingTarget() is { } pending)
                menu.Items.Add($"Verify pending build {pending.Build} with Steam", null, (_, _) => ExportChecks(pending, false));
        }
        menu.Items.Add("Target of existing .jpatch…", null, (_, _) => ExportChecks(null, false));
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(owner, new Point(0, owner.Height));
    }

    async void ExportChecks(Game? source, bool latest)
    {
        string? path = source == null ? Open("jpatch") : null;
        if (source == null && path == null) return;
        using var save = new SaveFileDialog
        {
            Filter = "SteamDelta check file|*.jcheck",
            FileName = (source == null ? Path.GetFileNameWithoutExtension(path) : $"{source.App}-{(latest ? "latest" : source.Build.ToString())}") + ".jcheck",
            OverwritePrompt = true
        };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        var output = save.FileName;
        if (path != null && Path.GetFullPath(path).Equals(Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
        { Say("Choose a separate check file.", Ink.Amber); return; }
        await Work("Reading exact target manifests", async token =>
        {
            Game target;
            bool corrected = false;
            if (source != null)
            {
                var live = await steam!.Latest(source, token);
                target = latest ? live : Catalog.ResolvePending(source, live);
                corrected = !latest && !source.Matches(target);
            }
            else
            {
                target = await Task.Run(() => { using var p = new Package(path!); return p.Plan.To; }, token);
                Catalog.CheckPinned(target, await steam!.Latest(target, token));
            }
            token.ThrowIfCancellationRequested();
            await SaveChecks(target, output, token);
            Say(corrected ? $"Staging was stale. Exported Steam's current manifests for build {target.Build}." :
                $"Exported checks for {target.Name}, build {target.Build}. Transfer the .jcheck to Client.", Ink.Green);
        });
    }

    async Task SaveChecks(Game target, string output, CancellationToken token)
    {
        var checks = await Resolve(target, target, token, true);
        token.ThrowIfCancellationRequested();
        await Task.Run(() =>
        {
            string temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { Package.WriteChecks(checks, temp); File.Move(temp, output, true); }
            finally { File.Delete(temp); }
        }, token);
    }

    async void AddDlc()
    {
        if (SelectedGame is not { } title || !Connected()) return;
        var source = title.Source;
        await Work("Comparing DLC licenses, manifests and client file sizes", async token =>
        {
            var choices = await Task.Run(() => steam!.DlcChoices(source, token, title.Snapshot), token);
            token.ThrowIfCancellationRequested();
            if (choices.Length == 0) { Say("Steam lists no DLC for this game."); return; }
            using var dialog = new DlcDialog(source, choices);
            if (dialog.ShowDialog(this) != DialogResult.OK) { Say("DLC selection closed."); return; }
            var selected = dialog.Selected;
            var skipped = dialog.Skipped;
            var scope = source with { SkippedDlc = skipped.Length == 0 ? null : skipped };
            Say("Checking selected DLC against Steam…");
            var target = await steam!.Latest(scope, token, selected);
            token.ThrowIfCancellationRequested();
            if (dialog.Checklist)
            {
                using var save = new SaveFileDialog
                {
                    Filter = "SteamDelta check file|*.jcheck",
                    FileName = $"{source.App}-{target.Build}-DLC.jcheck", OverwritePrompt = true
                };
                if (save.ShowDialog(this) != DialogResult.OK) { Say("Export canceled."); return; }
                await SaveChecks(target, save.FileName, token);
                Say($"Exported game checks · {selected.Length} new DLC · {skipped.Length} skipped. Use Client 1.2.6.", Ink.Green);
                return;
            }
            var plan = await Resolve(source, target, token, snapshot: title.Snapshot);
            token.ThrowIfCancellationRequested();
            if (plan.Steps.Count == 0 && (target.Partial || source.Matches(target)))
            {
                Say("No file changes found for this selection. Export checks to verify file contents.", Ink.Amber);
                return;
            }
            string names = string.Join("\n", choices.Where(c => selected.Contains(c.Id) || c.Installed && !skipped.Contains(c.Id)).Take(8).Select(c => "• " + c.Name));
            int total = choices.Count(c => c.Installed) - skipped.Length + selected.Length;
            if (total == 0) names = "Base game only";
            if (total > 8) names += $"\n… plus {total - 8} more";
            if (skipped.Length != 0) names += $"\n\n{skipped.Length} installed DLC skipped. Sync Steam will be unavailable.";
            if (!Confirm($"{source.Name}  ·  Build {source.Build} → {target.Build}\n\n{names}\n\nDownload {Ink.Size(plan.Download)}  ·  Decoded payload {Ink.Size(plan.Payload)}\n\nQueue the current game update and selected DLC in one patch?"))
            { Say("DLC patch canceled."); return; }
            var output = Path.Combine(store.Output, $"{source.Stem}-{target.Build}-{source.App}-DLC-{Guid.NewGuid():N}.jpatch");
            store.Queue.Add(new(source, target, output) { Snapshot = title.Snapshot });
            title.Target = target;
            title.Download = null;
            title.Output = null;
            title.Status = "DLC queued";
            Say($"Queued game + {total} DLC · {skipped.Length} skipped. Click Start.", Ink.Green);
        });
    }

    async void DownloadGame()
    {
        if (!Connected()) return;
        using var dialog = new DownloadDialog();
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        await Work("Resolving Windows game files", async token =>
        {
            uint[] selected = [];
            if (dialog.Addons)
            {
                var (preview, _) = await steam!.SelectInstall(dialog.App, dialog.Language, [], token);
                var choices = await steam.DlcChoices(preview, token, clean: true);
                if (choices.Length != 0)
                {
                    using var picker = new DlcDialog(preview, choices, clean: true);
                    if (picker.ShowDialog(this) != DialogResult.OK) { Say("Download canceled."); return; }
                    selected = picker.Selected;
                }
                else if (!Confirm("Steam lists no DLC. Continue with the base game?")) return;
            }
            var (game, layout) = await Task.Run(() => steam!.SelectInstall(dialog.App, dialog.Language, selected, token), token);
            var bundle = Path.Combine(store.Output, $"{game.Stem}-{game.App}");
            var folder = Path.Combine(bundle, "steamapps", "common", layout.Folder);
            if (!dialog.AcfOnly)
            {
                layout.CheckDestination(folder, game.App);
                if (store.Queue.Any(j => j.Output.Equals(folder, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("That output is already queued. Choose another output folder.");
            }
            Plan plan;
            try { plan = await Resolve(game, game, token, true, layout: layout); }
            catch (EditionChoice choice)
            {
                token.ThrowIfCancellationRequested();
                using var picker = new EditionDialog(choice);
                if (picker.ShowDialog(this) != DialogResult.OK) { Say("Download canceled."); return; }
                (plan, layout) = choice.Choices[picker.Selection];
                game = plan.From;
            }
            token.ThrowIfCancellationRequested();
            var bytes = FullInstall.Downloads(plan);
            var rows = bytes.Select(pair =>
                $"{pair.Key}   ·   {(game.Dlc!.TryGetValue(pair.Key, out var owner) ? $"DLC {owner}" : "Game")}   ·   {Ink.Size(pair.Value)}   ·   {Ink.Size(plan.To.DepotSizes![pair.Key])}   ·   {game.Depots[pair.Key]}").ToList();
            foreach (var (id, provider) in game.Shared ?? [])
                rows.Add($"{id}   ·   Shared prerequisite from app {provider} (reference only)");
            if (layout.Alternative is { } alternative) rows.Add($"Other licensed edition · {alternative} (excluded by choice)");
            if (layout.Excluded.Length > 0) rows.Add("Excluded by account access · " + string.Join(", ", layout.Excluded));
            string action = dialog.AcfOnly ? "Export a pending ACF only? No game files will be downloaded." :
                "Queue game files and create an installed ACF after verification?";
            var output = dialog.AcfOnly ? bundle + "-pending" : bundle;
            using var review = new InstallReview(game, plan, rows, action, output);
            if (review.ShowDialog(this) != DialogResult.OK) { Say("Download canceled."); return; }
            if (dialog.AcfOnly)
            {
                var file = layout.Write(plan, output);
                Say("Pending ACF saved · " + file, Ink.Green);
                return;
            }
            store.Queue.Add(new(game, game, folder) { Full = true, Layout = layout });
            Say("Full game queued. Click Start to download.", Ink.Green);
        });
    }

    void Manual()
    {
        if (Connected() && Open("jinfo") is { } p) Check(false, p);
    }

    Task<Plan> Resolve(Game source, Game target, CancellationToken token, bool full = false, ClientFiles? snapshot = null, FullInstall? layout = null) =>
        Task.Run(() => steam!.Resolve(source, target, s => BeginInvoke(() => Say(source.Name + "   ·   " + s)), token, full, snapshot, layout), token);

    async void Check(bool all, string? manualPath = null)
    {
        if (!Connected()) return;
        Title[] list = all ? store.Games.ToArray() : [SelectedGame!];
        await Work("Checking Steam builds", async token =>
        {
            foreach (var t in list)
            {
                token.ThrowIfCancellationRequested();
                current.Text = t.Source.Name;
                t.Download = null;
                t.Target = null;
                t.Output = null;
                try
                {
                    var target = manualPath != null ? await Task.Run(() => Info.Import(manualPath, Steam.ImportCache)) : await steam!.Latest(t.Source, token);
                    if (target.App != t.Source.App) throw new InvalidDataException("Target AppID does not match.");
                    t.Target = target;
                    if (t.Source.Matches(target)) { t.Status = "Current"; t.Download = 0; }
                    else
                    {
                        var plan = await Resolve(t.Source, target, token);
                        t.Download = plan.Download;
                        t.Status = NearFull(plan) ? "Near-full download" : "Ready";
                    }
                    Say($"{t.Source.Name}   ·   {t.Status}   ·   {Ink.Size(t.Download.Value)} download", Ink.Green);
                }
                catch (Exception ex)
                {
                    t.Status = Error(ex);
                    Fail(ex);
                }
                Render();
            }
        });
    }

    static bool NearFull(Plan p) => p.Total > 0 && p.Payload >= p.Total * 0.8;

    void Add(bool now)
    {
        var t = SelectedGame!;
        if (now && !Connected()) return;
        Directory.CreateDirectory(store.Output);
        var path = Path.Combine(store.Output, $"{t.Source.Stem}-{t.Target!.Build}-{t.Source.App}.jpatch");
        if (store.Queue.Any(j => j.Output == path) || File.Exists(path)) { Say("That output already exists or is queued.", Ink.Amber); return; }
        store.Queue.Add(new(t.Source, t.Target, path));
        store.Save();
        Render();
        Say("Queued " + t.Source.Name);
        if (now) Start(null);
    }

    void MoveJob(int delta)
    {
        var j = SelectedJob!;
        int index = store.Queue.IndexOf(j);
        store.Queue.RemoveAt(index);
        store.Queue.Insert(index + delta, j);
        store.Save(); Render();
    }

    void RemoveJob()
    {
        var j = SelectedJob!;
        if (!Confirm(j.Full ? "Remove job? Any partial game folder is retained for reuse." : "Remove this job and delete its partial patch?")) return;
        if (!j.Full) File.Delete(j.Output + ".partial");
        store.Queue.Remove(j);
        store.Save(); Render();
    }

    void Stop(bool cancel)
    {
        if (active != null && cancel && !Confirm(active.Full ? "Cancel the job? Completed game data stays in the partial folder." : "Cancel this job and discard its partial patch?")) return;
        cancelJob = cancel;
        running?.Cancel();
        Say("Stopping after current requests finish…", Ink.Amber);
    }

    async void Start(Job? first)
    {
        if (!Connected()) return;
        cancelJob = false;
        await Work("Starting queue", async token =>
        {
            while (!token.IsCancellationRequested && (first ?? store.Queue.FirstOrDefault(q => q.State == "Queued")) is { } j)
            {
                first = null;
                active = j;
                current.Text = j.Source.Name;
                j.State = "Active"; j.Error = null;
                store.Save(); Render();
                ResetBar();
                try
                {
                    var apps = j.Full ? j.Layout?.CheckDestination(j.Output, j.Target.App) : null;
                    if (j.Repair != null)
                    {
                        var live = await steam!.Latest(j.Target, token);
                        token.ThrowIfCancellationRequested();
                        Catalog.CheckPinned(j.Target, live);
                        if (j.Target.Build != live.Build && !Confirm($"Steam now lists build {live.Build}. Repair the older target {j.Target.Build} anyway?"))
                        { j.State = "Paused"; Say("Paused. Export Latest build checks and scan again."); break; }
                    }
                    var plan = j.Repair == null ? await Resolve(j.Source, j.Target, token, j.Full, j.Snapshot, j.Layout) :
                        await Resolve(j.Target, j.Target, token, true);
                    if (j.Repair != null)
                    {
                        var full = plan;
                        plan = await Task.Run(() => j.Repair.Build(full), token);
                        token.ThrowIfCancellationRequested();
                        if (!Confirm($"{j.Target.Name}  ·  Repair build {j.Target.Build}\n{j.Repair.Files.Length} files  ·  {plan.Missing.Length} unique chunks\nDownload {Ink.Size(plan.Download)}  ·  Decoded payload {Ink.Size(plan.Payload)}\n\nGenerate this repair patch?"))
                        {
                            j.State = "Paused";
                            Say("Repair paused. Select the job and click Resume to review it again.");
                            break;
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    if (!j.Full && j.Repair == null && NearFull(plan) && !Confirm($"{j.Source.Name} needs a near-full download ({Ink.Size(plan.Download)}). Continue?"))
                    { j.State = "Paused"; Say("Job paused."); break; }
                    var report = Reporter();
                    Directory.CreateDirectory(Path.GetDirectoryName(j.Output)!);
                    if (j.Full)
                    {
                        var verified = await Task.Run(() => CleanDownload.Run(plan, j.Output, store.Parallel, steam!.Download, report, token));
                        store.Queue.Remove(j);
                        if (j.Layout != null)
                        {
                            try
                            {
                                j.Layout.Write(plan, apps!, verified);
                            }
                            catch (Exception ex)
                            {
                                store.Save();
                                Say("Game files verified. Could not save ACF · " + Error(ex), Ink.Amber);
                                continue;
                            }
                        }
                        Record("Full download finalized");
                        Say($"Downloaded {j.Target.Name} to {j.Output}  ·  {Ink.Size(plan.Total)}", Ink.Green);
                        store.Save();
                        continue;
                    }
                    await Task.Run(() => Package.Write(plan, j.Output, store.Parallel, steam!.Download, report, token));
                    store.Queue.Remove(j);
                    Record("Patch finalized");
                    var t = store.Games.Find(t => t.Source.Matches(j.Source));
                    if (t != null && j.Repair == null) { t.Output = j.Output; t.Status = "Generated"; }
                    Say($"Created {Path.GetFileName(j.Output)}   ·   {Ink.Size(new FileInfo(j.Output).Length)}", Ink.Green);
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested)
                    {
                        j.State = "Paused";
                        if (cancelJob) { if (!j.Full) File.Delete(j.Output + ".partial"); store.Queue.Remove(j); }
                        Say(cancelJob ? "Job canceled." : "Paused. Completed chunks are retained.", Ink.Amber);
                        break;
                    }
                    Record("Job failed: " + ex.GetType().Name);
                    j.State = "Failed"; j.Error = Error(ex); Fail(ex);
                }
                store.Save();
            }
        });
    }
}
