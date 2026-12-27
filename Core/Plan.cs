namespace SteamDelta;

public record Chunk(string Id, long Offset, int Size, uint Depot = 0, uint Compressed = 0, uint Checksum = 0);
public record Entry(string Path, long Size, Chunk[] Chunks, byte[] Hash);
public readonly record struct Piece(int Source, long Offset, int Size); // -1 indexes the unique payload table
public record Change(string Path, long Before, long After, bool Rewrite, Piece[] Parts, byte[]? Hash = null);
public record Step(int File, bool Commit);
public record Plan(Game From, Game To, Change[] Files, Chunk[] Missing)
{
    public long Download => Missing.Sum(c => (long)c.Compressed);
    public long Payload => Missing.Sum(c => (long)c.Size);
    public long Total => Files.Sum(f => Math.Max(0, f.After));
    public long Work => Files.Where(f => f.Rewrite).Sum(f => f.After);
    public long Peak { get; private set; }
    public List<Step> Steps { get; } = new();
    public const int MaxChunk = 16 << 20;
    public const int MaxPieces = 4_000_000;
    public const int MaxFiles = 1_000_000;

    public static Plan Create(Game from, Game to, IEnumerable<Entry> old, IEnumerable<Entry> target,
        IReadOnlyDictionary<string, long>? damaged = null)
    {
        static Dictionary<string, Entry> Merge(IEnumerable<Entry> entries)
        {
            var map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries)
            {
                Safe.Relative(e.Path);
                long pos = 0;
                foreach (var c in e.Chunks)
                {
                    if (c.Offset != pos || c.Size is <= 0 or > MaxChunk || c.Id.Length != 40)
                        throw new InvalidDataException($"Unsupported Steam chunk layout in {e.Path}.");
                    pos = checked(pos + c.Size);
                }
                if (pos != e.Size || e.Hash.Length != 20) throw new InvalidDataException($"Incomplete manifest for {e.Path}.");
                if (!map.TryAdd(e.Path, e) && !Same(e, map[e.Path]))
                    throw new InvalidDataException($"Conflicting depot ownership of {e.Path}.");
            }
            return map;
        }
        static bool Same(Entry a, Entry b) => a.Size == b.Size && a.Hash.AsSpan().SequenceEqual(b.Hash) &&
            a.Chunks.Select(c => (c.Id, c.Size)).SequenceEqual(b.Chunks.Select(c => (c.Id, c.Size)));
        var src = Merge(old);
        var dst = Merge(target);
        // Missing or truncated files cannot provide reusable chunks. A partial
        // transfer also cannot rule out shared ownership of obsolete paths.
        if (damaged != null)
            foreach (var name in damaged.Keys) src.Remove(name);
        if (to.Partial)
            foreach (var name in src.Keys.Where(n => !dst.ContainsKey(n)).ToArray()) src.Remove(name);
        var names = src.Keys.Union(dst.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var pool = new Dictionary<(string, int), Piece>();
        // Prefer unchanged sources so repeated content introduces fewer dependencies.
        for (int i = 0; i < names.Length; i++)
            if (src.TryGetValue(names[i], out var e))
            {
                bool stable = dst.TryGetValue(e.Path, out var other) && Same(e, other);
                foreach (var c in e.Chunks)
                {
                    var key = (c.Id, c.Size);
                    if (stable || !pool.ContainsKey(key)) pool[key] = new(i, c.Offset, c.Size);
                }
            }
        var missing = new List<Chunk>();
        Piece Resolve(Chunk c)
        {
            var key = (c.Id, c.Size);
            if (pool.TryGetValue(key, out var found)) return found;
            var piece = new Piece(-1, missing.Count, c.Size);
            missing.Add(c);
            return pool[key] = piece;
        }
        var files = names.Select(name =>
        {
            src.TryGetValue(name, out var a);
            dst.TryGetValue(name, out var b);
            bool write = b != null && (a == null || !Same(a, b));
            return new Change(name, a?.Size ?? damaged?.GetValueOrDefault(name, -1) ?? -1, b?.Size ?? -1, write, write ? b!.Chunks.Select(Resolve).ToArray() : [], b?.Hash);
        }).ToArray();
        return new Plan(from, to, files, missing.ToArray()).Validate();
    }

    public Plan Validate()
    {
        From.Validate();
        To.Validate();
        if (!From.CanUpdateTo(To) ||
            Files.Length is 0 or > MaxFiles || Missing.Length > MaxPieces ||
            Files.Sum(f => (long)f.Parts.Length) > MaxPieces) throw new InvalidDataException("Incompatible patch tables.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var readers = new int[Files.Length];
        var used = new bool[Missing.Length];
        foreach (var f in Files)
        {
            Safe.Relative(f.Path);
            if (!names.Add(f.Path) || f.Before < -1 || f.After < -1 ||
                (f.Rewrite ? f.After < 0 : f.Parts.Length != 0 || f.Before < 0 || (f.After >= 0 && f.After != f.Before)))
                throw new InvalidDataException($"Invalid file entry for {f.Path}.");
            long size = 0;
            foreach (var p in f.Parts)
            {
                if (p.Size is <= 0 or > MaxChunk || p.Offset < 0) throw new InvalidDataException("Invalid chunk range.");
                if (p.Source == -1)
                {
                    if (p.Offset >= Missing.Length || Missing[p.Offset].Size != p.Size) throw new InvalidDataException("Invalid patch reference.");
                    used[p.Offset] = true;
                }
                else
                {
                    if ((uint)p.Source >= Files.Length || p.Offset > Files[p.Source].Before - p.Size)
                        throw new InvalidDataException("Invalid source reference.");
                    readers[p.Source]++;
                }
                size = checked(size + p.Size);
            }
            if (f.Rewrite && size != f.After) throw new InvalidDataException("Incomplete reconstruction.");
        }
        if (used.Contains(false)) throw new InvalidDataException("Unused payload.");
        foreach (var path in names)
            for (int j = path.IndexOf('/'); j >= 0; j = path.IndexOf('/', j + 1))
                if (names.Contains(path[..j])) throw new InvalidDataException($"File/directory conflict at {path}.");
        // Bound cumulative disk arithmetic even for adversarial file tables.
        _ = Files.Sum(f => Math.Max(0, f.Before));
        _ = Total;
        Schedule(readers);
        return this;
    }

    // Consume each original before replacing it. Break cycles by staging a small
    // output and deferring its commit until the last reader of the original finishes.
    void Schedule(int[] readers)
    {
        Steps.Clear();
        Peak = 0;
        long occupied = 0;
        var ready = new PriorityQueue<int, long>();
        var pending = new SortedSet<(long size, int i)>();
        for (int i = 0; i < Files.Length; i++)
        {
            var f = Files[i];
            if (!f.Rewrite) continue;
            foreach (var p in f.Parts) if (p.Source == i) readers[i]--;
            pending.Add((f.After, i));
            if (readers[i] == 0) ready.Enqueue(i, f.After - Math.Max(0, f.Before));
        }
        void Commit(int i)
        {
            Steps.Add(new(i, true));
            occupied -= Math.Max(0, Files[i].Before);
        }
        while (pending.Count != 0)
        {
            int i = ready.Count > 0 ? ready.Dequeue() : pending.Min.i;
            var f = Files[i];
            pending.Remove((f.After, i));
            Steps.Add(new(i, false));
            occupied = checked(occupied + f.After);
            Peak = Math.Max(Peak, occupied);
            if (readers[i] == 0) Commit(i);
            foreach (var p in f.Parts)
            {
                int s = p.Source;
                if (s < 0 || s == i || --readers[s] != 0 || !Files[s].Rewrite) continue;
                var source = Files[s];
                if (pending.Contains((source.After, s))) ready.Enqueue(s, source.After - Math.Max(0, source.Before));
                else Commit(s);
            }
        }
        for (int i = 0; i < Files.Length; i++) if (Files[i].After == -1) Commit(i);
    }
}
