using System.Security.Cryptography;

namespace SteamDelta;

// Shared same-library transaction for rediscovery and optional ACF sync.
// Only sync replaces a live ACF. In both modes the original is held intact.
public sealed class Rediscovery
{
    const string Prefix = "SteamDelta-hold-";
    const string SyncPrefix = "SteamDelta-sync-";
    readonly byte[]? replacement;
    public bool Sync { get; }
    readonly string apps;
    readonly string acf;
    readonly byte[] digest;
    readonly bool restoring;
    readonly Installation installation;
    readonly Game? syncTarget;
    readonly List<(string Source, string Destination, bool Directory)> moves = [];
    public string Hold { get; }
    public string Folder { get; }
    public Game Game => installation.Game;
    public string? Warning { get; }
    public int Count => moves.Count;

    Rediscovery(Installation current, string libraryApps, bool restore, Game? target, string? syncHold = null, byte[]? updated = null)
    {
        installation = current;
        apps = libraryApps;
        restoring = restore;
        if (!Path.GetFileName(apps).Equals("steamapps", StringComparison.OrdinalIgnoreCase) ||
            apps.StartsWith(@"\\") || !Directory.Exists(apps))
            throw new IOException("Choose a local Steam library.");
        Folder = Path.Combine(apps, "common", Path.GetFileName(current.Folder));
        Sync = syncHold != null || updated != null;
        replacement = updated;
        syncTarget = Sync ? target : null;
        Hold = syncHold ?? Path.Combine(apps, Sync ? $"{SyncPrefix}{Game.App}-{Guid.NewGuid():N}" : Prefix + Game.App);
        Safe.NoLinks(Folder);
        Safe.NoLinks(Hold);
        if (!Directory.Exists(Folder)) throw new IOException("Game folder missing. No records moved.");
        acf = current.Acf;
        Safe.NoLinks(acf);
        digest = SHA256.HashData(File.ReadAllBytes(acf));
        Warning = target == null ? null : current.TargetWarning(target);
        PlanMoves();
    }

    // Only a complete checklist can qualify. A repair patch may cover just one file.
    public static Rediscovery Review(Package checks, string root, Action<Meter> report, CancellationToken token)
    {
        if (!checks.Checklist || checks.Version != 3 || !Directory.Exists(root))
            throw new InvalidDataException("Choose the game folder and a recent Latest build .jcheck.");
        var target = checks.Plan.To;
        if (target.Partial) throw new InvalidDataException("Rediscovery requires a checklist with all installed DLC.");
        Safe.NoLinks(Path.GetFullPath(root));
        var current = Installation.Find(root, target.App);
        if (target.Language != current.Game.Language || target.Branch != current.Game.Branch ||
            !current.Game.Depots.Keys.ToHashSet().SetEquals(target.Depots.Keys))
            throw new InvalidDataException("Check the branch, language and installed depots first.");
        var review = new Rediscovery(current, Path.GetDirectoryName(current.Acf)!, false, target);
        Apply.VerifyTarget(checks, review.Folder, current.Game, report, token);
        return review;
    }

    internal static Rediscovery ForSync(Installation current, Game target, byte[] updated, byte[] expected)
    {
        var review = new Rediscovery(current, Path.GetDirectoryName(current.Acf)!, false, target, updated: updated);
        if (!review.digest.AsSpan().SequenceEqual(expected)) throw new IOException("Steam records changed during review.");
        return review;
    }

    public static Rediscovery ReviewRestore(string directory)
    {
        var hold = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var name = Path.GetFileName(hold);
        bool sync = name.StartsWith(SyncPrefix, StringComparison.Ordinal);
        string prefix = sync ? SyncPrefix : Prefix;
        var parts = name.Split('-');
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || parts.Length != (sync ? 4 : 3) ||
            !uint.TryParse(parts[2], out uint id) || id == 0 || parts[2] != id.ToString() ||
            (sync && !Guid.TryParseExact(parts[3], "N", out _)))
            throw new InvalidDataException("Select the original SteamDelta hold or sync folder inside steamapps.");
        var manifest = Path.Combine(hold, $"appmanifest_{id}.acf");
        Safe.NoLinks(manifest);
        if (!File.Exists(manifest)) throw new IOException("Original held appmanifest missing.");
        var current = Installation.Find(manifest);
        if (current.Game.App != id) throw new InvalidDataException("Held AppID mismatch.");
        return new Rediscovery(current, Path.GetDirectoryName(hold)!, true, null, sync ? hold : null);
    }

    void PlanMoves()
    {
        moves.Clear();
        if (!restoring && (Directory.Exists(Hold) || File.Exists(Hold)))
            throw new IOException($"Hold already exists. Keep it safe and review it first: {Hold}");
        void Add(string relative, bool folder = false)
        {
            string src = Path.Combine(restoring ? Hold : apps, relative);
            string dst = Path.Combine(restoring ? apps : Hold, relative);
            Safe.NoLinks(src);
            Safe.NoLinks(dst);
            if (File.Exists(dst) || Directory.Exists(dst))
                throw new IOException($"Existing Steam records will not be overwritten: {dst}");
            if (folder ? File.Exists(src) : Directory.Exists(src))
                throw new IOException($"Unexpected Steam entry: {src}");
            if (folder ? Directory.Exists(src) : File.Exists(src)) moves.Add((src, dst, folder));
        }
        if (!Sync)
        {
            Add($"appmanifest_{Game.App}.acf");
            if (moves.Count != 1) throw new IOException("Steam appmanifest missing.");
        }
        else if (restoring) CheckSyncRestore();
        Add(Path.Combine("downloading", Game.App.ToString()), true);
        // Include paused transfers for newly added DLC. On undo, Live has
        // just been checked against the exact post-sync ACF digest.
        var stagedGame = restoring && Sync ? Installation.Find(Live).Game : syncTarget ?? Game;
        foreach (var depot in Game.Depots.Keys.Union(stagedGame.Depots.Keys))
            Add(Path.Combine("downloading", $"state_{Game.App}_{depot}.patch"));
        if (restoring) moves.Reverse(); // Restore ACF last, after its staging data.
    }

    string Live => Path.Combine(apps, $"appmanifest_{Game.App}.acf");
    string Stamp => Path.Combine(Hold, "sync.sha256");

    void CheckSyncRestore()
    {
        Safe.NoLinks(Live);
        Safe.NoLinks(Stamp);
        if (!File.Exists(Live) || !File.Exists(Stamp) || new FileInfo(Stamp).Length != 64 ||
            new FileInfo(Live).Length > 4_000_000 ||
            !File.ReadAllBytes(Stamp).SequenceEqual(digest.Concat(SHA256.HashData(File.ReadAllBytes(Live)))))
            throw new IOException("Steam or the held record changed. Restore will not overwrite it.");
    }

    void CommitSync(Action requireSteamClosed)
    {
        if (restoring)
        {
            requireSteamClosed();
            CheckSyncRestore();
            File.Replace(acf, Live, null);
            return;
        }
        var temp = Path.Combine(Hold, "new.tmp");
        Directory.CreateDirectory(Hold);
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(replacement!);
            file.Flush(true);
        }
        using (var stamp = new FileStream(Stamp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stamp.Write(digest);
            stamp.Write(SHA256.HashData(replacement!));
            stamp.Flush(true);
        }
        requireSteamClosed();
        Safe.NoLinks(Live);
        if (!SHA256.HashData(File.ReadAllBytes(Live)).AsSpan().SequenceEqual(digest))
            throw new IOException("Steam changed the ACF. No sync performed.");
        File.Replace(temp, Live, Path.Combine(Hold, Path.GetFileName(Live)));
    }

    static void Move(string from, string to, bool directory)
    {
        Safe.NoLinks(from);
        Safe.NoLinks(to);
        if (directory) Directory.Move(from, to);
        else File.Move(from, to);
    }

    public void Execute(Action requireSteamClosed)
    {
        requireSteamClosed();
        Safe.NoLinks(acf);
        Safe.NoLinks(Folder);
        if (!Directory.Exists(Folder) || new FileInfo(acf).Length > 4_000_000 ||
            !SHA256.HashData(File.ReadAllBytes(acf)).AsSpan().SequenceEqual(digest))
            throw new IOException("Steam records changed. Review again.");
        var expected = moves.ToArray();
        PlanMoves();
        if (!expected.SequenceEqual(moves)) throw new IOException("Staging changed. Review again.");
        int moved = 0;
        try
        {
            foreach (var (source, destination, directory) in moves)
            {
                requireSteamClosed();
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Move(source, destination, directory);
                moved++;
            }
            if (Sync) CommitSync(requireSteamClosed);
        }
        catch (Exception ex)
        {
            try
            {
                while (moved > 0)
                {
                    var (src, dst, dir) = moves[--moved];
                    Move(dst, src, dir);
                }
            }
            catch (Exception undo)
            {
                throw new IOException($"Partial move. Keep Steam closed and inspect {Hold} before continuing.", new AggregateException(ex, undo));
            }
            if (!restoring) RemoveEmptyHold();
            throw;
        }
        if (restoring)
        {
            if (Sync)
            {
                try { File.Delete(Stamp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            RemoveEmptyHold();
        }
    }

    void RemoveEmptyHold()
    {
        // Never recursively delete a folder, including on an interrupted move.
        foreach (var path in new[] { Path.Combine(Hold, "downloading"), Hold })
        {
            try { Safe.NoLinks(path); Directory.Delete(path, false); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
