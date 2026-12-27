using SteamKit2;
using SteamKit2.Authentication;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Cdn = SteamKit2.CDN;

namespace SteamDelta;

sealed class Guard(Func<string, Task<string>> prompt, Func<Task<bool>> mobile) : IAuthenticator
{
    public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect) => prompt("Steam Guard mobile code");
    public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) => prompt("Steam Guard email code");
    public Task<bool> AcceptDeviceConfirmationAsync() => mobile();
}

sealed class Steam : IDisposable
{
    readonly SteamClient client = new();
    readonly SteamApps apps;
    readonly SteamContent content;
    readonly Cdn.Client cdn;
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<EResult> logged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<SteamApps.LicenseListCallback.License[]> licenses = new(TaskCreationOptions.RunContinuationsAsynchronously);
    volatile SteamApps.LicenseListCallback.License[]? lastLicenses;
    SteamApps.LicenseListCallback.License[]? grantSource;
    Licenses? grants;
    bool anonymous;
    readonly Dictionary<uint, byte[]> keys = new();
    readonly ConcurrentDictionary<(uint, string), string> tokens = new();
    readonly Dictionary<uint, Cdn.Server[]> servers = new();
    Dictionary<uint, uint> owners = new();
    (Game Target, Dictionary<uint, uint> Owners)? latest;
    Cdn.Server? proxy;
    int position;
    public bool Online => client.IsConnected && logged.Task.IsCompletedSuccessfully && logged.Task.Result == EResult.OK;
    public static string Ticket => Path.Combine(Store.Root, "account.bin");

    public Steam()
    {
        apps = client.GetHandler<SteamApps>()!;
        content = client.GetHandler<SteamContent>()!;
        cdn = new(client);
        var callbacks = new CallbackManager(client);
        callbacks.Subscribe<SteamApps.LicenseListCallback>(c =>
        {
            if (c.Result != EResult.OK)
            {
                lastLicenses = null;
                licenses.TrySetException(new IOException($"Steam license list unavailable ({c.Result}). Reconnect and retry."));
                return;
            }
            lastLicenses = c.LicenseList.ToArray();
            licenses.TrySetResult(lastLicenses);
        });
        callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult());
        callbacks.Subscribe<SteamUser.LoggedOnCallback>(c => logged.TrySetResult(c.Result));
        callbacks.Subscribe<SteamClient.DisconnectedCallback>(_ =>
        {
            connected.TrySetException(new IOException("Could not connect to Steam."));
            logged.TrySetResult(EResult.NoConnection);
        });
        _ = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested) callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(200));
        });
    }

    public async Task Login(string user, string password, bool remember, bool reuse, Guard guard, CancellationToken token)
    {
        client.Connect();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(45), token);
        var handler = client.GetHandler<SteamUser>()!;
        string? refresh = null;
        if (reuse)
        {
            var fields = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(Ticket), null, DataProtectionScope.CurrentUser)).Split('\n');
            user = fields[0];
            refresh = fields[1];
        }
        else if (user.Length > 0)
        {
            var session = await client.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
            {
                Username = user,
                Password = password,
                IsPersistentSession = remember,
                DeviceFriendlyName = "SteamDelta",
                Authenticator = guard
            });
            var result = await session.PollingWaitForResultAsync(token);
            user = result.AccountName;
            refresh = result.RefreshToken;
        }
        anonymous = refresh == null;
        if (refresh == null) handler.LogOnAnonymous();
        else handler.LogOn(new SteamUser.LogOnDetails { Username = user, AccessToken = refresh, ShouldRememberPassword = remember || reuse });
        var status = await logged.Task.WaitAsync(TimeSpan.FromSeconds(60), token);
        if (status != EResult.OK) throw new IOException($"Steam login failed ({status}).");
        if (remember && !reuse && refresh != null)
            File.WriteAllBytes(Ticket, ProtectedData.Protect(Encoding.UTF8.GetBytes(user + "\n" + refresh), null, DataProtectionScope.CurrentUser));
    }

    async Task<KeyValue> AppInfo(uint appId)
    {
        var access = await apps.PICSGetAccessTokens([appId], []);
        access.AppTokens.TryGetValue(appId, out var key);
        var results = await apps.PICSGetProductInfo([new SteamApps.PICSRequest(appId, key)], []);
        if (results.Failed || !results.Complete) throw new IOException($"Incomplete Steam response for app {appId}. Retry the lookup.");
        var info = (results.Results ?? throw new IOException("Steam app information unavailable.")).SelectMany(r => r.Apps).FirstOrDefault(p => p.Key == appId).Value;
        return info?.KeyValues ?? throw new IOException($"Steam did not return app {appId}. Check account access.");
    }

    async Task<bool> CheckAccess(uint depot, uint owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = await apps.GetDepotDecryptionKey(depot, owner);
        token.ThrowIfCancellationRequested();
        return Licenses.Confirmed(depot, result.Result, result.DepotKey);
    }

    public async Task<(Game Game, FullInstall Layout)> SelectInstall(uint id, string language, uint[] dlc, CancellationToken token)
    {
        var info = await AppInfo(id).WaitAsync(token);
        var available = await ReadLicenses(token);
        token.ThrowIfCancellationRequested();
        return await FullInstall.Select(id, language, info, available, dlc,
            app => AppInfo(app).WaitAsync(token), (depot, owner) => CheckAccess(depot, owner, token));
    }

    async Task<Licenses> ReadLicenses(CancellationToken token)
    {
        if (anonymous) return new Licenses { Complete = false };
        if (lastLicenses == null) await licenses.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        var snapshot = lastLicenses ?? throw new IOException("Steam license list unavailable. Reconnect and retry.");
        if (grants is { Complete: true } && snapshot == grantSource) return grants;
        var found = new Licenses();
        foreach (var batch in snapshot.Where(l => Licenses.Active(l.LicenseFlags))
            .GroupBy(l => l.PackageID).Select(g => g.OrderByDescending(l => l.AccessToken != 0).First()).Chunk(100))
        {
            token.ThrowIfCancellationRequested();
            var requests = batch.Select(l => new SteamApps.PICSRequest(l.PackageID, l.AccessToken)).ToArray();
            var result = await apps.PICSGetProductInfo([], requests);
            var missing = requests.Select(r => r.ID).ToHashSet();
            if (result.Failed || !result.Complete) found.Complete = false;
            foreach (var entry in result.Results?.SelectMany(r => r.Packages) ?? [])
            {
                var kv = entry.Value.KeyValues;
                if (kv == null || entry.Value.MissingToken || !missing.Remove(entry.Key)) continue;
                if (kv["appids"] == KeyValue.Invalid && kv[entry.Key.ToString()] != KeyValue.Invalid)
                    kv = kv[entry.Key.ToString()];
                found.Read(kv);
            }
            if (missing.Count != 0) found.Complete = false;
        }
        token.ThrowIfCancellationRequested();
        if (snapshot != lastLicenses) throw new IOException("Steam licenses changed during lookup. Retry the selection.");
        grantSource = snapshot;
        return grants = found;
    }

    public async Task<DlcChoice[]> DlcChoices(Game game, CancellationToken token, ClientFiles? snapshot = null, bool clean = false)
    {
        var parent = await AppInfo(game.App);
        var ids = Catalog.AvailableDlc(game, parent).Concat(game.Dlc?.Values.Where(id => id != 0) ?? [])
            .Distinct().ToArray();
        if (ids.Length == 0) return [];
        var products = new Dictionary<uint, KeyValue>();
        foreach (var batch in ids.Chunk(50))
        {
            token.ThrowIfCancellationRequested();
            var access = await apps.PICSGetAccessTokens(batch, []);
            var requests = batch.Select(id => new SteamApps.PICSRequest(id, access.AppTokens.GetValueOrDefault(id))).ToArray();
            var result = await apps.PICSGetProductInfo(requests, []);
            foreach (var entry in result.Results?.SelectMany(r => r.Apps) ?? [])
                if (entry.Value.KeyValues is { } kv) products[entry.Key] = kv;
        }
        var owned = await ReadLicenses(token);
        var choices = new List<DlcChoice>();
        Task<KeyValue> Child(uint id) => products.TryGetValue(id, out var product)
            ? Task.FromResult(product) : throw new IOException("DLC metadata unavailable.");
        // Compare each installed item independently. An unavailable DLC must
        // still be visible and removable, even when Steam denies its manifest.
        var routes = new Dictionary<uint, uint>();
        var manifests = new Dictionary<uint, ulong>();
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var choice = Catalog.Describe(game, parent, id, products.GetValueOrDefault(id), owned, clean);
            bool changed = false;
            if (choice.Installed)
            {
                foreach (var depot in game.Depots.Keys.Where(d => game.Dlc!.GetValueOrDefault(d) == id))
                {
                    try
                    {
                        var (app, gid) = await Catalog.Route(game, parent, depot, Child);
                        changed |= gid != game.Depots[depot];
                        routes[depot] = app;
                        manifests[depot] = gid;
                    }
                    catch (IOException) { choice = choice with { State = "Manifest unavailable" }; }
                }
            }
            choices.Add(choice.Compare(snapshot, changed, null));
        }
        if (snapshot?.Lengths != null && routes.Count != 0 && choices.Any(c => c.Installed && c.Licensed))
        {
            try
            {
                await Prepare(routes);
                for (int i = 0; i < choices.Count; i++)
                {
                    var item = choices[i];
                    if (!item.Installed || !item.Licensed) continue;
                    var files = new List<Entry>();
                    try
                    {
                        foreach (var depot in game.Depots.Keys.Where(d => game.Dlc!.GetValueOrDefault(d) == item.Id))
                        {
                            token.ThrowIfCancellationRequested();
                            if (!routes.TryGetValue(depot, out var app)) throw new IOException();
                            await RequestKey(depot, app, $"DLC {item.Id}");
                            files.AddRange(await Manifest(depot, manifests[depot], game.Branch, token));
                        }
                        choices[i] = item.Compare(snapshot, item.Changed, files);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException)
                    {
                        if (!item.Needed) choices[i] = item with { State = "Files unverified" };
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                token.ThrowIfCancellationRequested(); // Keep manifest comparisons if the CDN is offline.
            }
        }
        return choices.OrderByDescending(d => d.Needed).ThenByDescending(d => d.Installed)
            .ThenByDescending(d => d.CanAdd).ThenBy(d => d.Name).ToArray();
    }

    async Task ReviewAdditional(Game installed, KeyValue parent, CancellationToken token) =>
        await FullInstall.ReviewAdditional(installed, parent, await ReadLicenses(token),
            (id, owner) => CheckAccess(id, owner, token),
            (game, layout) => Resolve(game, game, _ => { }, token, full: true, layout: layout));

    public async Task<Game> Latest(Game game, CancellationToken token, uint[]? selected = null)
    {
        var available = selected is { Length: > 0 } ? await ReadLicenses(token) : null;
        latest = await Catalog.Installed(game, AppInfo, selected,
            (installed, parent) => ReviewAdditional(installed, parent, token),
            (product, routes) => available!.Eligible(product, routes, true,
                (depot, owner) => CheckAccess(depot, owner, token)));
        return latest.Value.Target;
    }

    async Task<Dictionary<uint, uint>> DepotOwners(Game game, CancellationToken token)
    {
        if (game.Dlc == null || !game.Depots.Keys.Any(id => game.Dlc.GetValueOrDefault(id) != 0))
            return game.Depots.Keys.ToDictionary(id => id, _ => game.App);
        if (latest is { } known && known.Target.Matches(game) &&
            game.Depots.Keys.All(id => (known.Target.Dlc?.GetValueOrDefault(id) ?? 0) == game.Dlc.GetValueOrDefault(id)))
            return known.Owners;
        // A resumed queue may have no lookup in this session. Keep its exact
        // manifest IDs and rebuild only the map of content request owners.
        return (await Catalog.Installed(game, AppInfo, reviewAdditional:
            (installed, parent) => ReviewAdditional(installed, parent, token))).Owners;
    }

    async Task Prepare(Dictionary<uint, uint> routes)
    {
        owners = routes;
        servers.Clear();
        keys.Clear();
        tokens.Clear();
        var list = await content.GetServersForSteamPipe();
        proxy = list.FirstOrDefault(x => x.UseAsProxy);
        foreach (uint app in owners.Values.Distinct())
        {
            servers[app] = list.Where(s => s.Type is "CDN" or "SteamCache" &&
                (s.AllowedAppIds.Length == 0 || s.AllowedAppIds.Contains(app))).OrderBy(s => s.WeightedLoad).Take(12).ToArray();
            if (servers[app].Length == 0) throw new IOException($"Steam returned no eligible content servers for app {app}.");
        }
    }

    async Task RequestKey(uint id, uint app, string label)
    {
        var result = await apps.GetDepotDecryptionKey(id, app);
        if (!Licenses.Confirmed(id, result.Result, result.DepotKey))
            throw new IOException($"{label} access denied. Sign in with an account that has access and retry.");
        keys[id] = result.DepotKey;
    }

    public async Task<Plan> Resolve(Game from, Game to, Action<string> status, CancellationToken token, bool full = false, ClientFiles? snapshot = null, FullInstall? layout = null)
    {
        if (!from.CanUpdateTo(to))
            throw new InvalidDataException("Only matching depots and explicitly added DLC are supported.");
        await Prepare(layout?.Owners ?? await DepotOwners(to, token));
        var byDepot = new Dictionary<uint, Entry[]>();
        var original = new List<Entry>();
        var target = new List<Entry>();
        var sizes = new Dictionary<uint, long>();
        var damaged = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, targetId) in to.Depots.OrderBy(d => d.Key))
        {
            token.ThrowIfCancellationRequested();
            if (to.Skips(id)) continue;
            uint app = owners[id];
            string label = app == from.App ? $"Depot {id}" : $"DLC {app} · depot {id}";
            status($"Resolving {label}");
            await RequestKey(id, app, label);
            Entry[]? files = null;
            if (!full && from.Depots.TryGetValue(id, out var gid))
            {
                var old = await Manifest(id, gid, from.Branch, token);
                original.AddRange(old);
                if (snapshot?.Lengths != null && from.Dlc?.GetValueOrDefault(id) > 0)
                    foreach (var file in old)
                    {
                        long length = snapshot.Length(file.Path);
                        if (length != file.Size) damaged[file.Path] = length;
                    }
                if (gid == targetId) files = old;
            }
            files ??= await Manifest(id, targetId, to.Branch, token);
            sizes.Add(id, files.Sum(f => f.Size));
            target.AddRange(files);
            if (layout != null) byDepot.Add(id, files);
        }
        status("Comparing manifests");
        try { return Plan.Create(from, to with { DepotSizes = to.Partial ? null : sizes }, original, target, damaged); }
        catch (InvalidDataException) when (full && layout != null && byDepot.Count > 1)
        {
            var choices = layout.Editions(to, byDepot, await ReadLicenses(token), out var conflict);
            if (choices.Length != 0) throw new EditionChoice(conflict, choices);
            throw;
        }
    }

    static string Cache(uint id, ulong gid) => Path.Combine(Store.Cache, $"{id}_{gid}.manifest");
    public static void ImportCache(uint id, ulong gid, byte[] bytes)
    {
        var m = DepotManifest.Deserialize(bytes);
        if (m.DepotID != id || m.ManifestGID != gid) throw new InvalidDataException($"Cached manifest mismatch for depot {id}.");
        if (!File.Exists(Cache(id, gid))) File.WriteAllBytes(Cache(id, gid), bytes);
    }

    async Task<Entry[]> Manifest(uint id, ulong gid, string branch, CancellationToken token)
    {
        string path = Cache(id, gid);
        DepotManifest? m = null;
        if (File.Exists(path))
        {
            try { m = DepotManifest.LoadFromFile(path); }
            catch (Exception) { m = null; }
        }
        if (m?.DepotID != id || m.ManifestGID != gid)
        {
            var code = await content.GetManifestRequestCode(id, owners[id], gid, branch);
            if (code == 0) throw new IOException($"Depot {id} manifest {gid} unavailable. Check entitlement or import a cached .jinfo.");
            try { m = await Fetch(id, (s, t) => cdn.DownloadManifestAsync(id, gid, code, s, keys[id], proxy, t), token); }
            catch (IOException) { throw new IOException($"Cannot retrieve depot {id} manifest {gid}. Check access or include a cached manifest."); }
            if (m.DepotID != id || m.ManifestGID != gid) throw new InvalidDataException($"Steam returned a different manifest for {id}.");
            m.SaveToFile(path + ".tmp");
            File.Move(path + ".tmp", path, true);
        }
        if (m.FilenamesEncrypted && !m.DecryptFilenames(keys[id])) throw new IOException($"Cannot decode depot {id} manifest {gid}.");
        return ManifestFiles.Read(m);
    }

    async Task<T> Fetch<T>(uint depot, Func<Cdn.Server, string?, Task<T>> request, CancellationToken token)
    {
        uint app = owners[depot];
        var eligible = servers[app];
        for (int attempt = 0; attempt < 4; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var server = eligible[(uint)Interlocked.Increment(ref position) % eligible.Length];
            var key = (depot, server.Host!);
            tokens.TryGetValue(key, out var auth);
            try
            {
                try { return await request(server, auth); }
                catch (SteamKitWebRequestException e) when (e.StatusCode == HttpStatusCode.Forbidden)
                {
                    var ticket = await content.GetCDNAuthToken(app, depot, server.Host!);
                    if (ticket.Result != EResult.OK) throw;
                    return await request(server, tokens[key] = ticket.Token);
                }
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                if (attempt < 3) await Task.Delay(400 << attempt, token);
            }
        }
        throw new IOException($"Steam CDN request failed for depot {depot} after four attempts.");
    }

    public async Task<byte[]> Download(Chunk c, CancellationToken token)
    {
        var data = new byte[c.Size];
        var chunk = new DepotManifest.ChunkData
        {
            ChunkID = Convert.FromHexString(c.Id),
            Checksum = c.Checksum,
            Offset = (ulong)c.Offset,
            CompressedLength = c.Compressed,
            UncompressedLength = (uint)c.Size
        };
        var count = await Fetch(c.Depot, (s, t) => cdn.DownloadDepotChunkAsync(c.Depot, chunk, s, data, keys[c.Depot], proxy, t), token);
        if (count != c.Size) throw new InvalidDataException($"Invalid chunk size in depot {c.Depot}.");
        return data;
    }

    public void Dispose()
    {
        client.Disconnect();
        stop.Cancel();
        cdn.Dispose();
    }
}
