using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SteamDelta;

// null indexes mean the entire target file needs new data. An empty set
// permits a length-only repair, e.g. removing a trailing partial update.
public sealed record Damage(string Path, long Actual, int[]? Bad);
public sealed record ScanResult(List<string> Problems, Repair? Request, int Missing, int Changed);

public sealed record Repair(Game Installed, Game Target, string Map, Damage[] Files)
{
    const int MaxBytes = 64 << 20;

    // Bind reports to the complete set of target files, including legacy
    // checklists which have Steam file hashes but no chunk layout.
    static string MapId(Plan target)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var f in target.Files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            sha.AppendData(Encoding.UTF8.GetBytes(f.Path));
            sha.AppendData([0]);
            sha.AppendData(BitConverter.GetBytes(f.After));
            sha.AppendData(f.Hash!);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    // Steam uses Adler-32 with both accumulators initialized to zero.
    // The full Steam file SHA-1 remains the final check before replacement.
    public static uint Checksum(ReadOnlySpan<byte> bytes)
    {
        uint a = 0, b = 0;
        while (!bytes.IsEmpty)
        {
            int n = Math.Min(5552, bytes.Length);
            foreach (byte value in bytes[..n]) { a += value; b += a; }
            a %= 65521;
            b %= 65521;
            bytes = bytes[n..];
        }
        return a | (b << 16);
    }

    public static ScanResult Scan(Package package, string root, Game installed, Action<Meter> report, CancellationToken token)
    {
        var plan = package.Plan;
        if (installed.App != plan.To.App || package.Version < 2 || !Directory.Exists(root))
            throw new InvalidDataException("Select the correct game and a current patch or check file.");
        bool layout = package.Checklist && package.Version == 3;
        var problems = new List<string>();
        var damage = new List<Damage>();
        int missing = 0, changed = 0;
        long total = plan.Total, done = 0;
        byte[] buffer = new byte[Math.Max(1024 * 1024, plan.Missing.Select(x => x.Size).DefaultIfEmpty().Max())];
        foreach (var f in plan.Files)
        {
            token.ThrowIfCancellationRequested();
            string path = Path.GetFullPath(f.Path, Path.GetFullPath(root));
            Safe.NoLinks(path);
            if (f.After < 0)
            {
                if (File.Exists(path)) problems.Add($"Obsolete   {f.Path}");
                continue;
            }
            long start = done;
            try
            {
                using var input = File.OpenRead(path);
                long actual = input.Length;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                var bad = new List<int>();
                if (layout)
                {
                    for (int i = 0; i < f.Parts.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var part = f.Parts[i];
                        if (part.Size > actual - input.Position)
                        {
                            for (; i < f.Parts.Length; i++) bad.Add(i);
                            break;
                        }
                        var bytes = buffer.AsSpan(0, part.Size);
                        input.ReadExactly(bytes);
                        hash.AppendData(bytes);
                        if (Checksum(bytes) != plan.Missing[part.Offset].Checksum) bad.Add(i);
                        report(new(f.Path, done += part.Size, total));
                    }
                }
                else if (actual == f.After)
                {
                    int n;
                    while ((n = input.Read(buffer)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        hash.AppendData(buffer, 0, n);
                        report(new(f.Path, done += n, total));
                    }
                }
                var matched = hash.GetHashAndReset().AsSpan().SequenceEqual(f.Hash);
                if (actual == f.After && matched) continue;
                // If no individual checksum explains a bad file hash, never
                // reuse that file on the strength of the weaker checksums.
                int[]? indexes = layout && (bad.Count > 0 || matched) ? bad.ToArray() : null;
                damage.Add(new(f.Path, actual, indexes));
                changed++;
                string detail = indexes == null ? "whole file" : $"{indexes.Length}/{f.Parts.Length} chunks";
                problems.Add($"Changed   {f.Path}   ({detail})");
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                missing++;
                damage.Add(new(f.Path, -1, null));
                problems.Add($"Missing   {f.Path}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problems.Add($"Unreadable   {f.Path}   ({e.GetType().Name})");
            }
            finally
            {
                done = start + f.After;
                report(new(f.Path, done, total));
            }
        }
        token.ThrowIfCancellationRequested();
        bool eligible = package.Checklist && damage.Count != 0 && damage.Count == problems.Count &&
            installed.CanUpdateTo(plan.To) &&
            installed.Branch == plan.To.Branch && installed.Language == plan.To.Language;
        var request = eligible ? new Repair(installed, plan.To, MapId(plan), damage.ToArray()) : null;
        return new(problems, request, missing, changed);
    }

    public void Save(string path)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(this);
        if (data.Length > MaxBytes) throw new InvalidDataException("Repair report too large.");
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write);
        output.Write("JRPR"u8);
        output.Write(BitConverter.GetBytes(1));
        output.Write(SHA256.HashData(data));
        output.Write(data);
    }

    public static Repair Load(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length is < 41 or > MaxBytes + 40) throw new InvalidDataException("Invalid repair report size.");
        byte[] header = new byte[40], data = new byte[input.Length - 40];
        input.ReadExactly(header);
        input.ReadExactly(data);
        if (!header.AsSpan(0, 4).SequenceEqual("JRPR"u8) || BitConverter.ToInt32(header, 4) != 1 ||
            !SHA256.HashData(data).AsSpan().SequenceEqual(header.AsSpan(8)))
            throw new InvalidDataException("Damaged or unsupported repair report.");
        Repair? request;
        try { request = JsonSerializer.Deserialize<Repair>(data); }
        catch (JsonException ex) { throw new InvalidDataException("Malformed repair report.", ex); }
        if (request == null) throw new InvalidDataException("Empty repair report.");
        request.Validate();
        return request;
    }

    void Validate()
    {
        if (Installed == null || Target == null || Files is not { Length: > 0 and <= Plan.MaxFiles } ||
            Map is not { Length: 64 } || !Map.All(Uri.IsHexDigit))
            throw new InvalidDataException("Incomplete repair report.");
        Installed.Validate();
        Target.Validate();
        if (Installed.App != Target.App || Installed.Language != Target.Language || Installed.Branch != Target.Branch ||
            !Installed.CanUpdateTo(Target))
            throw new InvalidDataException("Incompatible repair report.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int remaining = Plan.MaxPieces;
        foreach (var d in Files)
        {
            if (d?.Path == null || !names.Add(d.Path) || d.Actual < -1 || d.Actual == -1 && d.Bad != null)
                throw new InvalidDataException("Invalid or duplicate repair entry.");
            Safe.Relative(d.Path);
            if (d.Bad == null) continue;
            remaining -= d.Bad.Length;
            if (remaining < 0 || d.Bad.Any(n => (uint)n >= Plan.MaxPieces) || d.Bad.Distinct().Count() != d.Bad.Length)
                throw new InvalidDataException($"Invalid chunk list: {d.Path}");
        }
    }

    // A legacy checklist can confirm file identity and sizes, but cannot supply chunk IDs.
    public long CheckTarget(Plan target)
    {
        Validate();
        if (!Target.Matches(target.To) || Target.Language != target.To.Language || Map != MapId(target))
            throw new InvalidDataException("Repair target differs from the resolved Steam manifests. Scan again.");
        var names = Files.Select(d => d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        long bytes = target.Files.Where(f => names.Remove(f.Path)).Sum(f => f.After);
        if (names.Count != 0) throw new InvalidDataException("Unknown target files in repair request.");
        return bytes;
    }

    public Plan Build(Plan full)
    {
        // Only the server's authorized manifest data can supply paths, file
        // hashes and chunk IDs. There are no deletion instructions in repairs.
        CheckTarget(full);
        if (full.Files.Any(f => f.Before != -1))
            throw new InvalidDataException("Repair requires the complete target chunk layout.");
        var issues = Files.ToDictionary(d => d.Path, StringComparer.OrdinalIgnoreCase);
        var sources = new Dictionary<long, Piece>();
        var unavailable = new HashSet<int>?[full.Files.Length];
        // Index verified local ranges, including identical content in other files.
        for (int i = 0; i < full.Files.Length; i++)
        {
            var f = full.Files[i];
            issues.TryGetValue(f.Path, out var d);
            if (d != null && d.Bad == null) continue;
            var skip = unavailable[i] = d?.Bad?.ToHashSet();
            if (skip != null && (skip.Count != d!.Bad!.Length || skip.Any(n => (uint)n >= f.Parts.Length)))
                throw new InvalidDataException($"Invalid chunk list: {f.Path}");
            long offset = 0;
            for (int n = 0; n < f.Parts.Length; n++)
            {
                var p = f.Parts[n];
                if (skip?.Contains(n) != true)
                {
                    if (d != null && offset > d.Actual - p.Size) throw new InvalidDataException($"Unavailable range in {f.Path}");
                    if (d == null || !sources.ContainsKey(p.Offset)) sources[p.Offset] = new(i, offset, p.Size);
                }
                offset += p.Size;
            }
        }
        var changes = new List<Change>();
        var missing = new List<Chunk>();
        var ids = new Dictionary<int, int>();
        int Register(int i)
        {
            if (ids.TryGetValue(i, out int old)) return old;
            var f = full.Files[i];
            ids[i] = changes.Count;
            changes.Add(new(f.Path, f.After, f.After, false, [], f.Hash));
            return ids[i];
        }
        var payload = new Dictionary<long, int>();
        for (int i = 0; i < full.Files.Length; i++)
        {
            var f = full.Files[i];
            if (!issues.Remove(f.Path, out var d)) continue;
            int dest = Register(i);
            var parts = new Piece[f.Parts.Length];
            long offset = 0;
            for (int n = 0; n < parts.Length; n++)
            {
                var p = f.Parts[n];
                if (unavailable[i] is { } skip && !skip.Contains(n))
                    parts[n] = new(dest, offset, p.Size);
                else if (sources.TryGetValue(p.Offset, out var local))
                    parts[n] = local with { Source = Register(local.Source) };
                else
                {
                    if (!payload.TryGetValue(p.Offset, out int index))
                    {
                        index = missing.Count;
                        payload.Add(p.Offset, index);
                        missing.Add(full.Missing[p.Offset]);
                    }
                    parts[n] = new(-1, index, p.Size);
                }
                offset += p.Size;
            }
            changes[dest] = new(f.Path, d.Actual, f.After, true, parts, f.Hash);
        }
        if (issues.Count != 0 || changes.Count == 0) throw new InvalidDataException("Unknown target files in repair request.");
        // Retain the selected inventory for verification and, when complete, ACF sync.
        // Unaffected entries carry only names, lengths and hashes, never payloads.
        if (full.To.DepotSizes != null || full.To.Partial)
            for (int i = 0; i < full.Files.Length; i++) Register(i);
        return new Plan(Installed, full.To, changes.ToArray(), missing.ToArray()).Validate();
    }
}
