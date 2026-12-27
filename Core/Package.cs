using System.Security.Cryptography;
using System.Text;

namespace SteamDelta;

public record Meter(string Stage, long Done, long Total);
public sealed class Package : IDisposable
{
    const int MaxIndex = 256 << 20;
    readonly FileStream stream;
    readonly long[] offsets;
    public Plan Plan { get; }
    public bool CanApply => Version == 2 && !Checklist;
    public bool Checklist { get; }
    public int Version { get; }
    public long Size => stream.Length;

    internal static byte[] Index(Plan plan)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        Info.Write(w, plan.From);
        Info.Write(w, plan.To);
        w.Write(plan.Peak);
        w.Write(plan.Missing.Length);
        foreach (var c in plan.Missing)
        {
            w.Write(Convert.FromHexString(c.Id));
            w.Write(c.Size);
            w.Write(c.Depot);
            w.Write(c.Compressed);
            w.Write(c.Checksum);
        }
        w.Write(plan.Files.Length);
        foreach (var f in plan.Files)
        {
            var name = Encoding.UTF8.GetBytes(f.Path);
            w.Write(name.Length);
            w.Write(name);
            w.Write(f.Before);
            w.Write(f.After);
            w.Write(f.Rewrite);
            if (f.After >= 0)
            {
                if (f.Hash is not { Length: 20 }) throw new InvalidDataException($"Missing target hash: {f.Path}");
                w.Write(f.Hash);
            }
            w.Write(f.Parts.Length);
            foreach (var p in f.Parts)
            {
                w.Write(p.Source);
                w.Write(p.Offset);
                w.Write(p.Size);
            }
        }
        if (buffer.Length > MaxIndex) throw new InvalidDataException("Patch index too large.");
        return buffer.ToArray();
    }

    static Plan Decode(byte[] index, int version)
    {
        using var r = new BinaryReader(new MemoryStream(index));
        int Count(int limit, int stride)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > limit || n > (r.BaseStream.Length - r.BaseStream.Position) / stride)
                throw new InvalidDataException("Invalid patch table length.");
            return n;
        }
        var from = Info.Read(r);
        var to = Info.Read(r);
        long peak = r.ReadInt64();
        var chunks = new Chunk[Count(Plan.MaxPieces, 36)];
        for (int i = 0; i < chunks.Length; i++)
            chunks[i] = new(Convert.ToHexString(r.ReadBytes(20)), 0, r.ReadInt32(), r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32());
        var files = new Change[Count(Plan.MaxFiles, 25)];
        var utf = new UTF8Encoding(false, true);
        int remaining = Plan.MaxPieces;
        for (int i = 0; i < files.Length; i++)
        {
            var name = utf.GetString(r.ReadBytes(Count(4096, 1)));
            long before = r.ReadInt64(), after = r.ReadInt64();
            bool write = r.ReadBoolean();
            byte[]? hash = version >= 2 && after >= 0 ? r.ReadBytes(20) : null;
            var parts = new Piece[Count(remaining, 16)];
            remaining -= parts.Length;
            for (int j = 0; j < parts.Length; j++) parts[j] = new(r.ReadInt32(), r.ReadInt64(), r.ReadInt32());
            files[i] = new(name, before, after, write, parts, hash);
        }
        var plan = new Plan(from, to, files, chunks).Validate();
        if (r.BaseStream.Position != index.Length || plan.Peak != peak) throw new InvalidDataException("Inconsistent patch index.");
        return plan;
    }

    static byte[] ReadIndex(BinaryReader r, out int version, out bool checklist)
    {
        var magic = r.ReadBytes(4).AsSpan();
        checklist = magic.SequenceEqual("JCHK"u8);
        version = r.ReadInt32();
        if (checklist ? version is not (2 or 3) : !magic.SequenceEqual("JPTC"u8) || version is not (1 or 2))
            throw new InvalidDataException("Unsupported patch format or version.");
        int n = r.ReadInt32();
        if (n is < 1 or > MaxIndex || n > r.BaseStream.Length - 44) throw new InvalidDataException("Invalid patch index length.");
        byte[] digest = r.ReadBytes(32), data = r.ReadBytes(n);
        if (!SHA256.HashData(data).AsSpan().SequenceEqual(digest)) throw new InvalidDataException("Damaged patch index.");
        return data;
    }

    public Package(string path)
    {
        stream = File.OpenRead(path);
        try
        {
            using var r = new BinaryReader(stream, Encoding.UTF8, true);
            var index = ReadIndex(r, out int version, out bool checklist);
            Version = version;
            Checklist = checklist;
            Plan = Decode(index, version);
            if (Checklist && (!Plan.From.Matches(Plan.To) || (version == 2 ? Plan.Steps.Count != 0 : Plan.Files.Any(f => f.Before != -1))))
                throw new InvalidDataException("Invalid check file.");
            offsets = new long[Checklist ? 0 : Plan.Missing.Length];
            long pos = stream.Position;
            for (int i = 0; i < offsets.Length; i++)
            {
                offsets[i] = pos;
                pos += Plan.Missing[i].Size + 32;
            }
            if (pos + 4 != Size) throw new InvalidDataException("Incorrect patch length.");
            stream.Position = pos;
            if (!r.ReadBytes(4).AsSpan().SequenceEqual("DONE"u8)) throw new InvalidDataException("Unfinished patch.");
        }
        catch { stream.Dispose(); throw; }
    }

    internal void Read(int i, Span<byte> data)
    {
        stream.Position = offsets[i];
        stream.ReadExactly(data);
        Span<byte> expected = stackalloc byte[32];
        stream.ReadExactly(expected);
        if (!SHA256.HashData(data).AsSpan().SequenceEqual(expected)) throw new InvalidDataException($"Damaged patch chunk {i}.");
    }

    public void Verify(Action<Meter> report, CancellationToken token)
    {
        if (Checklist) throw new InvalidDataException("This is a check file, not a patch.");
        var buffer = new byte[Plan.Missing.Select(c => c.Size).DefaultIfEmpty().Max()];
        long total = Plan.Payload, done = 0;
        for (int i = 0; i < offsets.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            int size = Plan.Missing[i].Size;
            Read(i, buffer.AsSpan(0, size));
            report(new("Verifying", done += size, total));
        }
    }

    static void WriteHeader(FileStream file, byte[] index, bool checklist, int version = 2)
    {
        using var w = new BinaryWriter(file, Encoding.UTF8, true);
        w.Write(checklist ? "JCHK"u8 : "JPTC"u8);
        w.Write(version);
        w.Write(index.Length);
        w.Write(SHA256.HashData(index));
        w.Write(index);
    }

    public static void WriteChecks(Plan target, string destination)
    {
        bool completeLayout = target.Validate().Files.All(f => f.Before == -1);
        if ((!completeLayout && target.Steps.Count != 0) || !target.From.Matches(target.To))
            throw new InvalidDataException("Expected an unchanged target manifest set.");
        using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        WriteHeader(file, Index(target), true, completeLayout ? 3 : 2);
        file.Write("DONE"u8);
    }

    public static async Task Write(Plan plan, string destination, int parallel,
        Func<Chunk, CancellationToken, Task<byte[]>> download, Action<Meter> report, CancellationToken token)
    {
        var index = Index(plan.Validate());
        string partial = destination + ".partial";
        if (File.Exists(destination)) throw new IOException("Patch already exists. Select a different output location.");
        await using (var file = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 65536, true))
        {
            if (file.Length == 0)
            {
                WriteHeader(file, index, false);
                file.Flush(true);
            }
            else
            {
                using var r = new BinaryReader(file, Encoding.UTF8, true);
                var saved = ReadIndex(r, out int version, out bool checklist);
                if (version != 2 || checklist || !index.AsSpan().SequenceEqual(saved))
                    throw new InvalidDataException("Different or legacy partial patch. Finish with its original server or remove and requeue.");
            }
            // Only complete records can be resumed. Check the last one in case the
            // previous process exited between extending the file and flushing data.
            var chunks = plan.Missing;
            int start = 0;
            long done = 0, total = plan.Download;
            while (start < chunks.Length && file.Length - file.Position >= chunks[start].Size + 32)
            {
                file.Position += chunks[start].Size + 32;
                done += chunks[start++].Compressed;
            }
            if (start > 0)
            {
                var last = chunks[start - 1];
                file.Position -= last.Size + 32;
                var data = new byte[last.Size];
                file.ReadExactly(data);
                var hash = new byte[32];
                file.ReadExactly(hash);
                if (!SHA256.HashData(data).AsSpan().SequenceEqual(hash))
                {
                    start--;
                    done -= last.Compressed;
                    file.Position -= last.Size + 32;
                }
            }
            file.SetLength(file.Position);
            if (Safe.Free(partial) < chunks.Skip(start).Sum(c => c.Size + 32L) + 4) throw new IOException("Not enough space in the patch output folder.");
            report(new("Downloading", done, total));
            var width = Math.Clamp(parallel, 1, 16);
            // Keep at most one window in flight. Write in index order so a
            // resumed job can locate its first missing record without a bitmap.
            var pending = new Queue<Task<byte[]>>();
            int next = start;
            try
            {
                for (int i = start; i < chunks.Length; i++)
                {
                    while (!token.IsCancellationRequested && next < chunks.Length && pending.Count < width)
                        pending.Enqueue(download(chunks[next++], token));
                    // Finish the ordered prefix already in flight before pausing.
                    if (pending.Count == 0) token.ThrowIfCancellationRequested();
                    byte[] bytes = await pending.Dequeue();
                    if (bytes.Length != chunks[i].Size) throw new InvalidDataException("Steam chunk size mismatch.");
                    await file.WriteAsync(bytes);
                    await file.WriteAsync(SHA256.HashData(bytes));
                    report(new("Downloading", done += chunks[i].Compressed, total));
                }
            }
            finally
            {
                // Drain outstanding requests before the sequential queue advances.
                try { await Task.WhenAll(pending); } catch when (pending.Count > 0) { }
            }
            token.ThrowIfCancellationRequested();
            file.Write("DONE"u8);
            file.Flush(true);
        }
        File.Move(partial, destination);
    }
    public void Dispose() => stream.Dispose();
}
