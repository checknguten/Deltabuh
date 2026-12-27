using System.Text.Json;

namespace SteamDelta;

sealed class Title
{
    public required Game Source { get; set; }
    public ClientFiles? Snapshot { get; set; }
    public Game? Target { get; set; }
    public long? Download { get; set; }
    public string Status { get; set; } = "Imported";
    public string? Output { get; set; }
}
sealed record Job(Game Source, Game Target, string Output)
{
    public static Job LoadRepair(string path, string folder)
    {
        var request = SteamDelta.Repair.Load(path);
        var target = request.Target;
        var name = $"{target.Stem}-{target.App}-repair-{Guid.NewGuid():N}.jpatch";
        return new(request.Installed, target, Path.Combine(folder, name)) { Repair = request };
    }

    public ClientFiles? Snapshot { get; init; }
    public FullInstall? Layout { get; init; }
    public bool Full { get; init; }
    public Repair? Repair { get; init; }
    public string State { get; set; } = "Queued";
    public string? Error { get; set; }
}

sealed class Store
{
    public static string Root => Directory.CreateDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamDelta")).FullName;
    public static string Cache => Directory.CreateDirectory(Path.Combine(Root, "Manifests")).FullName;
    static string PathName => Path.Combine(Root, "server.json");
    public List<Title> Games { get; set; } = [];
    public List<Job> Queue { get; set; } = [];
    public string Output { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SteamDelta");
    public int Parallel { get; set; } = 6;

    public static Store Load(string? path = null)
    {
        path ??= PathName;
        if (!File.Exists(path)) return new();
        try
        {
            var state = JsonSerializer.Deserialize<Store>(File.ReadAllBytes(path))!;
            foreach (var title in state.Games) title.Source.Validate();
            foreach (var job in state.Queue)
            {
                job.Source.Validate();
                job.Target.Validate();
                if (job.State == "Active") job.State = "Paused";
            }
            state.Parallel = Math.Clamp(state.Parallel, 1, 16);
            return state;
        }
        catch
        {
            File.Copy(path, path + ".damaged", true);
            return new();
        }
    }

    public void Save(string? path = null)
    {
        path ??= PathName;
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(this));
        File.Move(path + ".tmp", path, true);
    }
}
