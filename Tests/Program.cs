using SteamDelta;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var sandbox = Directory.CreateTempSubdirectory("sd-test-").FullName;
var apps = Path.Combine(sandbox, "steamapps");
var root = Directory.CreateDirectory(Path.Combine(apps, "common", "Example")).FullName;
int passed = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine("PASS  " + name);
    passed++;
}
void Reject(Action action, string name)
{
    try { action(); }
    catch (Exception e) when (e is IOException or InvalidDataException)
    { Check(true, name); return; }
    throw new Exception("Invalid input accepted: " + name);
}
string P(string name) => Path.Combine(root, name);
static string Id(string data) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(data)));
static Entry FileEntry(string path, string data) => new(path, data.Length,
    data.Select((c, i) => new Chunk(Id(c.ToString()), i, 1, 11, 1, SteamKit2.CDN.DepotChunk.AdlerHash([(byte)c]))).ToArray(), Convert.FromHexString(Id(data)));
try
{
    var acf = Path.Combine(apps, "appmanifest_100.acf");
    File.WriteAllText(acf, """
        "AppState" {
            "appid" "100" "name" "Example" "installdir" "Example"
            "buildid" "1002" "TargetBuildID" "1008" "LastOwner" "PRIVATE"
            "InstalledDepots" {
                "11" { "manifest" "18446744073709551111" }
                "12" { "manifest" "222" "dlcappid" "195" }
            }
            "SharedDepots" { "13" "300" }
            "MountedConfig" { "language" "english" }
            "BytesDownloaded" "42" "BytesToDownload" "500"
            "StagedDepots" { "11" { "manifest" "888" } }
        }
        """);
    var install = Installation.Find(root);
    var info = Path.Combine(sandbox, "example.jinfo");
    var cache = Directory.CreateDirectory(Path.Combine(sandbox, "depotcache")).FullName;
    var manifest = new SteamKit2.DepotManifest
    {
        DepotID = 12,
        ManifestGID = 222,
        CreationTime = DateTime.UtcNow,
        TotalUncompressedSize = 1,
        TotalCompressedSize = 16,
        Files = [new SteamKit2.DepotManifest.FileData
        {
            FileName="folder/sample",TotalSize=1,FileHash=Convert.FromHexString(Id("x")),
            Chunks=[new SteamKit2.DepotManifest.ChunkData
                {ChunkID=Convert.FromHexString(Id("x")),CompressedLength=16,UncompressedLength=1,Checksum=1234}]
        }]
    };
    manifest.SaveToFile(Path.Combine(cache, "12_222.manifest"));
    install.Export(info, true);
    Entry? entry = null;
    Info.Import(info, (id, gid, bytes) => entry = ManifestFiles.Read(SteamKit2.DepotManifest.Deserialize(bytes)).Single());
    Check(entry?.Path == "folder/sample" && entry.Chunks.Single() == new Chunk(Id("x"), 0, 1, 12, 16, 1234),
        "SteamKit binary manifest through optional .jinfo cache and server mapping");
    var sourceGame = Info.Import(info);
    Check(Installation.Find(acf).Game.Matches(sourceGame) && sourceGame.Build == 1002 && install.PendingBuild == 1008 && sourceGame.Depots[11] == 18446744073709551111UL &&
        sourceGame.Dlc![12] == 195 && sourceGame.Shared![13] == 300 && !File.ReadAllText(info).Contains("PRIVATE"), "Installed ACF and private-field exclusion");
    Check(sourceGame.PendingTarget() == null, "Partial staged IDs are never guessed");
    var originalAcf = File.ReadAllText(acf);
    File.WriteAllText(acf, originalAcf.Replace("\"manifest\" \"888\" }", "\"manifest\" \"888\" } \"12\" { \"manifest\" \"999\" }"));
    var queuedFile = Path.Combine(sandbox, "queued.jinfo");
    Installation.Find(acf).Export(queuedFile, false);
    var queued = Info.Import(queuedFile);
    Check(queued.Matches(sourceGame) && queued.PendingTarget() is { Build: 1008 } target && target.Depots[11] == 888 && target.Depots[12] == 999,
        "Exact staged target round trips separately from installed manifests");
    ClientFiles? snapshot = null;
    Info.Import(queuedFile, snapshot: x => snapshot = x);
    Check(snapshot?.PendingDlc.SequenceEqual(new uint[] { 195 }) == true && snapshot.Lengths?.Count == 0,
        "Staged installed DLC exported independently of manifest cache");
    var queuedAcf = File.ReadAllText(acf);
    var stagedDlc = originalAcf.Replace("\"11\" { \"manifest\" \"888\" }", "\"17\" { \"manifest\" \"777\" \"dlcappid\" \"196\" }");
    File.WriteAllText(acf, stagedDlc);
    File.WriteAllText(P("private-file.dat"), "private data");
    var filesInfo = Path.Combine(sandbox, "file-sizes.jinfo");
    Installation.Find(acf).Export(filesInfo, false);
    ClientFiles? sizes = null;
    Info.Import(filesInfo, snapshot: x => sizes = x);
    Check(sizes?.Length("PRIVATE-FILE.dat") == 12 && sizes.Length("absent") == -1 &&
        sizes.PendingDlc.SequenceEqual(new uint[] { 196 }) &&
        !File.ReadAllText(filesInfo).Contains("private-file") && !File.ReadAllText(filesInfo).Contains("private data"),
        "Export carries staged additions and case-insensitive lengths without plaintext names or contents");
    var brokenFiles = File.ReadAllBytes(filesInfo);
    brokenFiles[^1] ^= 1;
    File.WriteAllBytes(filesInfo, brokenFiles);
    Reject(() => Info.Import(filesInfo), "Damaged DLC file list refused");
    File.Delete(P("private-file.dat"));
    File.WriteAllText(acf, queuedAcf);
    var stale = queued.PendingTarget()!;
    var currentTarget = stale with { Depots = new() { { 11, 123 }, { 12, 456 } } };
    Check(Catalog.ResolvePending(stale, currentTarget).Matches(currentTarget),
        "Live manifests override stale staging with the same build number");
    Reject(() => Catalog.ResolvePending(stale, currentTarget with { Build = 1009 }),
        "Changed live build requires an explicit new target");
    Reject(() => Catalog.CheckPinned(stale, currentTarget), "Same build with wrong manifests cannot be reused for repair");
    Catalog.CheckPinned(currentTarget, currentTarget);
    Check(Installation.Find(acf).TargetWarning(stale) == null && Installation.Find(acf).TargetWarning(currentTarget) != null,
        "Complete staging is compared by manifest, not just build");
    Check(install.Staging.Count == 1 && install.TargetWarning(stale) == null && install.TargetWarning(currentTarget) != null,
        "Partial staging exposes conflicting manifest without inventing a target");
    Check(install.TargetWarning(stale with { Build = 1009 }) != null, "Pending build mismatch remains visible");
    File.WriteAllText(acf, originalAcf);
    var to = sourceGame with { Build = 1006, Depots = new() { { 11, 123 }, { 12, 789 } } };
    var before = new Dictionary<string, string> { ["a"] = "abc", ["b"] = "def", ["same"] = "gh", ["old"] = "ij", ["gone"] = "k", ["grow"] = "lm", ["shrink"] = "nop" };
    var after = new Dictionary<string, string> { ["a"] = "fed", ["b"] = "bac", ["same"] = "gh", ["sub/moved"] = "ij", ["new"] = "XXh", ["grow"] = "lYm", ["shrink"] = "o", ["empty"] = "" };
    foreach (var (name, data) in before) File.WriteAllText(P(name), data);
    File.WriteAllText(P("mod.ini"), "local");
    var old = before.Select(x => FileEntry(x.Key, x.Value)).ToArray();
    var next = after.Select(x => FileEntry(x.Key, x.Value)).ToArray();
    var plan = Plan.Create(sourceGame, to, old, next.Append(FileEntry("same", "gh")));
    Check(plan.Missing.Length == 2 && plan.Payload == 2 && !plan.Files.Single(x => x.Path == "same").Rewrite, "Unique download set and identical overlapping depots");
    Reject(() => Plan.Create(sourceGame, to, old, next.Append(FileEntry("same", "zz"))), "Conflicting depots");
    var cycle = Plan.Create(sourceGame, to, old.Take(2), next.Take(2));
    Check(cycle.Peak == 6 && cycle.Steps[1].Commit == false, "Cycle staging and peak space");
    var patch = Path.Combine(sandbox, "example.jpatch");
    var counts = new Dictionary<string, int>();
    Task<byte[]> Fetch(Chunk c, CancellationToken token)
    {
        counts[c.Id] = counts.GetValueOrDefault(c.Id) + 1;
        return Task.FromResult(new[] { (byte)(c.Id == Id("X") ? 'X' : 'Y') });
    }
    using var cancel = new CancellationTokenSource();
    try { await Package.Write(plan, patch, 1, Fetch, m => { if (m.Done == 1) cancel.Cancel(); }, cancel.Token); }
    catch (OperationCanceledException) { }
    Check(!File.Exists(patch) && File.Exists(patch + ".partial"), "Interrupted output is partial");
    try
    {
        await Package.Write(plan with { To = to with { Build = 1007 } }, patch, 1, Fetch, _ => { }, default);
        throw new Exception("Stale target accepted.");
    }
    catch (InvalidDataException) { Check(true, "Reject altered resume target"); }
    await Package.Write(plan, patch, 2, Fetch, _ => { }, default);
    Check(counts.Count == 2 && counts.Values.All(n => n == 1), "Resume avoids repeat downloads");
    using var pkg = new Package(patch);
    pkg.Verify(_ => { }, default);
    Check(pkg.Plan.To.Build == 1006 && pkg.Plan.From.Matches(sourceGame), "Non-consecutive builds and package verification");
    Reject(() => Apply.Check(pkg.Plan, root, to, long.MaxValue), "Wrong baseline");
    Reject(() => Apply.Check(pkg.Plan, root, sourceGame, 0), "Insufficient space");
    File.WriteAllText(P("new"), "local");
    Reject(() => Apply.Check(pkg.Plan, root, sourceGame, long.MaxValue), "Unmanaged file collision");
    File.Delete(P("new"));
    if (!OperatingSystem.IsWindows())
    {
        Directory.CreateSymbolicLink(P("sub"), sandbox);
        Reject(() => Apply.Check(pkg.Plan, root, sourceGame, long.MaxValue), "Symlink traversal");
        Directory.Delete(P("sub"));
    }
    File.WriteAllText(P("b"), "a");
    Reject(() => Apply.Check(pkg.Plan, root, sourceGame, long.MaxValue), "Short source file");
    File.WriteAllText(P("b"), "def");
    Apply.Run(pkg, root, sourceGame, _ => { }, default);
    Check(after.All(x => File.ReadAllText(P(x.Key)) == x.Value) && !File.Exists(P("gone")) && !File.Exists(P("old")) &&
        File.ReadAllText(P("mod.ini")) == "local" && !Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Any(),
        "Byte-exact reconstruction, growth, shrink, reorder, cross-file cycle, rename, delete, empty and mod preservation");
    var bad = Path.Combine(sandbox, "bad.jpatch");
    var bytes = File.ReadAllBytes(patch);
    File.WriteAllBytes(bad, bytes[..^5]);
    Reject(() => new Package(bad).Dispose(), "Truncated package");
    bytes[^37] ^= 1;
    File.WriteAllBytes(bad, bytes);
    Reject(() => { using var p = new Package(bad); p.Verify(_ => { }, default); }, "Payload damage");
    bytes[50] ^= 1;
    File.WriteAllBytes(bad, bytes);
    Reject(() => new Package(bad).Dispose(), "Index damage");
    foreach (string name in new[] { "../bad", "C:/evil", @"..\x", "//host/path", "con.txt", "ok/aux ", "name:stream", "a//b", "NUL", "ab~1" })
        Reject(() => Safe.Relative(name), "Reject " + name);
    const long large = 6L << 30;
    Plan Range(Piece p) => new(sourceGame, to, [new("huge", large, 1, true, [p], Convert.FromHexString(Id("x")))], []);
    Reject(() => Range(new(0, large, 1)).Validate(), "Out of range 64-bit offset");
    Reject(() => Range(new(-1, 0, 1)).Validate(), "Missing payload reference");
    Reject(() => Range(new(1, 0, 1)).Validate(), "Bad source index");
    var largePatch = Path.Combine(sandbox, "large.jpatch");
    await Package.Write(Range(new(0, large - 1, 1)), largePatch, 1, Fetch, _ => { }, default);
    using var big = new Package(largePatch);
    Check(big.Plan.Files[0].Parts[0].Offset == large - 1 && big.Plan.Files[0].Before == large, "64-bit package roundtrip without large fixtures");
    // Build an actual v1 header with no payload, independent of the new writer.
    var legacy = Path.Combine(sandbox, "legacy.jpatch");
    using (var index = new MemoryStream())
    using (var writer = new BinaryWriter(index))
    {
        foreach (var header in new[] { sourceGame, to })
        {
            var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(header);
            writer.Write(json.Length); writer.Write(json);
        }
        writer.Write(0L); writer.Write(0); writer.Write(1);
        writer.Write(4); writer.Write("same"u8);
        writer.Write(2L); writer.Write(2L); writer.Write(false); writer.Write(0);
        using var v1 = new BinaryWriter(File.Create(legacy));
        v1.Write("JPTC"u8); v1.Write(1); v1.Write((int)index.Length);
        v1.Write(SHA256.HashData(index.ToArray())); v1.Write(index.ToArray()); v1.Write("DONE"u8);
    }
    using var originalPackage = new Package(legacy);
    Check(originalPackage.Plan.To.Matches(to) && originalPackage.Version == 1, "Legacy target manifest IDs remain readable");
    Reject(() => Apply.Run(originalPackage, root, sourceGame, _ => { }, default), "Legacy unchecked installation refused");

    var checkFile = Path.Combine(sandbox, "game.jcheck");
    Package.WriteChecks(Plan.Create(to, to, next, next), checkFile);
    using var checks = new Package(checkFile);
    Apply.VerifyTarget(checks, root, sourceGame, _ => { }, default);
    Check(checks.Checklist && !checks.CanApply && checks.Plan.Payload == 0, "Portable checks work with an old installed build in Steam");
    File.WriteAllText(P("same"), "qq");
    Reject(() => Apply.VerifyTarget(checks, root, sourceGame, _ => { }, default), "Same-size damage detected during read-only verification");
    Check(File.ReadAllText(P("same")) == "qq", "Diagnostics leave local files alone");
    var badReuse = Plan.Create(sourceGame, to, [FileEntry("same", "gh")], [FileEntry("same", "hg")]);
    var guardPatch = Path.Combine(sandbox, "guard.jpatch");
    await Package.Write(badReuse, guardPatch, 1, Fetch, _ => { }, default);
    using var guarded = new Package(guardPatch);
    Reject(() => Apply.Run(guarded, root, sourceGame, _ => { }, default), "Wrong original bytes cannot pass output verification");
    Check(File.ReadAllText(P("same")) == "qq" && !Directory.EnumerateFiles(root, "*.tmp").Any(), "Hash failure leaves current original intact");
    File.WriteAllText(P("same"), "gh");
    Apply.Run(guarded, root, sourceGame, _ => { }, default);
    Check(File.ReadAllText(P("same")) == "hg", "Successful in-stream hash check on reordered chunks");

    var clean = Path.Combine(sandbox, "clean");
    var layout = new Dictionary<string, string> { { "a.bin", "ABCAC" }, { "data/b.bin", "BAZ" }, { "data/empty", "" } };
    var full = Plan.Create(to, to, [], layout.Select(x => FileEntry(x.Key, x.Value)));
    var fetched = new List<string>();
    Task<byte[]> Get(Chunk c, CancellationToken ct)
    {
        fetched.Add(c.Id);
        return Task.FromResult(new[] { (byte)"ABCZ".Single(x => Id(x.ToString()) == c.Id) });
    }
    using var pause = new CancellationTokenSource();
    try { await CleanDownload.Run(full, clean, 1, Get, m => { if (m.Done == 2) pause.Cancel(); }, pause.Token); }
    catch (OperationCanceledException) { }
    Check(!Directory.Exists(clean) && fetched.Count == 2, "Interrupted full download stays staged");
    await CleanDownload.Run(full, clean, 3, Get, _ => { }, default);
    Check(fetched.Distinct().Count() == 4 && fetched.Count == 4 && layout.All(f => File.ReadAllText(Path.Combine(clean, f.Key)) == f.Value) &&
        Directory.GetFiles(clean, "*", SearchOption.AllDirectories).Length == 3, "Resumed clean folder, exact bytes and unique downloads");
    try { await CleanDownload.Run(full, clean, 2, Get, _ => { }, default); throw new Exception("Overwrote game"); }
    catch (IOException) { Check(true, "Full downloads refuse an existing destination"); }
    var wrong = Path.Combine(sandbox, "wrong");
    try { await CleanDownload.Run(full, wrong, 1, (_, _) => Task.FromResult(new byte[] { 1 }), _ => { }, default); throw new Exception("Published corruption"); }
    catch (InvalidDataException) { Check(!Directory.Exists(wrong), "Full files verified before publishing"); }
    var metadata = SteamKit2.KeyValue.LoadFromString("""
    "appinfo" {
      "common" {"name" "Synthetic"}
      "depots" {
        "branches" { "public" {"buildid" "99"} }
        "11" { "manifests" {"public" {"gid" "123"}} }
        "12" { "config" {"oslist" "windows" "language" "english"} "manifests" {"public" {"gid" "456"}} }
        "13" { "config" {"oslist" "linux"} }
        "14" { "config" {"language" "german"} }
        "15" { "dlcappid" "88" }
        "16" { "sharedinstall" "1" }
      }
    }
    """)!;
    var win = Catalog.WindowsGame(100, metadata, "english");
    Check(win.Depots.Count == 2 && win.Depots[12] == 456 && win.Build == 99, "Windows base depot and language filtering");
    var dlcBase = SteamKit2.KeyValue.LoadFromString("""
        "appinfo" {
            "extended" { "listofdlc" "195,196,197" }
            "depots" {
                "branches" { "public" { "buildid" "1010" } }
                "11" { "manifests" { "public" { "gid" "123" } } }
                "17" { "dlcappid" "196" "manifests" { "public" { "gid" "777" } } }
                "18" { "dlcappid" "197" "manifests" { "public" { "gid" "888" } } }
            }
        }
        """)!;
    var dlcProduct = SteamKit2.KeyValue.LoadFromString("""
        "appinfo" {
            "common" { "parent" "100" }
            "depots" {
                "branches" { "public" { "buildid" "35" } }
                "12" { "dlcappid" "195" "manifests" { "public" { "gid" "222" } } }
                "14" { "dlcappid" "195" "manifests" { "public" { "gid" "18446744073709551112" } } }
                "15" { "dlcappid" "195" "manifests" { "public" { "gid" "555" } } }
            }
        }
        """)!;
    var installedSet = sourceGame with
    {
        Depots = new() { [11] = 100, [12] = 222, [14] = 333, [17] = 444 },
        Dlc = new() { [12] = 195, [14] = 195, [17] = 196 }
    };
    var productsRead = new List<uint>();
    Task<SteamKit2.KeyValue> Lookup(uint appId)
    {
        productsRead.Add(appId);
        return Task.FromResult(appId switch
        {
            100 => dlcBase,
            195 => dlcProduct,
            _ => throw new Exception("Unexpected DLC lookup")
        });
    }
    var resolvedDlc = await Catalog.Installed(installedSet, Lookup);
    Check(productsRead.SequenceEqual(new uint[] { 100, 195 }), "Only installed separate DLC queried, once per app");
    Check(resolvedDlc.Target.Build == 1010 && resolvedDlc.Target.Depots.Count == 4 &&
        resolvedDlc.Target.Depots[11] == 123 && resolvedDlc.Target.Depots[12] == 222 &&
        resolvedDlc.Target.Depots[14] == 18446744073709551112UL && resolvedDlc.Target.Depots[17] == 777,
        "DLC manifests retain exact installed set, base build and unsigned IDs");
    Check(resolvedDlc.Owners[11] == 100 && resolvedDlc.Owners[12] == 195 && resolvedDlc.Owners[14] == 195 &&
        resolvedDlc.Owners[17] == 100, "DLC requests use the product hosting each depot");
    Reject(() => Catalog.Installed(installedSet with { Dlc = null }, Lookup).GetAwaiter().GetResult(),
        "Missing depot without DLC mapping is never guessed or omitted");
    var grants = new Licenses();
    grants.Read(SteamKit2.KeyValue.LoadFromString("""
        "package" { "appids" { "0" "195" "1" "196" } "depotids" { "0" "12" } }
        """)!);
    var variants = SteamKit2.KeyValue.LoadFromString("""
        "appinfo" {
            "common" { "name" "Download Example" }
            "config" { "installdir" "CompactName" }
            "extended" { "listofdlc" "195" }
            "depots" {
                "branches" { "public" { "buildid" "1010" } }
                "11" { "manifests" { "public" { "gid" "123" } } }
                "16" { "manifests" { "public" { "gid" "125" } } }
                "17" { "manifests" { "public" { "gid" "126" } } }
                "21" { "depotfromapp" "300" "sharedinstall" "1" "config" { "oslist" "windows" } }
            }
        }
        """)!;
    var edition = new Licenses();
    edition.Read(SteamKit2.KeyValue.LoadFromString("""
        "package" { "appids" { "0" "100" "1" "195" } "depotids" { "0" "11" "1" "12" } }
        """)!);
    var appGrant = new Licenses();
    appGrant.Read(SteamKit2.KeyValue.LoadFromString(""" "package" { "appids" { "0" "100" } } """)!);
    var probed = await FullInstall.Select(100, "english", variants, appGrant, [], Lookup,
        (id, owner) => Task.FromResult(owner == 100 && id == 16));
    Check(probed.Game.Depots.Keys.SequenceEqual(new uint[] { 16 }) && probed.Layout.Excluded.Length == 2,
        "App-only licenses use individual Steam access checks for alternate depots");
    Reject(() => FullInstall.Select(100, "english", variants, appGrant, [], Lookup,
        (_, _) => Task.FromResult(false)).GetAwaiter().GetResult(), "All denied depots stop the export");
    Reject(() => FullInstall.Select(100, "english", variants, appGrant, [], Lookup,
        (id, _) => id == 16 ? throw new IOException("Timeout") : Task.FromResult(true)).GetAwaiter().GetResult(),
        "Transient access errors never silently remove a depot");
    var standard = await FullInstall.Select(100, "english", variants, edition, [], Lookup);
    // Eligibility must be established before validating public manifests.
    var hidden = SteamKit2.KeyValue.LoadFromString("""
        "appinfo" {
            "common" { "name" "Three editions" }
            "config" { "installdir" "Three Editions" }
            "depots" {
                "branches" { "public" { "buildid" "77" } }
                "11" { "manifests" { "public" { "gid" "123" } } }
                "16" { }
                "17" { "manifests" { "public" { "gid" "126" } } }
            }
        }
        """)!;
    var filtered = await FullInstall.Select(100, "english", hidden, edition, [], Lookup);
    Check(filtered.Game.Depots.Keys.SequenceEqual([11u]) && filtered.Layout.Excluded.Contains(16u),
        "An inaccessible alternative without a public manifest cannot block the licensed edition");
    Check(standard.Game.Depots.Keys.SequenceEqual(new uint[] { 11 }) && standard.Game.Shared![21] == 300 &&
        standard.Layout.Folder == "CompactName", "Full download filters base editions and records shared dependencies");
    var plus = await FullInstall.Select(100, "english", variants, edition, [195], Lookup);
    Check(plus.Game.Depots.Count == 2 && plus.Game.Dlc![12] == 195 && plus.Layout.Owners[12] == 195 &&
        plus.Layout.Excluded.ToHashSet().SetEquals([14u, 15u, 16u, 17u]), "Separate DLC respects the licensed edition of each product");
    var restart = JsonSerializer.Deserialize<Job>(JsonSerializer.Serialize(new Job(plus.Game, plus.Game, "test")
        { Full = true, Layout = plus.Layout }))!;
    Check(restart.Layout!.Owners[12] == 195 && restart.Layout.Owners[11] == 100, "Queued full download keeps pinned owner routes");
    Reject(() => FullInstall.Select(100, "english", variants, new Licenses(), [195], Lookup).GetAwaiter().GetResult(),
        "No DLC export without a grant");
    var acfApp = plus.Game with { DepotSizes = new() { [11] = 1, [12] = 1 }, Name = "Example \"Test\"" };
    var addon = FileEntry("extra.dat", "B");
    var bundlePlan = Plan.Create(plus.Game, acfApp, [], [FileEntry("game.dat", "A"),
        addon with { Chunks = [addon.Chunks[0] with { Depot = 12 }] }]);
    var pendingDir = Path.Combine(sandbox, "pending-export");
    var pendingFile = plus.Layout.Write(bundlePlan, pendingDir);
    var pendingKv = SteamKit2.KeyValue.LoadFromString(File.ReadAllText(pendingFile))!;
    Check(pendingKv["buildid"].Value == "0" && pendingKv["InstalledDepots"].Children.Count == 0 &&
        pendingKv["TargetBuildID"].Value == "1010" && pendingKv["StagedDepots"]["11"]["manifest"].Value == "123" &&
        pendingKv["DlcDownloads"]["195"]["BytesToDownload"].Value == "1" && pendingKv["BytesToDownload"].Value == "2",
        "Standalone ACF contains download targets without claiming installed files");
    Reject(() => plus.Layout.Write(bundlePlan, pendingDir), "ACF export cannot overwrite existing Steam records");
    var exportApps = Path.Combine(sandbox, "bundle", "steamapps");
    var exportFolder = Path.Combine(exportApps, "common", plus.Layout.Folder);
    Directory.CreateDirectory(Path.GetDirectoryName(exportFolder)!);
    var verifiedBundle = await CleanDownload.Run(bundlePlan, exportFolder, 1, Get, _ => { }, default);
    var acfExport = plus.Layout.Write(bundlePlan, exportApps, verifiedBundle);
    var parsed = Installation.Find(exportFolder);
    Check(parsed.Game.Matches(plus.Game) && parsed.Game.Name == acfApp.Name && parsed.Game.Dlc![12] == 195 &&
        parsed.Game.Shared![21] == 300 && parsed.Game.Language == "english" && parsed.PendingBuild == 0 &&
        File.ReadAllText(Path.Combine(exportFolder, "extra.dat")) == "B" && !File.ReadAllText(acfExport).Contains("LastOwner"),
        "Verified game and generated ACF round trip through the offline Client with DLC and shared depots");
    Reject(() => (plus.Layout with { Folder = "../unsafe" }).Write(bundlePlan, exportApps, verifiedBundle),
        "Unsafe install folder refused");
    // The full game and later installed-set checks use the same license policy.
    static Licenses Packages(params string[] records)
    {
        var result = new Licenses();
        foreach (var record in records) result.Read(SteamKit2.KeyValue.LoadFromString("\"package\" { " + record + " }")!);
        return result;
    }
    Check(Licenses.Active(0) && !Licenses.Active(SteamKit2.ELicenseFlags.CancelledByUser) &&
        !Licenses.Active(SteamKit2.ELicenseFlags.Pending | SteamKit2.ELicenseFlags.Expired),
        "Inactive Steam licenses are excluded from package lookup");
    const string firstGrant = """ "appids" {"0" "100"} "depotids" {"0" "11"} """;
    const string secondGrant = """ "appids" {"0" "100"} "depotids" {"0" "17"} """;
    var split = Packages(firstGrant, secondGrant);
    var multi = await FullInstall.Select(100, "english", hidden, split, [], Lookup);
    Check(multi.Game.Depots.Keys.ToHashSet().SetEquals([11u, 17u]) && multi.Layout.Excluded.SequenceEqual([16u]),
        "Different packages can supply complementary parts of the same installation");
    Reject(() => FullInstall.Select(100, "english", hidden, appGrant, [], Lookup,
        (_, _) => Task.FromResult(true)).GetAwaiter().GetResult(), "An accessible required depot without a manifest blocks the entire plan");
    Reject(() => FullInstall.Select(100, "english", hidden, appGrant, [], Lookup).GetAwaiter().GetResult(),
        "An app grant cannot replace a depot check");
    var probes = new List<uint>();
    Task<bool> Probe(uint id, uint owner)
    {
        probes.Add(id);
        return Task.FromResult(owner == 100 && id == 17);
    }
    var incomplete = Packages(firstGrant);
    incomplete.Complete = false;
    var supplemented = await FullInstall.Select(100, "english", hidden, incomplete, [], Lookup, Probe);
    Check(supplemented.Game.Matches(multi.Game) && probes.ToHashSet().SetEquals([16u, 17u]),
        "A partial package response probes all unresolved depots and keeps confirmed grants");
    Reject(() => FullInstall.Select(100, "english", hidden, incomplete, [], Lookup,
        (id, _) => id == 17 ? throw new IOException("Service unavailable") : Task.FromResult(false)).GetAwaiter().GetResult(),
        "An incomplete response plus a temporary failure cannot shrink the plan");
    var mixedGrants = Packages(firstGrant, """ "appids" {"0" "100"} """);
    Check((await FullInstall.Select(100, "english", hidden, mixedGrants, [], Lookup, Probe)).Game.Matches(multi.Game),
        "App-only and explicit grants can coexist");
    Check(!Licenses.Confirmed(11, SteamKit2.EResult.AccessDenied, null), "Only a definite rejection excludes an unresolved depot");
    Reject(() => Licenses.Confirmed(11, SteamKit2.EResult.Timeout, null), "A Steam timeout is retryable, never a denial");
    Reject(() => Licenses.Confirmed(11, SteamKit2.EResult.OK, []), "An empty Steam key cannot establish entitlement");

    var windows = SteamKit2.KeyValue.LoadFromString("""
        "appinfo" {
            "common" {"name" "Display title"}
            "config" {"installdir" "Édition x64"}
            "depots" {
                "branches" { "public" {"buildid" "31"} }
                "11" { "config" {"oslist" "linux, Windows" "language" "english" "osarch" "64"} "manifests" {"public" {"gid" "45"}} }
                "12" { "config" {"osarch" "32"} }
                "13" { "config" {"oslist" "macos"} }
                "14" { "config" {"language" "german"} }
                "15" { "optional" "1" }
                "16" { "config" {"lowviolence" "1"} }
                "17" { "sharedinstall" "1" "depotfromapp" "300" }
                "18" { "sharedinstall" "1" "depotfromapp" "300" "config" {"oslist" "linux"} }
                "19" { "dlcappid" "200" "sharedinstall" "1" "depotfromapp" "300" }
                "20" { "dlcappid" "200" "manifests" {"public" {"gid" "50"}} }
                "21" { "dlcappid" "200" }
            }
        }
        """)!;
    probes.Clear();
    var windowsOnly = await FullInstall.Select(100, "english", windows, appGrant, [], Lookup,
        (id, _) => { probes.Add(id); return Task.FromResult(true); });
    Check(probes.SequenceEqual([11u]) && windowsOnly.Game.Dlc!.Count == 0 && windowsOnly.Layout.Folder == "Édition x64",
        "Windows x64, language, optional content and base-only filters precede license probes");
    Check(windowsOnly.Game.Shared!.Single() is { Key: 17, Value: 300 }, "Only relevant Windows prerequisites are referenced");
    var withAddon = Packages(firstGrant, """ "appids" {"0" "200"} "depotids" {"0" "20"} """);
    Check(Catalog.Describe(windowsOnly.Game, windows, 200, null, withAddon, clean: true).CanAdd,
        "An unavailable alternative does not disable a licensed DLC in the full-game picker");
    var addonInstall = await FullInstall.Select(100, "english", windows, withAddon, [200], Lookup);
    Check(addonInstall.Game.Depots.Count == 2 && addonInstall.Game.Dlc![20] == 200 &&
        addonInstall.Layout.Owners[20] == 100 && addonInstall.Layout.Excluded.Contains(21u) && addonInstall.Game.Shared![19] == 300,
        "An inaccessible inline DLC variant does not block the selected DLC or its shared dependency");
    Reject(() => FullInstall.Select(100, "english", windows, split, [200], Lookup).GetAwaiter().GetResult(),
        "An unlicensed DLC is rejected even with licensed base depots");
    var allAddon = Packages(firstGrant, """ "appids" {"0" "200"} "depotids" {"0" "20" "1" "21"} """);
    Reject(() => FullInstall.Select(100, "english", windows, allAddon, [200],
        _ => Task.FromResult(SteamKit2.KeyValue.LoadFromString(""" "appinfo" { "common" { "parent" "100" } } """)!)).GetAwaiter().GetResult(),
        "A required inline DLC manifest cannot disappear when another is valid");

    Entry ForDepot(uint id, string path, string data)
    {
        var entry = FileEntry(path, data);
        return entry with { Chunks = entry.Chunks.Select(c => c with { Depot = id }).ToArray() };
    }
    var collision = new Dictionary<uint, Entry[]>
    {
        [11] = [ForDepot(11, "game.exe", "A")],
        [17] = [ForDepot(17, "GAME.exe", "B")]
    };
    var choices = multi.Layout.Editions(multi.Game, collision, split, out var reason);
    Check(choices.Length == 2 && choices.All(c => c.Plan.To.Depots.Count == 1 && c.Layout.Owners.Count == 1) &&
        choices.Select(c => c.Layout.Alternative).ToHashSet().SetEquals([11u, 17u]) && reason.Contains("17"),
        "Conflicting licensed editions require an explicit choice of complete plans");
    var singlePackage = Packages(""" "appids" {"0" "100"} "depotids" {"0" "11" "1" "17"} """);
    Reject(() => multi.Layout.Editions(multi.Game, collision, singlePackage, out _),
        "Conflicting files inside one grant cannot be resolved by silently dropping content");
    Check(multi.Layout.Editions(multi.Game, new() { [11] = collision[11], [17] = [ForDepot(17, "data", "B")] }, split, out _).Length == 0,
        "Equal-size nonconflicting depots are complementary, not inferred editions");
    Task<Plan> UnexpectedResolution(Game game, FullInstall layout) => throw new Exception("Unexpected manifest request");
    await FullInstall.ReviewAdditional(choices[0].Plan.From, hidden, split, Probe, (_, _) => throw new EditionChoice(reason, choices));
    Check(true, "A reviewed edition remains eligible after an installed-set recheck");
    Reject(() => FullInstall.ReviewAdditional(filtered.Game, hidden, singlePackage, Probe, UnexpectedResolution).GetAwaiter().GetResult(),
        "An additional licensed base depot still blocks automatic updates");

    var legacyQueuePath = Path.Combine(sandbox, "legacy-queue.json");
    File.WriteAllText(legacyQueuePath, """
        {"Queue":[{"Full":true,"State":"Paused","Output":"legacy",
        "Source":{"App":100,"Build":99,"Name":"Example","Depots":{"11":123}},
        "Target":{"App":100,"Build":99,"Name":"Example","Depots":{"11":123}},
        "Layout":{"Folder":"Example","Owners":{"11":100},"Excluded":[16,17]}}]}
        """);
    var legacyJob = Store.Load(legacyQueuePath).Queue.Single();
    Check(legacyJob.Layout is { Alternative: null } && legacyJob.Layout.Owners[11] == 100 &&
        legacyJob.Target.Depots[11] == 123 && legacyJob.State == "Paused", "A 1.2.7 queued full game retains pinned manifests and owner routes");
    var pendingText = File.ReadAllText(pendingFile);
    Check(pendingKv["SizeOnDisk"].Value == "0" && pendingKv["BytesDownloaded"].Value == "0" &&
        (pendingKv["StateFlags"].AsUnsignedInteger() & 4) == 0 && !Directory.Exists(Path.Combine(pendingDir, "common")) &&
        !pendingText.Contains("LastOwner"), "Pending ACF has no installed flag, private fields, game folder or downloaded bytes");
    var installedKv = SteamKit2.KeyValue.LoadFromString(File.ReadAllText(acfExport))!;
    Check(installedKv["SizeOnDisk"].Value == "2" && installedKv["InstalledDepots"]["12"]["size"].Value == "1" &&
        installedKv["StateFlags"].Value == "4" && installedKv["TargetBuildID"].Value == "0" &&
        installedKv["StagedDepots"].Children.Count == 0, "Completed ACF records verified logical bytes and clears staged state");
    Reject(() => plus.Layout.Write(bundlePlan, exportApps, verifiedBundle), "Completed ACF refuses an existing record");
    Reject(() => plus.Layout.Write(bundlePlan, pendingDir, verifiedBundle), "Completion evidence cannot be reused in another folder");
    Reject(() => plus.Layout.CheckDestination(exportFolder, 100), "A queued download rechecks the final destination before starting");

    var exportInfo = Path.Combine(sandbox, "verified.jinfo");
    parsed.Export(exportInfo, false);
    var exported = Info.Import(exportInfo);
    var nextCheck = await Catalog.Installed(exported, id => id == 100 ? Task.FromResult(variants) : Lookup(id),
        reviewAdditional: (game, parent) => FullInstall.ReviewAdditional(game, parent, edition, Probe, UnexpectedResolution));
    Check(exported.Matches(plus.Game) && nextCheck.Target.Matches(exported) && nextCheck.Owners[12] == 195,
        "Client export and the next Server lookup ignore inaccessible base editions and keep DLC routes");
    var verifiedChecklist = Path.Combine(sandbox, "verified.jcheck");
    Package.WriteChecks(bundlePlan, verifiedChecklist);
    using (var generatedChecks = new Package(verifiedChecklist))
    {
        File.WriteAllText(Path.Combine(exportFolder, "game.dat"), "Z");
        var damage = Repair.Scan(generatedChecks, exportFolder, exported, _ => { }, default);
        Check(damage.Changed == 1 && damage.Request != null, "A generated installation detects same-size damage against its checklist");
        var generatedRepairPath = Path.Combine(sandbox, "verified.jrepair");
        damage.Request!.Save(generatedRepairPath);
        var task = Job.LoadRepair(generatedRepairPath, sandbox);
        await Package.Write(task.Repair!.Build(bundlePlan), task.Output, 1, Get, _ => { }, default);
        using var generatedPatch = new Package(task.Output);
        Apply.Run(generatedPatch, exportFolder, exported, _ => { }, default);
        Check(Repair.Scan(generatedChecks, exportFolder, exported, _ => { }, default).Problems.Count == 0,
            "Generated installation passes after a repair request, patch and complete rescan");
    }
    var queuedPath = Path.Combine(sandbox, "Édition test", "steamapps", "common", plus.Layout.Folder);
    string queuedApps = plus.Layout.CheckDestination(queuedPath, 100);
    var storePath = Path.Combine(sandbox, "server.json");
    var transfer = new Job(plus.Game, plus.Game, queuedPath) { Full = true, Layout = plus.Layout, State = "Active" };
    new Store { Queue = [transfer] }.Save(storePath);
    using var stopTransfer = new CancellationTokenSource();
    try { await CleanDownload.Run(bundlePlan, queuedPath, 1, Get, _ => stopTransfer.Cancel(), stopTransfer.Token); }
    catch (OperationCanceledException) { }
    var resumed = Store.Load(storePath).Queue.Single();
    Check(resumed is { Full: true, State: "Paused" } && resumed.Target.Matches(plus.Game) &&
        resumed.Layout!.Owners[12] == 195 && !File.Exists(Path.Combine(queuedApps, "appmanifest_100.acf")),
        "Interrupted full job reloads paused with pinned routes and no installed ACF");
    var beforeFetch = fetched.Count;
    var verifiedResume = await CleanDownload.Run(bundlePlan, resumed.Output, 1, Get, _ => { }, default);
    resumed.Layout!.Write(bundlePlan, queuedApps, verifiedResume);
    Check(fetched.Count == beforeFetch + 1 && Installation.Find(queuedPath).Game.Matches(plus.Game),
        "Restart reuses verified bytes and publishes a readable steamapps tree");
    var protectedPath = Path.Combine(sandbox, "protected", "steamapps", "common", plus.Layout.Folder);
    var protectedApps = Directory.CreateDirectory(plus.Layout.CheckDestination(protectedPath, 100)).FullName;
    File.WriteAllText(Path.Combine(protectedApps, "appmanifest_100.acf"), "keep");
    Reject(() => plus.Layout.CheckDestination(protectedPath, 100), "An appmanifest created after queueing blocks the download");
    Check(File.ReadAllText(Path.Combine(protectedApps, "appmanifest_100.acf")) == "keep", "Existing appmanifest retained byte-for-byte");
    var baseOnly = sourceGame with { Depots = new() { [11] = 100 }, Dlc = new() };
    Check(Catalog.AvailableDlc(sourceGame, dlcBase).SequenceEqual(new uint[] { 196, 197 }),
        "Catalog omits installed DLC from available additions");
    Check(Catalog.Describe(baseOnly, dlcBase, 195, dlcProduct, grants).CanAdd &&
        Catalog.Describe(baseOnly, dlcBase, 196, null, grants).CanAdd &&
        !Catalog.Describe(baseOnly, dlcBase, 197, null, grants).CanAdd &&
        Catalog.Describe(sourceGame, dlcBase, 195, dlcProduct, grants) is { Installed: true, CanAdd: false },
        "DLC picker distinguishes installed, licensed and unlicensed items");
    Check(!Catalog.Describe(baseOnly, dlcBase, 195, null, grants).CanAdd &&
        !Catalog.Describe(baseOnly, dlcBase, 195, dlcProduct, new Licenses { Complete = false }).CanAdd,
        "Unknown licenses and unavailable DLC files cannot be selected");
    var together = await Catalog.Installed(baseOnly, Lookup, [195, 196]);
    Check(together.Target.Depots.Count == 5 && together.Target.Dlc![17] == 196 &&
        together.Target.Dlc[12] == 195 && !together.Target.Depots.ContainsKey(18) &&
        baseOnly.Depots.Count == 1 && baseOnly.CanUpdateTo(together.Target),
        "Explicit multi-DLC selection adds only chosen depots without mutating baseline");
    Reject(() => Catalog.Installed(baseOnly, Lookup, [500]).GetAwaiter().GetResult(), "DLC outside game catalog refused");
    Check(!together.Target.CanUpdateTo(baseOnly) && !baseOnly.CanUpdateTo(together.Target with { Dlc = null }),
        "Depot removal and unmarked additions remain blocked");
    dlcProduct["common"]["parent"].Value = "999";
    Reject(() => Catalog.Installed(installedSet, Lookup).GetAwaiter().GetResult(),
        "Conflicting DLC parent rejected despite catalog listing");
    dlcProduct["common"]["parent"].Value = "100";
    dlcProduct["depots"]["12"]["dlcappid"].Value = "196";
    Reject(() => Catalog.Installed(installedSet, Lookup).GetAwaiter().GetResult(), "Conflicting DLC owner rejected");
    dlcProduct["depots"]["12"]["dlcappid"].Value = "195";
    dlcProduct["depots"]["12"]["manifests"]["public"]["gid"].Value = "0";
    Reject(() => Catalog.Installed(installedSet, Lookup).GetAwaiter().GetResult(),
        "Missing DLC branch stops checks without reusing stale IDs");
    var installedChoice = Catalog.Describe(sourceGame, dlcBase, 195, dlcProduct, grants);
    Check(installedChoice.Editable && installedChoice.Compare(null, true, null).Needed &&
        !installedChoice.Compare(null, false, null).Needed &&
        installedChoice.Compare(snapshot, false, null).Staged,
        "Installed DLC can be unchecked with independent branch and staging warnings");
    Check(installedChoice.Compare(sizes, false, [FileEntry("private-file.dat", "small"), FileEntry("gone", "a")])
        is { Needed: true, Status: "! 1 missing, 1 resized" } &&
        installedChoice.Compare(sizes, false, [FileEntry("private-file.dat", "private data")])
        is { Needed: false, State: "File sizes match" },
        "DLC status distinguishes missing and wrong-length files from matching sizes");
    Check(Catalog.Describe(baseOnly, dlcBase, 196, null, grants).Compare(sizes, false, null)
        is { Needed: true, Installed: false, CanAdd: true }, "Staged new purchase is separate from installed DLC");
    productsRead.Clear();
    var excluded = await Catalog.Installed(installedSet with { SkippedDlc = [195, 196] }, Lookup);
    Check(productsRead.SequenceEqual(new uint[] { 100 }) && excluded.Owners.Keys.SequenceEqual(new uint[] { 11 }) &&
        excluded.Target.Depots[14] == 333 && excluded.Target.Depots[17] == 444 &&
        installedSet.CanUpdateTo(excluded.Target) && !excluded.Target.Matches(excluded.Target with { SkippedDlc = null }),
        "Base-only plan skips inaccessible multi-depot DLC without requesting or advancing its manifests");
    var mixed = await Catalog.Installed(sourceGame with { SkippedDlc = [195] }, Lookup, [196]);
    Check(mixed.Target.Skips(12) && !mixed.Target.Skips(17) && mixed.Owners.Count == 2 &&
        sourceGame.CanUpdateTo(mixed.Target) && (await Catalog.Installed(mixed.Target, Lookup)).Target.Matches(mixed.Target),
        "Mixed selection adds a purchase and preserves exclusions on resume");
    Reject(() => (sourceGame with { SkippedDlc = [100] }).Validate(), "Cannot exclude the game itself");
    Check(!sourceGame.CanUpdateTo(mixed.Target with { SkippedDlc = [196] }) &&
        !sourceGame.CanUpdateTo(mixed.Target with { Depots = new(mixed.Target.Depots) { [12] = 123 } }),
        "Excluded manifests cannot be added or advanced");
    var savedMixed = JsonSerializer.Deserialize<Job>(JsonSerializer.Serialize(new Job(sourceGame, mixed.Target, "sample") { Snapshot = sizes }))!;
    Check(savedMixed.Target.Skips(12) && savedMixed.Snapshot?.Length("private-file.dat") == 12,
        "Queued DLC selection and file snapshot survive restart");
    var sample = new byte[1_048_576];
    new Random(17).NextBytes(sample);
    Check(Repair.Checksum(sample) == SteamKit2.CDN.DepotChunk.AdlerHash(sample), "Offline checksum matches SteamKit on a 1 MiB chunk");
    string stage = Directory.CreateDirectory(Path.Combine(apps, "downloading", "100", "game")).FullName;
    File.WriteAllText(Path.Combine(stage, "pending.bin"), "STAGED");
    File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(apps, "downloading", "999")).FullName, "other"), "OTHER");
    var activity = SteamActivity.Read(install, default);
    Check(activity.Pending == 1008 && activity.Downloaded == 42 && activity.DownloadTotal == 500 && activity.Depots.SequenceEqual(["11"]) &&
        activity.Paths.SequenceEqual([Path.Combine("game", "pending.bin")]), "Local activity only includes the selected AppID");

    const string signatures = "game/bin/win64/example.signatures";
    var desired = new Dictionary<string, string>
    {
        [signatures] = "KZ",
        ["pack.vpk"] = "ABCDE",
        ["second.vpk"] = "KZ",
        ["reuse"] = "K",
        ["partial.vpk"] = "ABF",
        ["long.vpk"] = "AB",
        ["empty.bin"] = "",
        ["healthy"] = "1"
    };
    foreach (var (name, data) in new Dictionary<string, string>
    {
        ["pack.vpk"] = "AB?DE",
        ["second.vpk"] = "K?",
        ["reuse"] = "K",
        ["partial.vpk"] = "AB",
        ["long.vpk"] = "ABxx",
        ["healthy"] = "1"
    })
        File.WriteAllText(P(name), data);
    var targetWithSizes = to with { DepotSizes = new() { [11] = desired.Values.Sum(v => v.Length), [12] = 0 } };
    var complete = Plan.Create(to, targetWithSizes, [], desired.Select(x => FileEntry(x.Key, x.Value)));
    var mapPath = Path.Combine(sandbox, "target.jcheck");
    Package.WriteChecks(complete, mapPath);
    using var map = new Package(mapPath);
    Check(!map.CanApply && map.Version == 3 && map.Checklist && map.Plan.Missing.Length != 0, "Chunk layout without installable payloads");
    var scan = Repair.Scan(map, root, sourceGame, _ => { }, default);
    Check(scan.Missing == 2 && scan.Changed == 4 && scan.Problems.Count == 6 && scan.Problems.Any(x => x.Contains(signatures)),
        "Missing signature file does not stop scanning other damaged files");
    Check(scan.Request!.Files.Single(d => d.Path == "pack.vpk").Bad!.SequenceEqual([2]) &&
        scan.Request.Files.All(d => d.Path != "healthy"), "Only a damaged archive range is requested");
    var requestPath = Path.Combine(sandbox, "example.jrepair");
    scan.Request.Save(requestPath);
    var repairJob = Job.LoadRepair(requestPath, sandbox);
    Check(repairJob.State == "Queued" && repairJob.Output.EndsWith(".jpatch") && !repairJob.Full &&
        repairJob.Source.Matches(sourceGame) && repairJob.Target.Matches(to), "Server queues a standalone repair offline");
    var req = repairJob.Repair!;
    Check(!File.ReadAllText(requestPath).Contains(root) && !File.ReadAllText(requestPath).Contains("PRIVATE"), "No local paths or account data in repair request");
    var repair = req.Build(complete);
    Check(repair.Missing.Select(c => c.Id).ToHashSet().SetEquals("CFZ".Select(c => Id(c.ToString()))) &&
        repair.Missing.Length == 3 && repair.Files.Count(f => f.Rewrite) == 6 && repair.Files.All(f => f.After >= 0),
        "Server deduplicates requests, reuses local chunks, and never deletes during repair");
    var copy = JsonSerializer.Deserialize<Job>(JsonSerializer.Serialize(repairJob))!;
    Check(copy.Repair!.Build(complete).Missing.SequenceEqual(repair.Missing), "Queued repair survives restart");
    Reject(() => (req with { Map = "stale" }).Build(complete), "Repair rejects changed file map");
    Reject(() => (req with { Target = to with { Build = 1011 } }).Build(complete), "Repair rejects a different target build");
    Reject(() => (req with { Files = [new("rogue", 0, null)] }).Build(complete), "Repair cannot introduce unmanaged paths");
    Reject(() => (req with { Files = [new("pack.vpk", 5, [5])] }).Build(complete), "Repair rejects invalid chunk numbers");
    var damagedRequest = File.ReadAllBytes(requestPath); damagedRequest[^3] ^= 1; File.WriteAllBytes(requestPath, damagedRequest);
    Reject(() => Job.LoadRepair(requestPath, sandbox), "Damaged repair report rejected before queueing");
    (req with { Files = [new("../outside", -1, null)] }).Save(requestPath);
    Reject(() => Job.LoadRepair(requestPath, sandbox), "Unsafe path rejected offline");
    (req with { Files = [req.Files[0], req.Files[0]] }).Save(requestPath);
    Reject(() => Job.LoadRepair(requestPath, sandbox), "Duplicate files rejected offline");
    (req with { Files = [new("pack.vpk", -1, [1])] }).Save(requestPath);
    Reject(() => Job.LoadRepair(requestPath, sandbox), "Missing file with partial repair rejected offline");
    var repairPath = copy.Output;
    await Package.Write(repair, repairPath, 3, (c, _) => Task.FromResult(new[] { (byte)"CFZ".Single(x => Id(x.ToString()) == c.Id) }), _ => { }, default);
    using var repaired = new Package(repairPath);
    Apply.Run(repaired, root, sourceGame, _ => { }, default);
    var recheck = Repair.Scan(map, root, sourceGame, _ => { }, default);
    Check(recheck.Request == null && recheck.Problems.Count == 0 && desired.All(x => File.ReadAllText(P(x.Key)) == x.Value) &&
        File.ReadAllText(P("mod.ini")) == "local" && File.ReadAllText(Path.Combine(stage, "pending.bin")) == "STAGED",
        "Repair round trip produces exact files, leaves staging and unrelated files untouched");
    // Rediscovery operates only on the synthetic library. No real Steam installation is involved.
    var dl = Path.Combine(apps, "downloading");
    var stateFile = Path.Combine(dl, "state_100_11.patch");
    var neighbor = Path.Combine(dl, "state_1000_11.patch");
    var neighborGame = Path.Combine(apps, "appmanifest_1000.acf");
    File.WriteAllText(stateFile, "state");
    File.WriteAllText(neighbor, "other state");
    File.WriteAllText(neighborGame, "other game");
    Rediscovery Review() => Rediscovery.Review(map, root, _ => { }, default);
    Reject(() => Rediscovery.Review(repaired, root, _ => { }, default), "Partial repair patch cannot authorize rediscovery");
    File.WriteAllText(P("healthy"), "2");
    Reject(() => Review(), "Rediscovery refuses a mismatched full checklist");
    File.WriteAllText(P("healthy"), "1");
    var preview = Review();
    Check(preview.Count == 3 && !Directory.Exists(preview.Hold) && File.Exists(acf) && File.Exists(stateFile),
        "Recovery review leaves all records in place");
    Reject(() => preview.Execute(() => throw new IOException("Steam running")), "Running Steam prevents move");
    File.AppendAllText(acf, " ");
    Reject(() => preview.Execute(() => { }), "Changed ACF invalidates review");
    File.WriteAllText(acf, originalAcf);
    var unexpected = Path.Combine(dl, "state_100_12.patch");
    File.WriteAllText(unexpected, "new");
    Reject(() => preview.Execute(() => { }), "Staging changes require new review");
    File.Delete(unexpected);
    int attempts = 0;
    Reject(() => preview.Execute(() => { if (++attempts == 4) throw new IOException("Steam restarted"); }),
        "Interrupted move reports failure");
    Check(File.ReadAllText(acf) == originalAcf && File.Exists(stateFile) && Directory.Exists(stage) && !Directory.Exists(preview.Hold),
        "Interrupted move returns records to their original locations");
    Directory.CreateDirectory(preview.Hold);
    Reject(() => Review(), "Existing hold cannot be reused");
    Directory.Delete(preview.Hold);
    Review().Execute(() => { });
    Check(!File.Exists(acf) && !File.Exists(stateFile) && !Directory.Exists(Path.Combine(dl, "100")) &&
        File.ReadAllText(Path.Combine(preview.Hold, "appmanifest_100.acf")) == originalAcf &&
        File.ReadAllText(Path.Combine(preview.Hold, "downloading", "state_100_11.patch")) == "state" &&
        File.ReadAllText(Path.Combine(preview.Hold, "downloading", "100", "game", "pending.bin")) == "STAGED",
        "Only the selected title's ACF, partial download and state records move intact");
    Check(File.ReadAllText(neighbor) == "other state" && File.ReadAllText(neighborGame) == "other game" &&
        File.ReadAllText(Path.Combine(dl, "999", "other")) == "OTHER" && File.ReadAllText(P("mod.ini")) == "local" &&
        desired.All(x => File.ReadAllText(P(x.Key)) == x.Value), "Other titles, mods and installed game files untouched");
    Reject(() => Rediscovery.ReviewRestore(root), "Arbitrary restore directory refused");
    var undo = Rediscovery.ReviewRestore(preview.Hold);
    File.WriteAllText(acf, "Steam created a new record");
    Reject(() => undo.Execute(() => { }), "Restore cannot overwrite a new appmanifest");
    Check(File.ReadAllText(acf) == "Steam created a new record", "New Steam record retained");
    File.Delete(acf);
    File.WriteAllText(stateFile, "new state");
    Reject(() => Rediscovery.ReviewRestore(preview.Hold), "Restore refuses conflicting partial state");
    File.Delete(stateFile);
    Rediscovery.ReviewRestore(preview.Hold).Execute(() => { });
    Check(File.ReadAllText(acf) == originalAcf && File.ReadAllText(stateFile) == "state" &&
        File.ReadAllText(Path.Combine(stage, "pending.bin")) == "STAGED" && !Directory.Exists(preview.Hold),
        "Held records round trip byte-for-byte");
    // Exercise opt-in sync on the same repaired synthetic installation.
    var syncBase = originalAcf.Replace("\"buildid\"", """
        "StateFlags" "1190" "FullValidateAfterNextUpdate" "1" "UpdateResult" "4"
        "LauncherPath" "C:\\Games\\Steam\\steam.exe" "buildid"
        """);
    File.WriteAllText(acf, syncBase);
    Check(SteamSync.AfterSuccess(install, checks) == null, "Legacy metadata does not offer ACF sync");
    SteamSync Ticket() => SteamSync.AfterSuccess(Installation.Find(root), repaired)!;
    Reject(() => Ticket().Review(), "A newer pending Steam build cannot be hidden");
    syncBase = syncBase.Replace("\"1008\"", "\"1006\"");
    File.WriteAllText(acf, syncBase);
    Check(repaired.Plan.Files.Length == desired.Count && repaired.Plan.To.DepotSizes![11] == complete.Total,
        "Repair package carries complete inventory and authoritative sizes");
    var ticket = Ticket();
    var syncPreview = ticket.Review();
    Check(!Directory.Exists(syncPreview.Hold) && File.ReadAllText(acf) == syncBase, "Sync preview is read only");
    File.WriteAllText(acf, syncBase + " ");
    Reject(() => syncPreview.Execute(() => { }), "Changed ACF invalidates sync confirmation");
    File.WriteAllText(acf, syncBase);
    File.WriteAllText(P("healthy"), "longer");
    Reject(() => ticket.Review(), "Missing or changed size blocks optional sync");
    File.WriteAllText(P("healthy"), "1");
    var interrupted = Ticket().Review();
    int gates = 0;
    Reject(() => interrupted.Execute(() => { if (++gates == 4) throw new IOException("Steam started"); }),
        "Steam restart stops sync before replacement");
    Check(File.ReadAllText(acf) == syncBase && File.Exists(stateFile) && Directory.Exists(stage),
        "Failed sync leaves original ACF and returns staged records");
    var sync = Ticket().Review();
    sync.Execute(() => { });
    var synced = Installation.Find(root);
    var updated = File.ReadAllText(acf);
    Check(synced.Game.Matches(to) && synced.PendingBuild == 0 && synced.Staging.Count == 0 &&
        synced.Game.Shared![13] == 300 && synced.Game.Dlc![12] == 195 && updated.Contains("PRIVATE") &&
        updated.Contains(@"C:\\Games\\Steam\\steam.exe") && !updated.Contains("FullValidateAfterNextUpdate") &&
        updated.Contains("\"StateFlags\"\t\t\"4\"") && updated.Contains($"\"SizeOnDisk\"\t\t\"{complete.Total}\"") &&
        updated.Contains("\"BytesToDownload\"\t\t\"0\""), "Sync advances build, depots and sizes while retaining unrelated settings");
    Check(File.ReadAllText(Path.Combine(sync.Hold, "appmanifest_100.acf")) == syncBase && !File.Exists(stateFile) &&
        !Directory.Exists(stage) && File.ReadAllText(neighbor) == "other state" &&
        desired.All(x => File.ReadAllText(P(x.Key)) == x.Value), "Sync holds the original intact without changing game or nearby records");
    var undoSync = Rediscovery.ReviewRestore(sync.Hold);
    File.AppendAllText(acf, " ");
    Reject(() => undoSync.Execute(() => { }), "Sync undo refuses to overwrite subsequent Steam changes");
    File.WriteAllText(acf, updated);
    Rediscovery.ReviewRestore(sync.Hold).Execute(() => { });
    Check(File.ReadAllText(acf) == syncBase && File.ReadAllText(stateFile) == "state" && Directory.Exists(stage),
        "Sync undo restores original Steam records byte-for-byte");
    // New DLC without a base-build change. Use an isolated two-depot installation.
    var dlcAcf = syncBase.Replace("\"TargetBuildID\" \"1006\"", "\"TargetBuildID\" \"0\"");
    File.WriteAllText(acf, dlcAcf);
    var originalDlc = Installation.Find(root);
    var expanded = sourceGame with
    {
        Depots = new(sourceGame.Depots) { [17] = 777, [18] = 888 },
        Dlc = new(sourceGame.Dlc!) { [17] = 196, [18] = 197 },
        DepotSizes = new() { [11] = 1, [12] = 0, [17] = 2, [18] = 2 }
    };
    var oldDlcFiles = new[] { FileEntry("healthy", "1") };
    var allDlcFiles = oldDlcFiles.Append(FileEntry("addon/a", "XY")).Append(FileEntry("addon/b", "YZ")).ToArray();
    var direct = Plan.Create(sourceGame, expanded, oldDlcFiles, allDlcFiles);
    var dlcChecklist = Plan.Create(expanded, expanded, [], allDlcFiles);
    var dlcCheckPath = Path.Combine(sandbox, "combined.jcheck");
    Package.WriteChecks(dlcChecklist, dlcCheckPath);
    using var combinedCheck = new Package(dlcCheckPath);
    var dlcScan = Repair.Scan(combinedCheck, root, sourceGame, _ => { }, default);
    dlcScan.Request!.Save(requestPath);
    var combinedRepair = Job.LoadRepair(requestPath, sandbox).Repair!.Build(dlcChecklist);
    Check(dlcScan.Missing == 2 && combinedRepair.Missing.Length == 3 && direct.Missing.Length == 3 &&
        combinedRepair.Files.Count(f => f.Rewrite) == 2 && !sourceGame.ConflictsAtSameBuild(expanded),
        "Multi-DLC direct and scan workflows deduplicate downloads across titles on the same build");
    var combinedPath = Path.Combine(sandbox, "combined.jpatch");
    await Package.Write(direct, combinedPath, 2, (c, _) => Task.FromResult(new[] { (byte)"XYZ".Single(x => Id(x.ToString()) == c.Id) }), _ => { }, default);
    using var combined = new Package(combinedPath);
    Apply.Run(combined, root, sourceGame, _ => { }, default);
    Check(File.ReadAllText(P("addon/a")) == "XY" && File.ReadAllText(P("addon/b")) == "YZ" &&
        Repair.Scan(combinedCheck, root, sourceGame, _ => { }, default).Problems.Count == 0,
        "One transfer patch applies both DLCs and passes the target checklist");
    var dlcState = Path.Combine(dl, "state_100_17.patch");
    File.WriteAllText(dlcState, "new DLC transfer");
    var dlcReview = SteamSync.AfterSuccess(originalDlc, combined)!.Review();
    dlcReview.Execute(() => { });
    var dlcInstalled = Installation.Find(root);
    Check(!File.Exists(dlcState) && dlcInstalled.Game.Matches(expanded) && dlcInstalled.Game.Dlc![17] == 196 && dlcInstalled.Game.Dlc[18] == 197 &&
        dlcInstalled.Game.Dlc[12] == 195 && dlcInstalled.Game.Shared![13] == 300,
        "Sync adds selected DLC mappings and preserves installed and shared content");
    Rediscovery.ReviewRestore(dlcReview.Hold).Execute(() => { });
    Check(File.ReadAllText(acf) == dlcAcf && File.ReadAllText(dlcState) == "new DLC transfer",
        "DLC sync undo returns exact original ACF and partial transfer");
    File.WriteAllText(acf, originalAcf);
    var partialTarget = excluded.Target with { DepotSizes = null };
    var partialFull = Plan.Create(partialTarget, partialTarget, [], [FileEntry("selected.dat", "X")]);
    var partialPath = Path.Combine(sandbox, "partial.jcheck");
    Package.WriteChecks(partialFull, partialPath);
    using var partialCheck = new Package(partialPath);
    File.WriteAllText(P("ignored.dat"), "untouched");
    var partialScan = Repair.Scan(partialCheck, root, installedSet, _ => { }, default);
    partialScan.Request!.Save(requestPath);
    var partialJob = Job.LoadRepair(requestPath, sandbox);
    var partialPlan = partialJob.Repair!.Build(partialFull);
    var partialPatchPath = Path.Combine(sandbox, "partial.jpatch");
    await Package.Write(partialPlan, partialPatchPath, 1, Fetch, _ => { }, default);
    using var partialPatch = new Package(partialPatchPath);
    Apply.Run(partialPatch, root, installedSet, _ => { }, default);
    Check(partialJob.Target.Partial && partialPatch.Plan.To.Skips(12) && File.ReadAllText(P("ignored.dat")) == "untouched" &&
        File.ReadAllText(P("selected.dat")) == "X" && Repair.Scan(partialCheck, root, installedSet, _ => { }, default).Problems.Count == 0,
        "Skipped DLC stays excluded through checklist, repair request, patch and apply");
    Check(SteamSync.AfterSuccess(install, partialCheck) == null, "Partial checklist cannot sync the ACF");
    Reject(() => Rediscovery.Review(partialCheck, root, _ => { }, default), "Partial checklist cannot trigger rediscovery");
    File.WriteAllText(P("resized.dat"), "q");
    Entry[] intended = [FileEntry("resized.dat", "XY"), FileEntry("absent.dat", "Y")];
    var missingDirect = Plan.Create(installedSet, partialTarget, intended.Append(FileEntry("ignored.dat", "untouched")), intended,
        new Dictionary<string, long> { ["resized.dat"] = 1, ["absent.dat"] = -1 });
    var directPath = Path.Combine(sandbox, "damaged-direct.jpatch");
    await Package.Write(missingDirect, directPath, 1, Fetch, _ => { }, default);
    using var damagedPatch = new Package(directPath);
    Apply.Run(damagedPatch, root, installedSet, _ => { }, default);
    Check(missingDirect.Files.Length == 2 && File.ReadAllText(P("resized.dat")) == "XY" &&
        File.ReadAllText(P("absent.dat")) == "Y" && File.ReadAllText(P("ignored.dat")) == "untouched",
        "Direct patch rebuilds missing or short files without reusing absent chunks or deleting omitted paths");
    var legacyScan = Repair.Scan(checks, root, sourceGame, _ => { }, default);
    Check(legacyScan.Request!.Files.All(x => x.Bad == null) && legacyScan.Request.Build(Plan.Create(to, to, [], next)).Files.Count(f => f.Rewrite) == 1,
        "Existing v2 checklist supports whole damaged file repair");
    // A legacy checklist can report many missing files while intact files
    // still provide reusable chunks. Recreate that flow without any Steam data.
    var batch = Enumerable.Range(1, 185).Select(i => FileEntry($"data/pack{i}.vpk", "AZ"))
        .Append(FileEntry("installed", "A")).ToArray();
    var legacyPath = Path.Combine(sandbox, "legacy.jcheck");
    Package.WriteChecks(Plan.Create(to, to, batch, batch), legacyPath);
    using var batchChecklist = new Package(legacyPath);
    var batchRoot = Directory.CreateDirectory(Path.Combine(sandbox, "batch")).FullName;
    File.WriteAllText(Path.Combine(batchRoot, "installed"), "A");
    var batchScan = Repair.Scan(batchChecklist, batchRoot, sourceGame, _ => { }, default);
    batchScan.Request!.Save(requestPath);
    var batchJob = Job.LoadRepair(requestPath, sandbox);
    var batchPlan = batchJob.Repair!.Build(Plan.Create(to, to, [], batch));
    Check(batchChecklist.Version == 2 && batchScan.Missing == 185 && batchPlan.Missing.Single().Id == Id("Z"),
        "Legacy missing-file report reuses healthy content and requests each absent chunk once");
    await Package.Write(batchPlan, batchJob.Output, 1, Get, _ => { }, default);
    using var batchPatch = new Package(batchJob.Output);
    Apply.Run(batchPatch, batchRoot, sourceGame, _ => { }, default);
    Check(Repair.Scan(batchChecklist, batchRoot, sourceGame, _ => { }, default).Problems.Count == 0,
        "All missing files pass the original checklist after applying a synthetic repair");
    if (args is [var baselinePath, var reportPath, var checklistPath])
    {
        var baseline = Info.Import(baselinePath);
        var saved = new Store { Queue = [Job.LoadRepair(reportPath, sandbox)] };
        var job = JsonSerializer.Deserialize<Store>(JsonSerializer.Serialize(saved))!.Queue.Single();
        using var checklist = new Package(checklistPath);
        Check(job.State == "Queued" && job.Source.Matches(baseline) && checklist.Checklist &&
            (baseline.PendingTarget()?.Matches(job.Target) ?? true), "Imported repair matches supplied baseline and pending build");
        var request = job.Repair!;
        long targetBytes = request.CheckTarget(checklist.Plan);
        Check(job.Target.Matches(checklist.Plan.To), $"Matched {request.Files.Length} repair entries to target build {job.Target.Build}, {targetBytes} bytes on disk");
        if (checklist.Version == 2) Reject(() => request.Build(checklist.Plan), "File hashes alone cannot generate repair payloads");
    }
    if (args is ["--store", var query])
        Console.WriteLine("Store match: " + (await Catalog.Search(query, default)).First());
    if (args.Length == 1)
    {
        var input = Info.Import(args[0]);
        Console.WriteLine($"Read user export: {input.Label}  ·  {input.Language}  ·  {input.Branch}");
    }
    Console.WriteLine($"{passed} checks passed.");
}
finally { Directory.Delete(sandbox, true); }
