using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SteamDelta;

// Short-lived, bound to the exact ACF seen during a successful apply or full
// checklist scan. The Client never persists this eligibility between sessions.
public sealed class SteamSync
{
    readonly Installation local;
    readonly Plan plan;
    readonly byte[] digest;
    readonly DateTime finished;
    public Game Target => plan.To;

    SteamSync(Installation local, Plan plan)
    {
        this.local = local;
        this.plan = plan;
        Safe.NoLinks(local.Acf);
        digest = SHA256.HashData(File.ReadAllBytes(local.Acf));
        finished = DateTime.UtcNow;
    }

    public static SteamSync? AfterSuccess(Installation local, Package package)
    {
        var plan = package.Plan;
        if (plan.To.Partial || plan.To.DepotSizes == null || (!package.CanApply && !(package.Checklist && package.Version == 3)))
            return null;
        if (!package.Checklist && !local.Game.Matches(plan.From)) return null;
        if (local.PendingDlc.Any(app => plan.To.Dlc?.ContainsValue(app) != true)) return null;
        return new SteamSync(local, plan);
    }

    public Rediscovery Review()
    {
        Safe.NoLinks(local.Acf);
        Safe.NoLinks(local.Folder);
        if (!Directory.Exists(local.Folder) || new FileInfo(local.Acf).Length > 4_000_000 ||
            !SHA256.HashData(File.ReadAllBytes(local.Acf)).AsSpan().SequenceEqual(digest))
            throw new IOException("Steam records changed. Use a fresh Latest build checklist.");
        var current = Installation.Find(local.Folder, Target.App);
        if (!current.Game.Matches(local.Game) || Target.Build < current.Game.Build ||
            current.PendingBuild > Target.Build || current.Game.Language != Target.Language ||
            current.Game.Branch != Target.Branch || !current.Game.CanUpdateTo(Target))
            throw new InvalidDataException("A newer or incompatible Steam record exists. Get current checks from Server.");
        if (current.Game.ConflictsAtSameBuild(Target))
            throw new InvalidDataException("Conflicting installed manifests for the same build. Use rediscovery.");
        var sizes = Target.DepotSizes!;
        if (!sizes.Keys.ToHashSet().SetEquals(Target.Depots.Keys) || sizes.Values.Any(n => n < 0) ||
            plan.Total <= 0 || sizes.Values.Sum() != plan.Total)
            throw new InvalidDataException("Incomplete or overlapping depot sizes. Use rediscovery.");
        // No second pass over game data. Apply already verified rebuilt files.
        foreach (var f in plan.Files)
        {
            var path = Path.GetFullPath(f.Path, local.Folder);
            Safe.NoLinks(path);
            var file = new FileInfo(path);
            if (f.After < 0 ? file.Exists : !file.Exists || file.Length != f.After || file.LastWriteTimeUtc > finished)
                throw new IOException($"Files changed. Check the game again before syncing: {f.Path}");
        }
        var original = File.ReadAllText(local.Acf, new UTF8Encoding(false, true));
        var replacement = Update(original, current.Game, Target, plan.Total);
        return Rediscovery.ForSync(current, Target, replacement, digest);
    }

    static byte[] Update(string text, Game source, Game target, long total)
    {
        var root = Vdf.Parse(text, strict: true);
        if (root.Nodes.Count != 1 || root.Values.Count != 0 || !root.Nodes.TryGetValue("AppState", out var state) ||
            !state.Nodes.TryGetValue("InstalledDepots", out var depots) || depots.Values.Count != 0 ||
            depots.Nodes.Count != source.Depots.Count || state.Value("appid") != target.App.ToString() ||
            state.Value("buildid") != source.Build.ToString() ||
            !uint.TryParse(state.Value("StateFlags"), out var flags) || (flags & 4) == 0 || (flags & 0x900) != 0)
            throw new InvalidDataException("Expected a fully installed Steam game with ordinary depot records.");
        static void Set(Vdf node, string key, long value)
        {
            if (node.Nodes.ContainsKey(key)) throw new InvalidDataException("Invalid Steam field type.");
            node.Values[key] = value.ToString(CultureInfo.InvariantCulture);
        }
        foreach (var (id, gid) in target.Depots)
        {
            Vdf depot;
            if (source.Depots.TryGetValue(id, out var previous))
            {
                if (!depots.Nodes.TryGetValue(id.ToString(), out var existing) || existing.Value("manifest") != previous.ToString())
                    throw new InvalidDataException("Steam depot changed during sync.");
                depot = existing;
            }
            else
            {
                depot = new Vdf();
                Set(depot, "dlcappid", target.Dlc![id]);
                depots.Nodes.Add(id.ToString(), depot);
            }
            depot.Values["manifest"] = gid.ToString(CultureInfo.InvariantCulture);
            Set(depot, "size", target.DepotSizes![id]);
        }
        state.Values["buildid"] = target.Build.ToString(CultureInfo.InvariantCulture);
        Set(state, "StateFlags", 4);
        Set(state, "SizeOnDisk", total);
        Set(state, "LastUpdated", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        foreach (var key in new[] { "TargetBuildID", "StagingSize", "BytesToDownload", "BytesDownloaded",
            "BytesToStage", "BytesStaged", "UpdateResult", "ScheduledAutoUpdate" })
            Set(state, key, 0);
        foreach (var key in new[] { "DownloadType", "FullValidateBeforeNextUpdate", "FullValidateAfterNextUpdate" })
            state.Values.Remove(key);
        state.Nodes.Remove("StagedDepots");

        var output = new StringBuilder();
        static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        void Write(Vdf node, string indent)
        {
            foreach (var (key, value) in node.Values)
                output.Append(indent).Append(Quote(key)).Append("\t\t").AppendLine(Quote(value));
            foreach (var (key, child) in node.Nodes)
            {
                output.Append(indent).AppendLine(Quote(key)).Append(indent).AppendLine("{");
                Write(child, indent + "\t");
                output.Append(indent).AppendLine("}");
            }
        }
        Write(root, "");
        string result = output.ToString();
        static bool Equal(Vdf a, Vdf b) => a.Values.Count == b.Values.Count && a.Nodes.Count == b.Nodes.Count &&
            a.Values.All(v => b.Values.GetValueOrDefault(v.Key) == v.Value) &&
            a.Nodes.All(n => b.Nodes.TryGetValue(n.Key, out var other) && Equal(n.Value, other));
        if (!Equal(root, Vdf.Parse(result, strict: true)) || Encoding.UTF8.GetByteCount(result) > 4_000_000)
            throw new InvalidDataException("Could not preserve the original Steam settings.");
        return Encoding.UTF8.GetBytes(result);
    }
}
