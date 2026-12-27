namespace SteamDelta;

// The appmanifest counters and the filesystem are snapshots. A staged path
// may be a preallocated file, and Steam can have work with no staged path.
public record SteamActivity(ulong Pending, long? Downloaded, long? DownloadTotal, long? Staged,
    long? StageTotal, string[] Depots, List<string> Paths)
{
    public static SteamActivity Read(Installation selection, CancellationToken token)
    {
        var current = Installation.Find(selection.Acf);
        if (selection.Game.App != current.Game.App) throw new IOException("Steam appmanifest changed.");
        var acf = Vdf.Parse(File.ReadAllText(current.Acf)).Child("AppState");
        long? Counter(string key) => long.TryParse(acf.Value(key), out long n) && n >= 0 ? n : null;
        var ids = acf.Child("StagedDepots").Nodes.Keys.Where(k => uint.TryParse(k, out _)).ToArray();
        var paths = new List<string>();
        var stage = Path.Combine(Path.GetDirectoryName(current.Acf)!, "downloading", current.Game.App.ToString());
        Safe.NoLinks(stage);
        if (Directory.Exists(stage))
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false,
                MaxRecursionDepth = 128
            };
            foreach (var path in Directory.EnumerateFiles(stage, "*", options))
            {
                token.ThrowIfCancellationRequested();
                if (paths.Count >= Plan.MaxFiles) throw new IOException("Too many staged entries to display.");
                paths.Add(Path.GetRelativePath(stage, path));
            }
            paths.Sort(StringComparer.OrdinalIgnoreCase);
        }
        return new(current.PendingBuild, Counter("BytesDownloaded"), Counter("BytesToDownload"),
            Counter("BytesStaged"), Counter("BytesToStage"), ids, paths);
    }
}
