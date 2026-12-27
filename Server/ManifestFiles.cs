using SteamKit2;

namespace SteamDelta;

static class ManifestFiles
{
    internal static Entry[] Read(DepotManifest m)
    {
        uint id = m.DepotID;
        if (m.FilenamesEncrypted || m.Files == null) throw new InvalidDataException($"Depot {id} needs decoded filenames.");
        var files = new List<Entry>();
        foreach (var file in m.Files)
        {
            if (!string.IsNullOrEmpty(file.LinkTarget) || file.Flags.HasFlag(EDepotFileFlag.Symlink))
                throw new InvalidDataException($"Depot {id} contains unsupported links.");
            if (file.Flags.HasFlag(EDepotFileFlag.Directory)) continue;
            files.Add(new(file.FileName.Replace('\\', '/'), checked((long)file.TotalSize),
                file.Chunks.OrderBy(c => c.Offset).Select(c => new Chunk(Convert.ToHexString(c.ChunkID!),
                    checked((long)c.Offset), checked((int)c.UncompressedLength), id, c.CompressedLength, c.Checksum)).ToArray(),
                file.TotalSize == 0 ? System.Security.Cryptography.SHA1.HashData(Array.Empty<byte>()) :
                file.FileHash is { Length: 20 } ? file.FileHash : throw new InvalidDataException($"Missing Steam file hash: {file.FileName}")));
        }
        return files.ToArray();
    }

}
