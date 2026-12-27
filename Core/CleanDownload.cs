using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SteamDelta;

// A full plan has no original files. The first occurrence of each payload is
// the download itself. Further occurrences read directly from the staged tree.
public static class CleanDownload
{
    // A resumed file must not be a hard link to a file outside the staging tree.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct FileStandardInfo
    {
        [FieldOffset(16)] public uint NumberOfLinks;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileStandardInfo info, uint size);

    // Issued only after the entire hash-checked tree has been published.
    public sealed class Verified
    {
        internal Verified(Plan plan, string destination) => (Plan, Destination) = (plan, destination);
        public Plan Plan { get; }
        public string Destination { get; }
    }

    public static async Task<Verified> Run(Plan plan, string destination, int parallel,
        Func<Chunk, CancellationToken, Task<byte[]>> download, Action<Meter> report, CancellationToken token)
    {
        plan.Validate();
        if (plan.Files.Any(f => f.Before != -1) || !plan.From.Matches(plan.To))
            throw new InvalidDataException("A clean download requires a full manifest set.");
        destination = Path.GetFullPath(destination);
        Safe.NoLinks(destination);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("The game output already exists. Choose another output folder.");

        // Bind a partial directory to both the exact depot IDs and file layout.
        var fingerprint = Convert.ToHexString(SHA256.HashData(Package.Index(plan)));
        var stage = destination + ".partial-" + fingerprint[..24];
        Safe.NoLinks(stage);
        Directory.CreateDirectory(stage);
        var paths = plan.Files.Select(f => Path.GetFullPath(f.Path, stage)).ToArray();
        var expected = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existing = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        void Scan(string dir)
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(dir))
            {
                Safe.NoLinks(item);
                if (Directory.Exists(item)) Scan(item);
                else if (expected.Contains(item)) existing.Add(item, new FileInfo(item).Length);
                else throw new IOException($"Unexpected file in partial download: {item}");
            }
        }
        Scan(stage);
        if (Safe.Free(stage) < plan.Total - existing.Values.Sum()) throw new IOException("Insufficient space for game files.");

        var saved = new (string path, long offset)[plan.Missing.Length];
        var pending = new Queue<Task<byte[]>>();
        int next = 0, requested = 0;
        long done = 0, total = plan.Download;
        var width = Math.Clamp(parallel, 1, 16);
        var scratch = new byte[plan.Missing.Select(c => c.Size).DefaultIfEmpty().Max()];
        try
        {
            for (int i = 0; i < paths.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var f = plan.Files[i];
                var path = paths[i];
                Safe.NoLinks(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var output = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 65536);
                if (OperatingSystem.IsWindows() && existing.ContainsKey(path) &&
                    (!GetFileInformationByHandleEx(output.SafeFileHandle, 1, out var info, 24) || info.NumberOfLinks != 1))
                    throw new IOException($"Cannot safely resume a linked file: {f.Path}");
                if (output.Length > f.After) throw new IOException($"Oversized partial file: {f.Path}");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                foreach (var part in f.Parts)
                {
                    token.ThrowIfCancellationRequested();
                    int id = checked((int)part.Offset);
                    long offset = output.Position;
                    if (part.Source != -1 || id > next) throw new InvalidDataException("Unexpected full download layout.");
                    byte[] data = scratch;
                    if (output.Length - offset >= part.Size)
                    {
                        // Hash the existing prefix on resume, without fetching it again.
                        output.ReadExactly(data, 0, part.Size);
                        if (id == next)
                        {
                            if (pending.Count != 0) await pending.Dequeue();
                            else requested++;
                        }
                    }
                    else
                    {
                        if (id == next)
                        {
                            while (pending.Count < width && requested < plan.Missing.Length)
                                pending.Enqueue(download(plan.Missing[requested++], token));
                            data = await pending.Dequeue();
                            if (data.Length != part.Size) throw new InvalidDataException("Steam chunk size mismatch.");
                        }
                        else
                        {
                            var previous = saved[id];
                            if (previous.path == path)
                            {
                                output.Position = previous.offset;
                                output.ReadExactly(data, 0, part.Size);
                                output.Position = offset;
                            }
                            else
                            {
                                Safe.NoLinks(previous.path);
                                using var input = File.OpenRead(previous.path);
                                input.Position = previous.offset;
                                input.ReadExactly(data, 0, part.Size);
                            }
                        }
                        output.Write(data, 0, part.Size);
                    }
                    hash.AppendData(data, 0, part.Size);
                    if (id == next)
                    {
                        saved[next++] = (path, offset);
                        done += plan.Missing[id].Compressed;
                        report(new(f.Path, done, total));
                    }
                }
                if (!hash.GetHashAndReset().AsSpan().SequenceEqual(f.Hash))
                {
                    output.SetLength(0);
                    throw new InvalidDataException($"Steam file hash mismatch: {f.Path}. Retry to download it again.");
                }
            }
        }
        finally
        {
            try { await Task.WhenAll(pending); } catch when (pending.Count > 0) { }
        }
        token.ThrowIfCancellationRequested();
        Directory.Move(stage, destination);
        return new Verified(plan, destination);
    }
}
