using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SteamDelta;

// An optional .jinfo trailer. Only imported titles and queued jobs keep this data.
// Never put a directory inventory in a patch, checklist or repair request.
public sealed record ClientFiles(string Salt, Dictionary<string, long>? Lengths, uint[] PendingDlc)
{
    const int MaxFiles = 250_000;
    const int MaxBytes = 20 << 20;
    string Key(string relative) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Salt + relative.Replace('\\', '/').ToUpperInvariant())).AsSpan(0, 16));

    public long Length(string relative) =>
        (Lengths ?? throw new InvalidOperationException("File list unavailable.")).GetValueOrDefault(Key(relative), -1);

    internal static ClientFiles Capture(Installation local)
    {
        var result = new ClientFiles(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), null, local.PendingDlc);
        if (local.Game.Dlc is not { Count: > 0 }) return result;
        try
        {
            Safe.NoLinks(local.Folder);
            var files = new Dictionary<string, long>();
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var file in new DirectoryInfo(local.Folder).EnumerateFiles("*", options))
            {
                if (files.Count == MaxFiles ||
                    !files.TryAdd(result.Key(Path.GetRelativePath(local.Folder, file.FullName)), file.Length))
                    return result;
            }
            return result with { Lengths = files };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return result; // Never report missing files from an incomplete directory walk.
        }
    }

    internal void Write(BinaryWriter writer)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(this);
        writer.Write("DLC1"u8);
        writer.Write(SHA256.HashData(data));
        writer.Write(data);
    }

    internal static ClientFiles? Read(BinaryReader reader)
    {
        var remaining = reader.BaseStream.Length - reader.BaseStream.Position;
        if (remaining == 0) return null;
        if (remaining is <= 36 or > MaxBytes || !reader.ReadBytes(4).AsSpan().SequenceEqual("DLC1"u8))
            throw new InvalidDataException("Invalid client DLC information.");
        var digest = reader.ReadBytes(32);
        var data = reader.ReadBytes((int)remaining - 36);
        if (!SHA256.HashData(data).AsSpan().SequenceEqual(digest))
            throw new InvalidDataException("Damaged client DLC information. Export again.");
        var result = JsonSerializer.Deserialize<ClientFiles>(data);
        if (result?.Salt is not { Length: 32 } || result.PendingDlc is not { Length: <= 2000 } ||
            result.Lengths is { Count: > MaxFiles } || result.Lengths?.Any(p => p.Key.Length != 32 || p.Value < 0) == true)
            throw new InvalidDataException("Invalid client file list.");
        return result;
    }
}
