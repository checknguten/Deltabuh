using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SteamDelta;

public sealed record StagedBuild(ulong Build, Dictionary<uint, ulong> Depots);

public sealed record Game(string Name, uint App, ulong Build, Dictionary<uint, ulong> Depots,
    string Language = "", string Branch = "public", Dictionary<uint, uint>? Shared = null,
    Dictionary<uint, uint>? Dlc = null, string Platform = "windows")
{
    // ACF staging can still belong to the previous update after TargetBuildID changes.
    // These are hints only. Resolve the actual branch manifests before exporting checks.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StagedBuild? Staged { get; init; }

    // Supplied by Server from the exact target manifests, including for repairs.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<uint, long>? DepotSizes { get; init; }

    // A partial plan retains the original manifests for omitted installed DLC.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public uint[]? SkippedDlc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool Partial => SkippedDlc is { Length: > 0 };
    public bool Skips(uint depot) => Partial && Dlc != null && Dlc.TryGetValue(depot, out var app) && SkippedDlc!.Contains(app);

    public Game? PendingTarget()
    {
        if (Staged is not { Build: > 0, Depots: not null } || Staged.Build == Build ||
            !Depots.Keys.ToHashSet().SetEquals(Staged.Depots.Keys) || Staged.Depots.Values.Any(gid => gid == 0))
            return null;
        return this with { Build = Staged.Build, Depots = Staged.Depots, Staged = null, DepotSizes = null };
    }

    [System.Text.Json.Serialization.JsonIgnore] public string Label => $"{Name}   ·   {App}   ·   Build {Build}   ·   {Depots.Count} depots";
    [System.Text.Json.Serialization.JsonIgnore]
    public string Stem
    {
        get
        {
            var name = Regex.Replace(Name, @"[^\p{L}\d-]", "");
            return $"{name[..Math.Min(name.Length, 60)]}_{Build}";
        }
    }
    public bool Matches(Game other) => App == other.App && Build == other.Build &&
        Branch == other.Branch && (SkippedDlc ?? []).SequenceEqual(other.SkippedDlc ?? []) && Depots.Count == other.Depots.Count &&
        Depots.All(d => other.Depots.GetValueOrDefault(d.Key) == d.Value);

    // Existing depots keep their ownership. Additional depots must belong
    // to an explicitly selected DLC, never an arbitrary new base depot.
    public bool CanUpdateTo(Game target) => App == target.App &&
        target.Depots.All(d => !target.Skips(d.Key) || Depots.GetValueOrDefault(d.Key) == d.Value) &&
        Depots.Keys.All(id => target.Depots.ContainsKey(id) &&
            (Dlc?.GetValueOrDefault(id) ?? 0) == (target.Dlc?.GetValueOrDefault(id) ?? 0)) &&
        target.Depots.Keys.Except(Depots.Keys).All(id =>
            target.Dlc?.GetValueOrDefault(id) is > 0 and var owner && owner != App && Shared?.ContainsKey(id) != true) &&
        (Depots.Count == target.Depots.Count || Branch == target.Branch && Language == target.Language);

    public bool ConflictsAtSameBuild(Game target) => Build == target.Build &&
        (!CanUpdateTo(target) || Depots.Any(d => target.Depots[d.Key] != d.Value));

    public Game Validate()
    {
        if (App == 0 || Build == 0 || string.IsNullOrWhiteSpace(Name) || Name.Length > 256 ||
            Depots is not { Count: > 0 and <= 2000 } || Depots.Any(x => x.Key == 0 || x.Value == 0) ||
            Platform != "windows" || string.IsNullOrWhiteSpace(Branch))
            throw new InvalidDataException("Incomplete game or installed depot metadata.");
        if (SkippedDlc != null && (SkippedDlc.Length > Depots.Count ||
            SkippedDlc.Any(app => app == 0 || app == App || Dlc?.Any(pair => pair.Value == app && Depots.ContainsKey(pair.Key)) != true) ||
            Depots.Keys.All(Skips)))
            throw new InvalidDataException("Only installed DLC may be skipped. The game must stay included.");
        return this;
    }
}

public record Installation(Game Game, string Acf, string Folder, ulong PendingBuild = 0)
{
    public uint[] PendingDlc { get; private init; } = [];
    // Only the affected DLC AppIDs are exported for partial staging.
    public IReadOnlyDictionary<uint, ulong> Staging { get; private init; } = new Dictionary<uint, ulong>();

    public string? TargetWarning(Game target)
    {
        if (PendingBuild != 0 && PendingBuild != target.Build)
            return $"Steam targets {PendingBuild}. Selected build is {target.Build}.";
        if (Staging.Any(d => !target.Skips(d.Key) && (!target.Depots.TryGetValue(d.Key, out ulong gid) || gid != d.Value)))
            return "Staged manifests differ. Use Server → Latest build.";
        if (Game.ConflictsAtSameBuild(target))
            return "Installed manifests differ. Use Server → Latest build.";
        return null;
    }

    public static Installation Find(string selection, uint? expected = null)
    {
        bool folder = Directory.Exists(selection);
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selection));
        string apps = folder ? Path.GetFullPath(Path.Combine(path, "..", "..")) : Path.GetDirectoryName(path)!;
        if (folder && (!Path.GetFileName(apps).Equals("steamapps", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "common", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Choose the installed folder directly under steamapps/common.");
        var files = folder ? Directory.EnumerateFiles(apps, $"appmanifest_{expected?.ToString() ?? "*"}.acf") : [path];
        foreach (var file in files)
        {
            if (new FileInfo(file).Length > 4_000_000) continue;
            var text = File.ReadAllText(file);
            if (folder && !text.Contains($"\"{Path.GetFileName(path)}\"", StringComparison.OrdinalIgnoreCase)) continue;
            var acf = Vdf.Parse(text).Child("AppState");
            string dir = acf.Value("installdir");
            if (folder && !dir.Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)) continue;
            Safe.Relative(dir);
            if (dir.Contains('/')) throw new InvalidDataException("Invalid Steam install folder.");
            var installed = new Dictionary<uint, ulong>();
            var dlc = new Dictionary<uint, uint>();
            var shared = new Dictionary<uint, uint>();
            foreach (var (key, depot) in acf.Child("InstalledDepots").Nodes)
            {
                var id = uint.Parse(key);
                installed.Add(id, ulong.Parse(depot.Value("manifest")));
                if (uint.TryParse(depot.Value("dlcappid"), out var owner)) dlc[id] = owner;
            }
            foreach (var (key, owner) in acf.Child("SharedDepots").Values)
                shared.Add(uint.Parse(key), uint.Parse(owner));
            var config = acf.Child("MountedConfig");
            string branch = config.Value("BetaKey");
            if (branch == "") branch = acf.Child("UserConfig").Value("BetaKey");
            string language = config.Value("language");
            if (language == "") language = acf.Child("UserConfig").Value("language");
            var game = new Game(acf.Value("name"), uint.Parse(acf.Value("appid")),
                ulong.Parse(acf.Value("buildid")), installed, language, branch == "" ? "public" : branch, shared, dlc).Validate();
            if (!Path.GetFileName(file).Equals($"appmanifest_{game.App}.acf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ACF filename and AppID disagree.");
            ulong.TryParse(acf.Value("TargetBuildID"), out ulong pending);
            var ids = new Dictionary<uint, ulong>();
            var pendingDlc = new HashSet<uint>();
            foreach (var (key, node) in acf.Child("StagedDepots").Nodes)
            {
                if (!uint.TryParse(key, out var id) || !ulong.TryParse(node.Value("manifest"), out var gid) ||
                    gid == 0 || installed.GetValueOrDefault(id) == gid) continue;
                if (!dlc.TryGetValue(id, out var owner)) uint.TryParse(node.Value("dlcappid"), out owner);
                if (owner != 0 && owner != game.App) pendingDlc.Add(owner);
            }
            if (pending != 0 && pending != game.Build)
            {
                var stage = acf.Child("StagedDepots");
                foreach (var (key, node) in stage.Nodes)
                    if (uint.TryParse(key, out var depot) && ulong.TryParse(node.Value("manifest"), out var gid) && gid != 0)
                        ids.TryAdd(depot, gid);
                if (ids.Count == stage.Nodes.Count && stage.Values.Count == 0 && installed.Keys.ToHashSet().SetEquals(ids.Keys))
                    game = game with { Staged = new(pending, ids) };
            }
            return new(game, file, Path.Combine(apps, "common", dir), pending == game.Build ? 0 : pending) { Staging = ids, PendingDlc = pendingDlc.Order().ToArray() };
        }
        throw new InvalidDataException("No matching installed Steam appmanifest. Select the game folder under steamapps\\common.");
    }

    // Only attach matching binary Steam manifests. No ACF or local paths leave the client.
    public bool Export(string path, bool cache)
    {
        var snapshot = Game.Dlc is { Count: > 0 } || PendingDlc.Length != 0 ? ClientFiles.Capture(this) : null;
        using var output = new BinaryWriter(new FileStream(path, FileMode.Create, FileAccess.Write));
        output.Write("JINF"u8);
        output.Write(1);
        Info.Write(output, Game);
        if (cache)
        {
            var apps = Path.GetDirectoryName(Acf)!;
            foreach (var (id, gid) in Game.Depots)
                foreach (var root in new[] { Path.Combine(apps, "..", "depotcache"), Path.Combine(apps, "depotcache") })
                {
                    var p = Path.Combine(root, $"{id}_{gid}.manifest");
                    if (!File.Exists(p) || File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) continue;
                    using var input = File.OpenRead(p);
                    Span<byte> header = new byte[4];
                    if (input.Length > Info.MaxManifest || input.Read(header) != 4 || BitConverter.ToUInt32(header) != 0x71F617D0) continue;
                    output.Write(id);
                    output.Write((int)input.Length);
                    input.Position = 0;
                    input.CopyTo(output.BaseStream);
                    break;
                }
        }
        output.Write(0u);
        snapshot?.Write(output);
        return snapshot?.Lengths != null;
    }
}

public static class Info
{
    internal const int MaxManifest = 256 << 20;
    internal static void Write(BinaryWriter writer, Game game)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(game.Validate());
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }
    internal static Game Read(BinaryReader reader)
    {
        int n = reader.ReadInt32();
        if (n is <= 0 or > 1_000_000) throw new InvalidDataException("Invalid game header.");
        return JsonSerializer.Deserialize<Game>(reader.ReadBytes(n))?.Validate() ?? throw new InvalidDataException();
    }
    public static Game Import(string path, Action<uint, ulong, byte[]>? save = null, Action<ClientFiles>? snapshot = null)
    {
        using var input = new BinaryReader(File.OpenRead(path));
        if (!input.ReadBytes(4).AsSpan().SequenceEqual("JINF"u8) || input.ReadInt32() != 1)
            throw new InvalidDataException("Unsupported game information format.");
        var game = Read(input);
        if (game.Partial) throw new InvalidDataException("A game export cannot exclude installed DLC.");
        var seen = new HashSet<uint>();
        while (input.ReadUInt32() is uint id && id != 0)
        {
            int length = input.ReadInt32();
            if (!seen.Add(id) || !game.Depots.ContainsKey(id) || length is <= 0 or > MaxManifest ||
                length > input.BaseStream.Length - input.BaseStream.Position) throw new InvalidDataException("Invalid cached manifest.");
            save?.Invoke(id, game.Depots[id], input.ReadBytes(length));
            if (save == null) input.BaseStream.Seek(length, SeekOrigin.Current);
        }
        if (ClientFiles.Read(input) is { } files) snapshot?.Invoke(files);
        return game;
    }
}

internal sealed class Vdf
{
    public readonly Dictionary<string, Vdf> Nodes = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);
    public Vdf Child(string key) => Nodes.GetValueOrDefault(key) ?? new();
    public string Value(string key) => Values.GetValueOrDefault(key, "");

    public static Vdf Parse(string input, bool strict = false)
    {
        using var tokens = Regex.Matches(input, """//[^\n]*|"(?:\\.|[^"\\])*"|[{}]|[^\s{}"]+""", RegexOptions.NonBacktracking)
            .Select(m => m.Value).Where(t => !t.StartsWith("//")).GetEnumerator();
        static string Decode(string s) => s.StartsWith('"') ? s[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\") : s;
        Vdf Block(int depth)
        {
            if (depth > 32) throw new InvalidDataException("ACF nesting too deep.");
            var result = new Vdf();
            while (tokens.MoveNext())
            {
                if (tokens.Current == "}" && depth > 0) return result;
                var key = Decode(tokens.Current);
                if (strict && (!tokens.Current.StartsWith('"') || result.Nodes.ContainsKey(key) || result.Values.ContainsKey(key)))
                    throw new InvalidDataException("Unsupported or duplicate appmanifest field.");
                if (!tokens.MoveNext()) throw new InvalidDataException("Missing ACF value.");
                if (tokens.Current == "{") result.Nodes[key] = Block(depth + 1);
                else if (strict && !tokens.Current.StartsWith('"')) throw new InvalidDataException("Unsupported appmanifest value.");
                else result.Values[key] = Decode(tokens.Current);
            }
            if (depth != 0) throw new InvalidDataException("Incomplete Steam appmanifest.");
            return result;
        }
        return Block(0);
    }
}
