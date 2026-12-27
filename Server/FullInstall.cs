using SteamKit2;
using System.Text;

namespace SteamDelta;

sealed class EditionChoice(string conflict, (Plan Plan, FullInstall Layout)[] choices) : IOException(conflict)
{
    public (Plan Plan, FullInstall Layout)[] Choices { get; } = choices;
}

// Retain the routing decision with the queued build. No keys or account
// identifiers are stored. Resolve requests fresh keys for every selected depot.
sealed record FullInstall(string Folder, Dictionary<uint, uint> Owners, uint[] Excluded)
{
    static void CheckFolder(string folder)
    {
        Safe.Relative(folder);
        if (folder.Contains('/')) throw new InvalidDataException("Unsupported Steam install folder.");
    }

    public static async Task<(Game Game, FullInstall Layout)> Select(uint app, string language,
        KeyValue parent, Licenses licenses, uint[] selected, Func<uint, Task<KeyValue>> lookup,
        Func<uint, uint, Task<bool>>? checkAccess = null)
    {
        var folder = parent["config"]["installdir"].Value;
        if (string.IsNullOrWhiteSpace(folder))
            throw new IOException("Steam did not supply the installation directory. Retry the product lookup.");
        CheckFolder(folder);
        var excluded = new List<uint>();
        async Task<HashSet<uint>> Filter(uint product, Dictionary<uint, uint> routes)
        {
            var allowed = await licenses.Eligible(product, routes, product != app, checkAccess);
            excluded.AddRange(routes.Keys.Except(allowed));
            return allowed;
        }
        var allowed = await Filter(app, Catalog.WindowsCandidates(parent, language, app));
        var game = Catalog.WindowsGame(app, parent, language, allowed);
        var children = new Dictionary<uint, KeyValue>();
        async Task<KeyValue> Child(uint id)
        {
            if (!children.TryGetValue(id, out var item)) children[id] = item = await lookup(id);
            return item;
        }
        if (selected.Length != 0) game = await Catalog.IncludeDlc(game, parent, selected, Child, Filter);
        var owners = new Dictionary<uint, uint>();
        foreach (var id in game.Depots.Keys)
            owners.Add(id, (await Catalog.Route(game, parent, id, Child)).Owner);

        var shared = new Dictionary<uint, uint>();
        void References(KeyValue info)
        {
            foreach (var d in info["depots"].Children)
            {
                if (!uint.TryParse(d.Name, out var id) || !d["sharedinstall"].AsBoolean() ||
                    !Catalog.WindowsDepot(d, language, shared: true)) continue;
                uint addon = d["dlcappid"].AsUnsignedInteger();
                if (addon != 0 && !selected.Contains(addon)) continue;
                uint provider = d["depotfromapp"].AsUnsignedInteger();
                if (provider == 0 || game.Depots.ContainsKey(id) || shared.TryGetValue(id, out var old) && old != provider)
                    throw new IOException($"Cannot identify the shared provider for depot {id}.");
                shared[id] = provider;
            }
        }
        References(parent);
        foreach (var child in children.Values) References(child);
        game = game with { Dlc = game.Dlc ?? [], Shared = shared };
        return (game.Validate(), new(folder, owners, excluded.ToArray()));
    }

    // Generated and Steam-created installs must pass the same additional-depot
    // guard. A new accessible base depot still stops an automatic update.
    public static async Task ReviewAdditional(Game installed, KeyValue parent, Licenses available,
        Func<uint, uint, Task<bool>> checkAccess, Func<Game, FullInstall, Task<Plan>> resolve)
    {
        var routes = Catalog.WindowsCandidates(parent, installed.Language, installed.App);
        var eligible = await available.Eligible(installed.App, routes, false, checkAccess);
        var extras = eligible.Except(installed.Depots.Keys).ToArray();
        if (extras.Length == 0) return;
        // Re-establish an explicit edition choice using current manifests, never
        // from the absence of a depot in a client export alone.
        if (extras.Length == 1 && eligible.Any(id => available.Alternatives(id, extras[0], eligible)))
        {
            var game = Catalog.WindowsGame(installed.App, parent, installed.Language, eligible);
            var layout = new FullInstall("", eligible.ToDictionary(id => id, _ => game.App), []);
            try { await resolve(game, layout); }
            catch (EditionChoice review) when (review.Choices.Any(c =>
                c.Layout.Alternative == extras[0] && c.Plan.To.Depots.Keys.All(installed.Depots.ContainsKey))) { return; }
        }
        throw new IOException($"Additional licensed Windows depot {extras[0]} detected. Review this installation in Steam.");
    }

    // Ordinary multi-package grants are additive. A proven file conflict between
    // two separately granted alternatives is the only reason to offer a choice.
    // Validate both entire plans, retaining all other content in both.
    public (Plan Plan, FullInstall Layout)[] Editions(Game game, Dictionary<uint, Entry[]> files,
        Licenses licenses, out string conflict)
    {
        conflict = "";
        var seen = new Dictionary<string, (uint Id, Entry File)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, entries) in files)
        foreach (var file in entries)
        {
            if (seen.TryAdd(file.Path, (id, file))) continue;
            var other = seen[file.Path];
            if (file.Hash.AsSpan().SequenceEqual(other.File.Hash)) continue;
            uint a = other.Id, b = id;
            conflict = $"Depots {a} and {b} provide different versions of {file.Path}.";
            if (a == b || game.Dlc?.GetValueOrDefault(a) != game.Dlc?.GetValueOrDefault(b) ||
                !licenses.Alternatives(a, b, game.Depots.Keys))
                throw new IOException($"{conflict} Steam did not identify separate licensed editions. Review the installation in Steam.");
            (Plan, FullInstall) Without(uint omit)
            {
                var selected = game with
                {
                    Depots = game.Depots.Where(x => x.Key != omit).ToDictionary(),
                    Dlc = game.Dlc?.Where(x => x.Key != omit).ToDictionary()
                };
                var layout = this with
                {
                    Owners = Owners.Where(x => x.Key != omit).ToDictionary(),
                    Alternative = omit
                };
                var included = files.Where(x => x.Key != omit).ToDictionary();
                var sizes = included.ToDictionary(p => p.Key, p => p.Value.Sum(f => f.Size));
                return (Plan.Create(selected, selected with { DepotSizes = sizes }, [], included.Values.SelectMany(f => f)), layout);
            }
            return [Without(b), Without(a)];
        }
        return [];
    }

    public uint? Alternative { get; init; }

    public static Dictionary<uint, long> Downloads(Plan plan)
    {
        var bytes = plan.To.Depots.Keys.ToDictionary(d => d, _ => 0L);
        foreach (var part in plan.Missing) bytes[part.Depot] += part.Compressed;
        return bytes;
    }

    public string CheckDestination(string output, uint app)
    {
        CheckFolder(Folder);
        var folder = new DirectoryInfo(output);
        var apps = folder.Parent?.Parent;
        if (apps == null || !apps.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase) ||
            !folder.Parent!.Name.Equals("common", StringComparison.OrdinalIgnoreCase) ||
            !folder.Name.Equals(Folder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This queue entry does not match the Steam installation directory.");
        Safe.NoLinks(folder.FullName);
        if (Path.Exists(folder.FullName) || Path.Exists(Path.Combine(apps.FullName, $"appmanifest_{app}.acf")))
            throw new IOException("Game folder or appmanifest already exists. Choose another output folder.");
        return apps.FullName;
    }

    // Write only to a new export. A planning ACF never claims any installed bytes.
    public string Write(Plan plan, string directory, CleanDownload.Verified? verified = null)
    {
        bool completed = verified != null;
        var game = plan.To;
        CheckFolder(Folder);
        if (game.Partial || !plan.From.Matches(game) || plan.Files.Any(f => f.Before != -1) ||
            game.DepotSizes is not { } sizes || !game.Depots.Keys.ToHashSet().SetEquals(sizes.Keys) ||
            !game.Depots.Keys.ToHashSet().SetEquals(Owners.Keys) || sizes.Values.Any(n => n < 0))
            throw new InvalidDataException("Only a complete game download plan can generate an ACF.");
        directory = Path.GetFullPath(directory);
        Safe.NoLinks(directory);
        if (verified != null)
        {
            var installed = Path.Combine(directory, "common", Folder);
            Safe.NoLinks(installed);
            if (!ReferenceEquals(plan, verified.Plan) || !Directory.Exists(installed) ||
                !verified.Destination.Equals(installed, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The verified game files do not match this export.");
        }
        var bytes = Downloads(plan);
        var text = new StringBuilder();
        static string Quote(string s)
        {
            if (s.Any(char.IsControl)) throw new InvalidDataException("Invalid Steam metadata.");
            return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }
        void Field(string key, object value) => text.AppendLine($"{Quote(key)}\t\t{Quote(value.ToString()!)}");
        void Open(string key) => text.AppendLine(Quote(key)).AppendLine("{");
        void Close() => text.AppendLine("}");
        Open("AppState");
        Field("appid", game.App);
        Field("Universe", 1);
        Field("name", game.Name);
        Field("StateFlags", completed ? 4 : 1042);
        Field("installdir", Folder);
        Field("LastUpdated", completed ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : 0);
        Field("SizeOnDisk", completed ? plan.Total : 0);
        Field("buildid", completed ? game.Build : 0);
        Field("TargetBuildID", completed ? 0 : game.Build);
        Field("BytesToDownload", completed ? 0 : plan.Download);
        Field("BytesDownloaded", 0);
        Field("BytesToStage", completed ? 0 : plan.Total);
        Field("BytesStaged", 0);
        foreach (var section in new[] { "InstalledDepots", "StagedDepots" })
        {
            Open(section);
            if ((section == "InstalledDepots") == completed)
                foreach (var (id, gid) in game.Depots)
                {
                    Open(id.ToString());
                    Field("manifest", gid);
                    Field("size", sizes[id]);
                    if (game.Dlc?.GetValueOrDefault(id) is > 0 and var owner) Field("dlcappid", owner);
                    Close();
                }
            Close();
        }
        Open("SharedDepots");
        foreach (var (id, owner) in game.Shared ?? []) Field(id.ToString(), owner);
        Close();
        if (!completed && game.Dlc is { Count: > 0 })
        {
            Open("DlcDownloads");
            foreach (var group in game.Dlc.GroupBy(d => d.Value))
            {
                Open(group.Key.ToString());
                Field("BytesDownloaded", 0);
                Field("BytesToDownload", group.Sum(d => bytes[d.Key]));
                Close();
            }
            Close();
        }
        Open("UserConfig"); Field("language", game.Language); Close();
        Open("MountedConfig");
        if (completed) Field("language", game.Language);
        Close();
        Close();
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, $"appmanifest_{game.App}.acf");
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                stream.Write(Encoding.UTF8.GetBytes(text.ToString()));
            File.Move(temp, file);
        }
        finally { File.Delete(temp); }
        return file;
    }
}
