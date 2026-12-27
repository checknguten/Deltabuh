namespace SteamDelta;

sealed class ClientWindow : Window
{
    readonly Tile apply, export, package, folder, acf, go, verify, activity, recovery, sync;
    SteamSync? eligible;
    readonly Label first, second, identity, detail, note;
    readonly CheckBox cache;
    string? path, root;
    Installation? selected;
    Plan? plan;
    long size;
    bool exporting, applying, checking, checkOnly, completed;
    static readonly string marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SteamDelta", "installation.pending");

    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        using var instance = new Mutex(true, @"Local\SteamDelta.Client", out bool first);
        if (!first) { MessageBox.Show("SteamDelta Client is already running."); return; }
        Application.Run(new ClientWindow());
    }

    ClientWindow() : base("Client", 630, 450)
    {
        var offline = Caption("OFFLINE", Small, Ink.Green);
        offline.TextAlign = ContentAlignment.MiddleRight;
        Place(offline, (w, _) => new(w - 114, 14, 92, 34));
        recovery = Place(Button("Steam recovery", "rotate-ccw", "Prepare rediscovery or restore held Steam records", RecoveryOptions),
            (w, _) => new(w - 300, 14, 176, 34));
        apply = Place(Button("Apply patch", "package-open", "Install a .jpatch", () => Mode(false)), (w, _) => new(20, 62, (w - 48) / 2, 38));
        export = Place(Button("Export game info", "file-output", "Create a .jinfo", () => Mode(true)), (w, _) => new(w / 2 + 4, 62, (w - 48) / 2, 38));
        first = Place(Caption("Patch file", Small, Ink.Dim), (w, _) => new(21, 111, w - 42, 24));
        package = Place(Button("", "file-box", "Select a .jpatch or .jcheck", SelectPackage), (w, _) => new(20, 138, w - 40, 39));
        second = Place(Caption("", Small, Ink.Dim), (w, _) => new(21, 186, w - 42, 24));
        folder = Place(Button("", "folder-open", "Select the installed game directory", () =>
        {
            if (Folder("Choose the installed game under steamapps\\common") is { } p) Choose(p);
        }), (w, _) => new(20, exporting ? 138 : 213, exporting ? w - 179 : w - 40, 39));
        package.Field = folder.Field = true;
        package.Font = folder.Font = Font;
        acf = Place(Button("Pick ACF", "file-search", "Select appmanifest_<AppID>.acf", () => { if (Open("acf") is { } p) Choose(p); }), (w, _) => new(w - 150, 138, 130, 39));
        identity = Place(Caption("", Bold), (w, _) => new(21, exporting ? 198 : 263, w - 42, 26));
        detail = Place(Caption("", Small, Ink.Dim), (w, _) => new(21, exporting ? 225 : 290, w - 42, 25));
        cache = Place(new CheckBox
        {
            Text = "Include matching cached Steam manifests when available",
            Checked = true,
            ForeColor = Ink.Paper,
            BackColor = Ink.Canvas
        }, (w, _) => new(22, 270, w - 44, 32));
        note = Place(Caption("", Small, Ink.Dim), (w, h) => new(21, h - 105, w - (exporting ? 424 : checkOnly ? 240 : 398), 40));
        go = Place(Button("", "package-check", "Run selected operation", Run, true), (w, h) => new(w - 210, h - 105, 190, 40));
        sync = Place(Button("Sync Steam", "refresh-cw", "Optionally update Steam's local appmanifest", SyncSteam, true),
            (w, h) => new(w - 210, h - 105, 190, 40));
        verify = Place(Button("Check files", "shield-check", "Read-only comparison with Steam target hashes", VerifyFiles),
            (w, h) => new(w - 366, h - 105, 146, 40));
        activity = Place(Button("Steam activity", "layers", "View Steam download counters and staged filenames", Activity),
            (w, h) => new(w - 388, h - 105, 168, 40));
        AllowDrop = true;
        DragEnter += (_, e) =>
        {
            if (!Busy && e.Data?.GetData(DataFormats.FileDrop) is string[] a && a.Length == 1 &&
            (a[0].EndsWith(".jpatch", StringComparison.OrdinalIgnoreCase) || a[0].EndsWith(".jcheck", StringComparison.OrdinalIgnoreCase))) e.Effect = DragDropEffects.Copy;
        };
        DragDrop += (_, e) => { if (!Busy && e.Data?.GetData(DataFormats.FileDrop) is string[] a) { Mode(false); LoadPatch(a[0]); } };
        Mode(false);
        if (File.Exists(marker))
            Say("An installation was interrupted. Check the game and repair it manually in Steam.", Ink.Amber);
    }

    void SelectPackage()
    {
        using var pick = new OpenFileDialog { Filter = "Patches and file checks|*.jpatch;*.jcheck" };
        if (pick.ShowDialog(this) == DialogResult.OK) LoadPatch(pick.FileName);
    }

    void Mode(bool info)
    {
        exporting = info;
        export.Selected = acf.Visible = cache.Visible = info;
        apply.Selected = package.Visible = second.Visible = !info;
        first.Text = info ? "Installed game or appmanifest" : "Patch or check file";
        apply.Invalidate();
        export.Invalidate();
        second.Text = "Destination game folder";
        note.Text = info ? "DLC file sizes and hashed names." : "Close Steam and the game first.";
        Say(info ? "Select the game directory or its installed appmanifest." : "Choose a trusted patch or drop it here.");
        ResetBar();
        RefreshView();
        PerformLayout();
    }

    void RefreshView()
    {
        apply.Enabled = export.Enabled = package.Enabled = folder.Enabled = acf.Enabled = cache.Enabled = !Busy;
        recovery.Enabled = !Busy;
        sync.Visible = !exporting && !Busy && eligible != null;
        go.Visible = !sync.Visible;
        activity.Visible = exporting;
        activity.Enabled = !Busy && selected != null;
        verify.Visible = !exporting && !checkOnly && !Busy;
        verify.Enabled = root != null && plan != null;
        PerformLayout();
        go.Text = Busy ? "Stop" : exporting ? "Export .jinfo" : checkOnly ? "Check files" : "Apply patch";
        go.Glyph = Busy ? "x" : exporting ? "file-output" : "package-check";
        go.Enabled = Busy ? applying || checking : (exporting ? selected != null : !completed && plan != null && root != null);
        package.Text = path == null ? "Choose or drop a .jpatch or .jcheck" : Path.GetFileName(path);
        folder.Text = (exporting ? selected?.Folder : root) ?? "Choose game folder";
        identity.Text = detail.Text = "";
        if (exporting && selected == null)
        {
            identity.Text = "No game selected";
            detail.Text = "Choose the game under steamapps\\common or its appmanifest file.";
        }
        if (exporting && selected?.Game is { } game)
        {
            identity.Text = game.Label;
            if (selected.PendingBuild != 0) identity.Text += $"   ·   Pending {selected.PendingBuild}";
            detail.Text = $"Windows   ·   {game.Branch}   ·   {game.Language}   ·   {game.Shared?.Count ?? 0} shared depots   ·   {game.Dlc?.Values.Distinct().Count() ?? 0} installed DLC";
        }
        else if (!exporting && plan != null)
        {
            identity.Text = checkOnly ? $"{plan.To.Name}   ·   Check build {plan.To.Build}" : $"{plan.From.Name}   ·   Build {plan.From.Build}  →  {plan.To.Build}";
            if (plan.To.Partial) identity.Text += $"   ·   {plan.To.SkippedDlc!.Length} DLC skipped";
            else if (plan.To.Depots.Count > plan.From.Depots.Count)
                identity.Text += $"   ·   +{plan.To.Depots.Count - plan.From.Depots.Count} DLC depot(s)";
            detail.Text = eligible != null ? "Sync Steam is optional   ·   Review changes before saving" :
                checkOnly ? "Read-only comparison   ·   No changes will be made" : $"Patch  {Ink.Size(size)}     ·     Extra space  {Ink.Size(plan.Peak)}";
            if (!checkOnly && root != null)
            {
                try { detail.Text += $"     ·     Available  {Ink.Size(Safe.Free(root))}"; }
                catch (IOException) { Say("Destination drive unavailable.", Ink.Red); go.Enabled = false; }
            }
        }
    }

    async void LoadPatch(string p)
    {
        path = null;
        plan = null;
        eligible = null;
        checkOnly = completed = false;
        await Work("Reading patch index", () =>
        {
            using var pkg = new Package(p);
            if (pkg.Version == 1) throw new InvalidDataException("Legacy patch. Use Export checks on Server to diagnose it, or create a new patch.");
            checkOnly = pkg.Checklist;
            size = pkg.Size;
            plan = pkg.Plan;
            path = p;
        }, "Index loaded. Only use files from a trusted source.");
    }

    async void Choose(string p)
    {
        if (!exporting) { eligible = null; completed = false; root = p; RefreshView(); return; }
        selected = null;
        await Work("Reading installed metadata", () => selected = Installation.Find(p), "Installed metadata loaded.");
    }

    async void Activity()
    {
        if (selected == null || Busy) return;
        SteamActivity? snapshot = null;
        await Work("Reading local Steam activity", () => snapshot = SteamActivity.Read(selected, running!.Token), "Read local Steam activity.");
        if (snapshot == null) return;
        static string Size(long? n) => n.HasValue ? Ink.Size(n.Value) : "unknown";
        string pending = snapshot.Pending == 0 ? "unknown" : snapshot.Pending.ToString();
        var lines = new List<string> { $"Stage progress    {Size(snapshot.Staged)} / {Size(snapshot.StageTotal)}",
            "Staged depot IDs    "+(snapshot.Depots.Length==0?"none recorded":string.Join(", ",snapshot.Depots)),
            "", $"Files in steamapps/downloading/{selected.Game.App}    ({snapshot.Paths.Count})" };
        lines.AddRange(snapshot.Paths);
        using var report = new ReportWindow($"{selected.Game.Name}   ·   Installed {selected.Game.Build}   ·   Pending {pending}",
            $"Steam download counters    {Size(snapshot.Downloaded)} / {Size(snapshot.DownloadTotal)}",
            lines, "Staged files can be incomplete or preallocated. Use a .jcheck to identify repairs.");
        report.ShowDialog(this);
    }

    void RecoveryOptions()
    {
        var menu = new ContextMenuStrip { ShowImageMargin = false, Font = Font };
        menu.Items.Add("Prepare rediscovery…", null, (_, _) => Recover(false));
        menu.Items.Add("Restore held records…", null, (_, _) => Recover(true));
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(recovery, new Point(0, recovery.Height));
    }

    static void RequireSteamClosed()
    {
        var processes = System.Diagnostics.Process.GetProcessesByName("steam");
        foreach (var process in processes) process.Dispose();
        if (processes.Length != 0) throw new IOException("Exit Steam completely, then try again.");
    }

    async void Recover(bool restore)
    {
        if (Busy) return;
        if (!restore && (exporting || !checkOnly || root == null || path == null || plan == null))
        {
            Say("Under Apply patch, select the Latest build .jcheck and game folder first.", Ink.Amber);
            return;
        }
        if (!restore && File.Exists(marker))
        {
            Say("An installation was interrupted. Resolve it before Steam recovery.", Ink.Amber);
            return;
        }
        string? hold = restore ? Folder("Choose the original SteamDelta-hold or SteamDelta-sync folder inside steamapps") : null;
        if (restore && hold == null) return;
        if (!restore && !Confirm("Use only a recent Server → Latest build checklist. Close Steam and the game.\n\nCheck the entire game before preparing rediscovery? You will review the move separately."))
            return;
        Rediscovery? review = null;
        var report = Reporter();
        checking = !restore;
        await Work(restore ? "Checking held records" : "Verifying the complete checklist", () =>
        {
            RequireSteamClosed();
            if (restore) { review = Rediscovery.ReviewRestore(hold!); return; }
            using var pkg = new Package(path!);
            if (!pkg.Plan.To.Matches(plan!.To)) throw new IOException("Checklist changed. Select it again.");
            review = Rediscovery.Review(pkg, root!, report, running!.Token);
        }, "Ready for review. No changes made.");
        checking = false;
        if (review == null) return;
        var title = $"{review.Game.Name}  ·  AppID {review.Game.App}\n{review.Folder}\n\n";
        string where = $"\n\nHold folder\n{review.Hold}";
        string question = restore
            ? "Move the original Steam records back? This brings back the old update state. New records will never be overwritten."
            : $"The checklist passed. Steam records build {review.Game.Build}.\n{review.Warning}\n" +
              "Move this game's appmanifest, partial download and matching patch state aside? Game files stay in place.\n\n" +
              "Steam will normally show Install. Select the SAME library. Steam may require full free space and download additional data.";
        if (review.Sync) question = "Undo Sync Steam? Restore the original appmanifest and held transfer. This brings back the old update state.";
        if (!Confirm(title + question + where + $"\n\nContinue with {review.Count} held item(s){(review.Sync ? " and the ACF" : "")}?")) return;
        bool moved = false;
        eligible = null;
        await Work("Moving Steam records", () =>
        {
            review.Execute(RequireSteamClosed);
            moved = true;
        }, restore ? "Original Steam records restored." : "Prepared for discovery. Use Install in the same Steam library.");
        if (!moved) return;
        selected = null;
        root = null;
        RefreshView();
        if (!restore)
        {
            string library = Path.GetFullPath(Path.Combine(review.Folder, "..", "..", ".."));
            MessageBox.Show(this, $"Open Steam. Choose Install for {review.Game.Name} in this library\n{library}\n\n" +
                "Let Steam discover the existing files. Do not uninstall. If a large network transfer starts, pause it.\n\n" +
                "To undo before Steam creates new records, exit Steam and choose Steam recovery → Restore held records." + where,
                "Ready for Steam discovery", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    async void SyncSteam()
    {
        if (Busy || eligible is not { } ticket) return;
        Rediscovery? review = null;
        await Work("Checking Steam records", () =>
        {
            RequireSteamClosed();
            if (File.Exists(marker)) throw new IOException("Resolve the interrupted installation first.");
            review = ticket.Review();
        }, "Ready for review. No records changed.");
        if (review == null) return;
        string warning = review.Warning == null ? "" : $"\n{review.Warning}\nProceed only if the selected build is current.\n";
        if (!Confirm($"{review.Game.Name}  ·  AppID {review.Game.App}\nBuild {review.Game.Build} → {ticket.Target.Build}  ·  {ticket.Target.Depots.Count} depots\n{review.Folder}\n{warning}\n" +
            "Update Steam’s local appmanifest and clear this game's pending transfer? Keep Steam and the game closed. Steam may still request data.\n\n" +
            $"The original ACF and any matching partial download will be kept here\n{review.Hold}\n\nSync Steam now?")) return;
        bool done = false;
        await Work("Updating local Steam records", () =>
        {
            review.Execute(RequireSteamClosed);
            done = true;
        }, $"Synced build {ticket.Target.Build}. Open Steam normally.");
        if (!done) return;
        eligible = null;
        selected = null;
        RefreshView();
        MessageBox.Show(this, $"Steam records updated. Open Steam normally.\n\nIf needed, Steam recovery → Restore held records can undo this before Steam changes these records.\n\n{review.Hold}",
            "Steam sync complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    async void VerifyFiles()
    {
        if (Busy || path == null || root == null || plan == null) return;
        var report = Reporter();
        checking = true;
        Installation? local = null;
        ScanResult? result = null;
        bool layout = false;
        var previous = eligible;
        eligible = null;
        await Work("Checking installed files", () =>
        {
            using var pkg = new Package(path);
            if (!pkg.Plan.To.Matches(plan.To)) throw new IOException("Target changed. Select the file again.");
            var installed = Installation.Find(root, pkg.Plan.To.App);
            local = installed;
            layout = pkg.Version == 3;
            result = Repair.Scan(pkg, root, installed.Game, report, running!.Token);
            if (result.Problems.Count == 0)
            {
                if (!pkg.Checklist) eligible = previous;
                else if (!installed.Game.Matches(pkg.Plan.To)) eligible = SteamSync.AfterSuccess(installed, pkg);
            }
        }, "Scan complete.");
        checking = false;
        if (result == null) return;
        var pending = local!.PendingBuild;
        var warning = local.TargetWarning(plan.To);
        string target = $"{plan.To.Name}   ·   Checked {plan.To.Build}" + (pending != 0 ? $"   ·   Steam pending {pending}" : "");
        if (result.Problems.Count == 0)
        {
            if (plan.To.Partial)
                Say($"Selected files match. {plan.To.SkippedDlc!.Length} DLC skipped. Steam may still update them.", Ink.Amber);
            else if (warning != null)
                Say($"Checklist matches. {warning}", Ink.Amber);
            else if (eligible != null)
                Say($"Files match {plan.To.Build}. Sync Steam is optional. Keep Steam closed.", Ink.Green);
            else if (!local.Game.Matches(plan.To) || pending != 0)
                Say($"List {plan.To.Build} matches. Steam records {local.Game.Build}. Check Server → Latest build.", Ink.Amber);
            else
                Say($"Files match the selected list for build {plan.To.Build}.", Ink.Green);
            return;
        }
        string summary = $"{result.Missing} missing    ·    {result.Changed} changed    ·    {result.Problems.Count - result.Missing - result.Changed} other";
        Say(summary, Ink.Amber);
        string note = warning ?? (
            result.Request != null ? layout ? "Export the repair request to download only needed chunks." :
            "Old checklist. Whole damaged files requested. Export new checks for chunk repair." :
            checkOnly ? "Check access, branch, language and installed depots before repair." :
            "Scan with a .jcheck from Server → Export checks to create a repair request.");
        using var window = new ReportWindow(target, summary, result.Problems, note, result.Request, warning != null);
        window.ShowDialog(this);
    }

    async void Run()
    {
        if (Busy)
        {
            if (checking || Confirm("Stop now? An interrupted installation may require manual Steam repair.")) running?.Cancel();
            return;
        }
        if (exporting)
        {
            using var save = new SaveFileDialog { Filter = "Game information|*.jinfo", FileName = selected!.Game.Stem + ".jinfo" };
            bool include = cache.Checked;
            if (save.ShowDialog(this) == DialogResult.OK)
            {
                bool? scanned = null;
                await Work("Reading installed DLC and file sizes", () =>
                {
                    var current = Installation.Find(selected.Acf);
                    if (current.Game.App != selected.Game.App || current.Folder != selected.Folder)
                        throw new IOException("Steam installation changed. Select the game again.");
                    selected = current;
                    scanned = current.Export(save.FileName, include);
                }, "Game information exported.");
                if (scanned == true) Say("Exported game info with file sizes and hashed filenames.", Ink.Green);
                else if (scanned == false && selected.Game.Dlc is { Count: > 0 })
                    Say("Exported DLC records only. File list unavailable. Use Export checks on Server.", Ink.Amber);
            }
            return;
        }
        if (checkOnly) { VerifyFiles(); return; }
        string extra = plan == null ? "" : string.Join(", ", plan.To.Depots.Keys.Except(plan.From.Depots.Keys)
            .Select(id => plan.To.Dlc![id]).Distinct());
        string partial = plan?.To.Partial == true
            ? $"Skipping installed DLC AppID(s) {string.Join(", ", plan.To.SkippedDlc!)}. Sync Steam will be unavailable.\n\n" : "";
        if (!Confirm(partial + (extra.Length > 0 ? $"This patch adds DLC AppID(s) {extra}.\n\n" : "") +
            "Replace managed files without backups? Use only a trusted patch. Steam and the game must be closed.")) return;
        if (File.Exists(marker))
        {
            if (!Confirm("A previous installation did not finish. Clear the warning and proceed only after Steam has repaired the game.")) return;
            try { File.Delete(marker); } catch (Exception ex) { Fail(ex); return; }
        }
        var report = Reporter();
        await Work("Checking files and space", () =>
        {
            using var pkg = new Package(path!);
            if (!pkg.Plan.From.Matches(plan!.From) || !pkg.Plan.To.Matches(plan.To) || size != pkg.Size)
                throw new IOException("Patch changed. Select it again.");
            var installed = Installation.Find(root!, pkg.Plan.From.App);
            if (installed.TargetWarning(pkg.Plan.To) is { } warning &&
                !Invoke(() => Confirm($"{warning}\nApply this exact patch anyway?")))
                throw new OperationCanceledException();
            Apply.Run(pkg, root!, installed.Game, report, running!.Token, () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                using var pending = new FileStream(marker, FileMode.CreateNew, FileAccess.Write);
                pending.Write(BitConverter.GetBytes(installed.Game.App));
                BeginInvoke(() => Say("Reconstructing game files…"));
            });
            File.Delete(marker);
            completed = true;
            eligible = SteamSync.AfterSuccess(installed, pkg);
        }, "Applied. The rebuilt files matched their Steam hashes.", true);
        if (completed && eligible != null)
            Say("Applied. Optional Sync Steam updates the local ACF. Keep Steam closed until then.", Ink.Green);
        else if (completed && plan!.To.Partial)
            Say("Applied selected files. DLC skipped. Steam may still require an update.", Ink.Amber);
        else if (completed) MessageBox.Show(this,
            "The rebuilt files matched Steam’s target hashes. Steam still records the original build.\n\nBefore clicking Download or Resume, open Library → Properties → Installed Files → Verify integrity of game files. Steam may still need data.",
            "Patch applied", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    async Task Work(string stage, Action work, string success, bool installing = false)
    {
        Record(stage);
        running = new();
        applying = installing;
        ResetBar();
        RefreshView();
        Say(stage + "…");
        try
        {
            await Task.Run(work);
            Record("Completed");
            Say(success, Ink.Green);
        }
        catch (Exception e)
        {
            Record("Failed: " + e.GetType().Name);
            Say((installing && File.Exists(marker) ? "May be partially updated. Repair in Steam if needed. " : "") + Error(e), Ink.Red);
        }
        finally
        {
            running.Dispose();
            running = null;
            RefreshView();
        }
    }
}
