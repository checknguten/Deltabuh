using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SteamDelta;

public static class Safe
{
    static readonly Regex Device = new(@"^(CON|PRN|AUX|NUL|CLOCK\$|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³]) *(?:\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static void Relative(string name)
    {
        if (name.Length is 0 or > 1000 || name.Any(ch => ch < 32 || "<>:\"\\|?*".Contains(ch)))
            throw new InvalidDataException("Unsafe game path.");
        foreach (var part in name.Split('/'))
            if (part.Length is 0 or > 255 || part.EndsWith(' ') || part.EndsWith('.') ||
                Device.IsMatch(part) || Regex.IsMatch(part, @"~\d")) throw new InvalidDataException($"Unsupported path: {name}");
    }

    public static long Free(string path) => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;

    public static void NoLinks(string path)
    {
        for (string? item = path; item != null; item = Path.GetDirectoryName(item))
        {
            try
            {
                if (File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"Linked paths are not supported: {item}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}

public static class Apply
{
    public static string[] Check(Plan plan, string root, Game game, long available)
    {
        if (!plan.From.Matches(game)) throw new InvalidDataException("AppID, installed build, branch or depot manifests do not match.");
        if (!Directory.Exists(root) || Path.GetFullPath(root).StartsWith(@"\\") || Path.GetPathRoot(Path.GetFullPath(root)) == Path.GetFullPath(root))
            throw new InvalidDataException("Choose a local game directory.");
        if (available < plan.Peak) throw new IOException("Insufficient space for reconstruction.");
        var paths = new string[plan.Files.Length];
        for (int i = 0; i < paths.Length; i++)
        {
            var f = plan.Files[i];
            Safe.Relative(f.Path);
            var path = paths[i] = Path.GetFullPath(f.Path, Path.GetFullPath(root));
            Safe.NoLinks(path);
            if (Directory.Exists(path)) throw new IOException($"Expected a file at {f.Path}.");
            var info = new FileInfo(path);
            if (f.Before == -1 ? info.Exists : !info.Exists || info.Length != f.Before)
                throw new IOException($"Missing, conflicting or wrong-sized game file: {f.Path}");
            if (info.Exists && (f.Rewrite || f.After < 0) && info.IsReadOnly)
                throw new IOException($"File is read-only: {f.Path}");
            for (var dir = info.Directory; dir != null && !dir.Exists; dir = dir.Parent)
                if (File.Exists(dir.FullName)) throw new IOException($"File blocks directory: {dir.Name}");
        }
        return paths;
    }

    // Explicit, read-only diagnostic. Steam may still record the old build, so
    // require the AppID and compare actual bytes to the exact target manifests.
    public static void VerifyTarget(Package package, string root, Game installed, Action<Meter> report, CancellationToken token)
    {
        var result = Repair.Scan(package, root, installed, report, token);
        if (result.Problems.Count > 0) throw new InvalidDataException($"{result.Problems.Count} problem(s). First: {result.Problems[0]}");
    }

    public static void Run(Package package, string root, Game installed, Action<Meter> report, CancellationToken token, Action? starting = null)
    {
        if (!package.CanApply) throw new InvalidDataException("Create a new patch with Steam file hashes before applying.");
        var plan = package.Plan;
        var paths = Check(plan, root, installed, Safe.Free(root));
        token.ThrowIfCancellationRequested();
        starting?.Invoke();
        var staged = new Dictionary<int, string>();
        long total = plan.Work, done = 0;
        var buffer = new byte[plan.Files.SelectMany(f => f.Parts).Select(p => p.Size).DefaultIfEmpty().Max()];
        try
        {
            foreach (var (i, commit) in plan.Steps)
            {
                token.ThrowIfCancellationRequested();
                var f = plan.Files[i];
                var path = paths[i];
                Safe.NoLinks(path);
                if (commit)
                {
                    if (f.After == -1) File.Delete(path);
                    else
                    {
                        Safe.NoLinks(staged[i]);
                        File.Move(staged[i], path, f.Before >= 0);
                        staged.Remove(i);
                    }
                    continue;
                }
                if (Safe.Free(root) < f.After) throw new IOException("Free space changed during installation.");
                string folder = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(folder);
                var temp = Path.Combine(folder, $".sd-{Guid.NewGuid():N}.tmp");
                using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
                staged.Add(i, temp);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                FileStream? input = null;
                int current = -1;
                try
                {
                    foreach (var part in f.Parts)
                    {
                        token.ThrowIfCancellationRequested();
                        var data = buffer.AsSpan(0, part.Size);
                        if (part.Source < 0) package.Read((int)part.Offset, data);
                        else
                        {
                            if (current != part.Source)
                            {
                                input?.Dispose();
                                current = part.Source;
                                Safe.NoLinks(paths[current]);
                                input = File.OpenRead(paths[current]);
                            }
                            if (input!.Position != part.Offset) input.Position = part.Offset;
                            input.ReadExactly(data);
                        }
                        hash.AppendData(data);
                        output.Write(data);
                        report(new(f.Path, done += part.Size, total));
                    }
                }
                finally { input?.Dispose(); }
                if (!hash.GetHashAndReset().AsSpan().SequenceEqual(f.Hash))
                    throw new InvalidDataException($"Steam hash mismatch in {f.Path}. Original file retained. Verify in Steam.");
                output.Flush();
            }
        }
        finally
        {
            foreach (var file in staged.Values)
                try { Safe.NoLinks(file); File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
