using SteamKit2;
using System.Text.Json;

namespace SteamDelta;

sealed record SearchHit(uint Id, string Name)
{
    public override string ToString() => $"{Name}  ·  {Id}";
}

sealed record DlcChoice(uint Id, string Name, string License, string State, bool CanAdd, bool Installed,
    bool Licensed, bool Changed = false, bool Staged = false, bool FileIssue = false)
{
    public bool Needed => Changed || Staged || FileIssue;
    public bool Editable => Installed || CanAdd;
    public string Client => Installed ? "Installed" : Staged ? "Staged" : "Not listed";
    public string Status => (Needed ? "! " : "") + State;

    public DlcChoice Compare(ClientFiles? snapshot, bool changed, IEnumerable<Entry>? target)
    {
        bool staged = snapshot?.PendingDlc.Contains(Id) == true;
        bool issue = false;
        string state = changed ? "Update required" : staged ? "Steam staged a change" : State;
        if (snapshot?.Lengths != null && target != null)
        {
            int missing = 0, resized = 0;
            foreach (var file in target)
            {
                var size = snapshot.Length(file.Path);
                if (size == -1) missing++;
                else if (size != file.Size) resized++;
            }
            if (missing + resized != 0)
            {
                issue = true;
                state = missing > 0 && resized > 0 ? $"{missing} missing, {resized} resized" :
                    missing > 0 ? $"{missing} missing" : $"{resized} wrong size";
            }
            else if (!staged && !changed) state = "File sizes match";
        }
        return this with { State = state, Changed = changed, Staged = staged, FileIssue = issue };
    }
}

sealed class Licenses
{
    readonly HashSet<uint> apps = [];
    readonly HashSet<uint> depots = [];
    readonly HashSet<uint> appOnly = [];
    // Retain grant boundaries in memory only. Two packages may be complementary.
    readonly List<HashSet<uint>> packages = [];
    public bool Complete = true;

    public void Read(KeyValue package)
    {
        HashSet<uint> Ids(string key)
        {
            var result = new HashSet<uint>();
            foreach (var node in package[key].Children)
                if (node.AsUnsignedInteger() is > 0 and var id) result.Add(id);
                else Complete = false;
            return result;
        }
        var products = Ids("appids");
        var files = Ids("depotids");
        if (files.Count == 0 && products.Count == 0) Complete = false;
        apps.UnionWith(products);
        depots.UnionWith(files);
        if (files.Count == 0) appOnly.UnionWith(products);
        else packages.Add(files);
    }

    public static bool Active(ELicenseFlags flags)
    {
        const ELicenseFlags inactive = ELicenseFlags.Expired | ELicenseFlags.Pending | ELicenseFlags.NotActivated |
            ELicenseFlags.CancelledByAdmin | ELicenseFlags.CancelledByUser | ELicenseFlags.CancelledByPartner |
            ELicenseFlags.CancelledByFriendlyFraudLock;
        return (flags & inactive) == 0;
    }

    public static bool Confirmed(uint depot, EResult result, byte[]? key) => result switch
    {
        EResult.AccessDenied => false,
        EResult.OK when key is { Length: > 0 } => true,
        _ => throw new IOException($"Cannot confirm depot {depot} access ({result}). Retry the Steam request.")
    };

    public bool HasDepot(uint id) => depots.Contains(id);
    public bool Covers(uint app, uint[] files) =>
        apps.Contains(app) || files.Length > 0 && files.All(depots.Contains);

    public async Task<HashSet<uint>> Eligible(uint app, Dictionary<uint, uint> routes, bool dlc,
        Func<uint, uint, Task<bool>>? checkAccess)
    {
        var granted = routes.Keys.Where(HasDepot).ToHashSet();
        if (dlc && granted.Count == 0 && !apps.Contains(app))
            throw new IOException(Complete ? $"No active license for DLC {app}." :
                $"Steam returned incomplete license information for DLC {app}. Retry before selecting it.");
        // An incomplete package response is never evidence against a depot. Probe
        // every unresolved candidate, including mixed depot and app-only grants.
        if (!Complete || granted.Count == 0 || appOnly.Contains(app))
        {
            foreach (var (id, owner) in routes)
            {
                if (granted.Contains(id)) continue;
                if (checkAccess == null)
                    throw new IOException($"Cannot confirm Steam access to depot {id}. Retry with a signed-in account.");
                if (await checkAccess(id, owner)) granted.Add(id);
            }
        }
        if (granted.Count == 0) throw new IOException($"No accessible Windows depots for app {app}. Check language and account access.");
        return granted;
    }

    // Only offer a choice if the alternatives are independently granted and
    // the two packages otherwise cover exactly the same selected content.
    public bool Alternatives(uint a, uint b, ICollection<uint> selected)
    {
        if (!Complete || packages.Any(p => p.Contains(a) && p.Contains(b))) return false;
        var relevant = selected.ToHashSet();
        relevant.Remove(a);
        relevant.Remove(b);
        return packages.Where(p => p.Contains(a)).Any(left =>
            packages.Where(p => p.Contains(b)).Any(right => relevant.All(id => left.Contains(id) == right.Contains(id))));
    }
}

static class Catalog
{
    static readonly HttpClient StoreSearch = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static async Task<SearchHit[]> Search(string query, CancellationToken token)
    {
        if (uint.TryParse(query, out var id) && id != 0) return [new(id, query)];
        var url = "https://store.steampowered.com/api/storesearch/?term=" + Uri.EscapeDataString(query) + "&l=english&cc=US";
        try
        {
            using var json = JsonDocument.Parse(await StoreSearch.GetByteArrayAsync(url, token));
            var hits = json.RootElement.GetProperty("items").EnumerateArray()
                .Where(x => x.GetProperty("type").GetString() == "app")
                .Select(x => new SearchHit(x.GetProperty("id").GetUInt32(), x.GetProperty("name").GetString()!)).ToArray();
            if (hits.Length == 0) throw new IOException("No Steam Store results. Enter a Steam AppID instead.");
            return hits;
        }
        catch (Exception ex) when (ex is not IOException && !token.IsCancellationRequested)
        {
            throw new IOException("Steam Store search unavailable. Enter a Steam AppID instead.");
        }
    }

    public static Game ResolvePending(Game hint, Game live)
    {
        if (hint.App != live.App || hint.Branch != live.Branch || hint.Build != live.Build)
            throw new InvalidDataException($"Steam now reports build {live.Build}. Choose Export checks → Latest build.");
        // Never attach a newer build number to a previous update's staged manifests.
        return live;
    }

    public static void CheckPinned(Game pinned, Game live)
    {
        if (pinned.Build == live.Build && !pinned.Matches(live))
            throw new InvalidDataException("Stale depot manifests for this build. Export Latest build checks and scan again.");
    }

    public static uint[] AvailableDlc(Game game, KeyValue parent)
    {
        var listed = (parent["extended"]["listofdlc"].Value ?? "").Split(',')
            .Select(s => uint.TryParse(s, out uint id) ? id : 0u);
        var inline = parent["depots"].Children.Select(d => d["dlcappid"].AsUnsignedInteger());
        return listed.Concat(inline).Where(id => id != 0 && id != game.App && game.Dlc?.ContainsValue(id) != true)
            .Distinct().Order().ToArray();
    }

    internal static bool WindowsDepot(KeyValue d, string language, bool shared = false)
    {
        var config = d["config"];
        string os = config["oslist"].Value ?? "", lang = config["language"].Value ?? "";
        return (os == "" || os.Split(',', StringSplitOptions.TrimEntries).Contains("windows", StringComparer.OrdinalIgnoreCase)) &&
            (lang == "" || lang.Equals(language, StringComparison.OrdinalIgnoreCase)) &&
            (config["osarch"].Value is null or "" or "64" or "x64") && !config["lowviolence"].AsBoolean() &&
            (shared || d["sharedinstall"].AsUnsignedInteger() == 0) && !d["optional"].AsBoolean() && !config["optional"].AsBoolean();
    }

    public static DlcChoice Describe(Game game, KeyValue parent, uint dlc, KeyValue? child, Licenses licenses, bool clean = false)
    {
        var name = child?["common"]["name"].Value ?? $"DLC {dlc}";
        string prefix = game.Name + ": ";
        if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) name = name[prefix.Length..];
        bool installed = game.Dlc?.ContainsValue(dlc) == true;
        var candidates = Inline(parent, dlc);
        bool hasMetadata = candidates.Length > 0 || child != null;
        if (candidates.Length == 0) candidates = child?["depots"].Children.ToArray() ?? [];
        var compatible = candidates.Where(d => CompatibleDlc(d, dlc, game.Language)).ToArray();
        var ids = compatible.Select(d => uint.Parse(d.Name!)).ToArray();
        // Selection and the final key request are authoritative. A missing
        // alternative in the picker must not disable a licensed variant.
        bool available = ids.Length != 0 && (clean || compatible.Any(d =>
            d["manifests"][game.Branch]["gid"].AsUnsignedLong() != 0 ||
            child?["depots"][d.Name!]["manifests"][game.Branch]["gid"].AsUnsignedLong() > 0));
        bool licensed = licenses.Covers(dlc, ids) || ids.Any(licenses.HasDepot);
        string license = licensed ? "Licensed" : licenses.Complete ? "No license found" : "Unknown";
        string status = installed ? "Files unverified" : !hasMetadata ? "Unavailable" : ids.Length == 0 ? "No separate files" :
            !available ? "Branch unavailable" : licensed ? "Ready to add" : "Not selectable";
        return new(dlc, name, license, status, !installed && licensed && available, installed, licensed);
    }

    static KeyValue[] Inline(KeyValue parent, uint dlc) =>
        parent["depots"].Children.Where(d => d["dlcappid"].AsUnsignedInteger() == dlc &&
            !d["sharedinstall"].AsBoolean()).ToArray();

    static bool CompatibleDlc(KeyValue d, uint dlc, string language) =>
        uint.TryParse(d.Name, out uint id) && id != 0 && WindowsDepot(d, language) &&
        (d["dlcappid"].AsUnsignedInteger() == 0 || d["dlcappid"].AsUnsignedInteger() == dlc) &&
        (d["depotfromapp"] == KeyValue.Invalid || d["depotfromapp"].AsUnsignedInteger() == dlc);

    internal static async Task<Game> IncludeDlc(Game game, KeyValue parent, uint[] selected, Func<uint, Task<KeyValue>> appInfo,
        Func<uint, Dictionary<uint, uint>, Task<HashSet<uint>>>? eligible = null)
    {
        var available = AvailableDlc(game, parent).ToHashSet();
        var ids = new Dictionary<uint, ulong>(game.Depots);
        var mappings = new Dictionary<uint, uint>(game.Dlc ?? []);
        foreach (var dlc in selected.Distinct())
        {
            if (!available.Contains(dlc)) throw new IOException($"DLC {dlc} is already installed or not listed for {game.Name}.");
            var candidates = Inline(parent, dlc);
            bool separate = candidates.Length == 0;
            if (separate) candidates = (await appInfo(dlc))["depots"].Children.ToArray();
            var routes = new Dictionary<uint, uint>();
            foreach (var d in candidates)
            {
                if (!CompatibleDlc(d, dlc, game.Language)) continue;
                uint id = uint.Parse(d.Name!);
                if (ids.ContainsKey(id)) throw new IOException($"DLC {dlc} overlaps installed or selected depot {id}.");
                routes.Add(id, separate || d["depotfromapp"].AsUnsignedInteger() == dlc ? dlc : game.App);
            }
            if (routes.Count == 0)
                throw new IOException($"DLC {dlc} has no separate compatible Windows files. It may be a Steam unlock.");
            var included = eligible == null ? routes.Keys.ToHashSet() : await eligible(dlc, routes);
            foreach (var id in included)
            {
                mappings.Add(id, dlc);
                var (_, gid) = await Route(game with { Dlc = mappings }, parent, id, appInfo);
                ids.Add(id, gid);
            }
        }
        return (game with { Depots = ids, Dlc = mappings, Staged = null, DepotSizes = null }).Validate();
    }

    // Steam can publish DLC depots either under the game or on the DLC's
    // own product page. Only follow installed depot-to-DLC mappings.
    public static async Task<(Game Target, Dictionary<uint, uint> Owners)> Installed(
        Game game, Func<uint, Task<KeyValue>> appInfo, uint[]? selected = null,
        Func<Game, KeyValue, Task>? reviewAdditional = null,
        Func<uint, Dictionary<uint, uint>, Task<HashSet<uint>>>? eligibleDlc = null)
    {
        game.Validate();
        var parent = await appInfo(game.App);
        var children = new Dictionary<uint, KeyValue>();
        async Task<KeyValue> Child(uint id)
        {
            if (!children.TryGetValue(id, out var child)) children[id] = child = await appInfo(id);
            return child;
        }
        if (selected is { Length: > 0 }) game = await IncludeDlc(game, parent, selected, Child, eligibleDlc);
        var depots = parent["depots"];
        string branch = game.Branch;
        var build = depots["branches"][branch]["buildid"].AsUnsignedLong();
        if (build == 0) throw new IOException($"No accessible build for branch {branch}.");
        var extras = WindowsCandidates(parent, game.Language, game.App).Keys
            .Where(id => !game.Depots.ContainsKey(id) && game.Shared?.ContainsKey(id) != true).ToArray();
        if (extras.Length != 0)
        {
            if (reviewAdditional == null || branch != "public")
                throw new IOException($"Additional Windows depot {extras[0]} detected. Automatic depot set changes are unsupported.");
            await reviewAdditional(game, parent);
        }
        var ids = new Dictionary<uint, ulong>();
        var owners = new Dictionary<uint, uint>();
        foreach (var id in game.Depots.Keys)
        {
            if (game.Skips(id))
            {
                ids.Add(id, game.Depots[id]);
                continue;
            }
            var (owner, gid) = await Route(game, parent, id, Child);
            ids.Add(id, gid);
            owners.Add(id, owner);
        }
        return (game with { Build = build, Depots = ids, Staged = null, DepotSizes = null }, owners);
    }

    public static async Task<(uint Owner, ulong Manifest)> Route(Game game, KeyValue parent, uint id,
        Func<uint, Task<KeyValue>> Child)
    {
        string branch = game.Branch;
        var data = parent["depots"][id.ToString()];
        uint owner = game.App;
        uint dlc = game.Dlc?.GetValueOrDefault(id) ?? 0;
        uint linked = data["depotfromapp"].AsUnsignedInteger();
        if (data["depotfromapp"] != KeyValue.Invalid && (dlc == 0 || linked != dlc))
            throw new IOException($"Shared installed depot {id} needs its parent app. This layout is unsupported.");
        var gid = data["manifests"][branch]["gid"].AsUnsignedLong();
        if ((gid == 0 || linked != 0) && dlc != 0 && dlc != game.App)
        {
            KeyValue child;
            try { child = await Child(dlc); }
            catch (IOException ex) { throw new IOException($"Cannot read installed DLC {dlc} for depot {id}. {ex.Message}", ex); }
            uint parentId = child["common"]["parent"].AsUnsignedInteger();
            bool listed = (parent["extended"]["listofdlc"].Value ?? "")
                .Split(',', StringSplitOptions.TrimEntries).Contains(dlc.ToString());
            if (parentId != game.App && (parentId != 0 || !listed))
                throw new IOException($"Cannot confirm DLC {dlc} belongs to app {game.App}.");
            data = child["depots"][id.ToString()];
            uint declared = data["dlcappid"].AsUnsignedInteger();
            if (data["depotfromapp"] != KeyValue.Invalid || declared != 0 && declared != dlc)
                throw new IOException($"Unexpected parent for depot {id} in DLC {dlc}.");
            owner = dlc;
            gid = data["manifests"][branch]["gid"].AsUnsignedLong();
        }
        if (gid == 0)
            throw new IOException($"No accessible {branch} manifest for depot {id} in app {owner}. Check branch and account access.");
        return (owner, gid);
    }

    internal static Dictionary<uint, uint> WindowsCandidates(KeyValue info, string language, uint app)
    {
        var candidates = new Dictionary<uint, uint>();
        foreach (var d in info["depots"].Children)
            if (uint.TryParse(d.Name, out var id) && id != 0 && d["dlcappid"].AsUnsignedInteger() == 0 &&
                WindowsDepot(d, language)) candidates.Add(id, app);
        return candidates;
    }

    public static Game WindowsGame(uint id, KeyValue info, string language, IEnumerable<uint>? selected = null)
    {
        var depots = info["depots"];
        var build = depots["branches"]["public"]["buildid"].AsUnsignedLong();
        if (build == 0) throw new IOException("No public build available to this account.");
        var ids = new Dictionary<uint, ulong>();
        foreach (var depot in selected ?? WindowsCandidates(info, language, id).Keys)
        {
            var d = depots[depot.ToString()];
            if (d["depotfromapp"] != KeyValue.Invalid) throw new IOException($"Depot {depot} requires a parent app. This game layout is unsupported.");
            var gid = d["manifests"]["public"]["gid"].AsUnsignedLong();
            if (gid == 0) throw new IOException($"No public manifest for required depot {depot}.");
            ids.Add(depot, gid);
        }
        if (ids.Count == 0) throw new IOException("No matching Windows depots found.");
        return new Game(info["common"]["name"].Value ?? id.ToString(), id, build, ids, language).Validate();
    }
}
