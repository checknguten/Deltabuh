namespace SteamDelta;

sealed class ReportWindow : Window
{
    public ReportWindow(string title, string summary, List<string> rows, string note, Repair? repair = null, bool pendingDiffers = false)
        : base("Report", 730, 490, true)
    {
        Place(Caption(title, Bold), (w, _) => new(20, 12, w - 40, 29));
        Place(Caption(summary, Small, Ink.Dim), (w, _) => new(20, 44, w - 40, 27));
        var list = Place(new ListBox
        {
            BorderStyle = BorderStyle.None,
            ForeColor = Ink.Paper,
            BackColor = Ink.Panel,
            Font = Small,
            HorizontalScrollbar = true,
            IntegralHeight = false
        }, (w, h) => new(20, 82, w - 40, h - 202));
        list.Items.AddRange(rows.Take(3000).ToArray());
        if (rows.Count > 3000) list.Items.Add("… Save list for all results.");
        Place(Button("Save list", "file-output", "Save all entries as text", () =>
        {
            using var save = new SaveFileDialog { Filter = "Text report|*.txt", FileName = "SteamDelta-report.txt" };
            if (save.ShowDialog(this) != DialogResult.OK) return;
            File.WriteAllLines(save.FileName, new[] { title, summary, note, "" }.Concat(rows));
        }), (_, h) => new(20, h - 99, 135, 36));
        if (repair != null)
        {
            var export = Button("Export repair", "file-output", "Send this .jrepair to Server → Import", () =>
            {
                if (pendingDiffers && !Confirm($"Steam metadata differs from this checklist. Export a repair for {repair.Target.Build} anyway?")) return;
                using var save = new SaveFileDialog { Filter = "SteamDelta repair request|*.jrepair", FileName = repair.Target.Stem + ".jrepair" };
                if (save.ShowDialog(this) != DialogResult.OK) return;
                repair.Save(save.FileName);
                Say("Saved. Transfer the .jrepair to Server and choose Import.", Ink.Green);
            }, true);
            Place(export, (w, h) => new(w - 320, h - 99, 170, 36));
        }
        var close = Place(Button("Close", "", "Close report", Close), (w, h) => new(w - 140, h - 99, 120, 36));
        CancelButton = close;
        Say(note, pendingDiffers ? Ink.Amber : Ink.Dim);
    }
}
