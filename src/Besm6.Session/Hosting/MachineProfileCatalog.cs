using System.Text.Json;
using Besm6.Runtime.Configuration;

namespace Besm6.Session.Hosting;

/// <summary>Application-configured machine profile/mode entry shared by Web and TUI.</summary>
public sealed record MachineProfile(
    string Id,
    string Label,
    string Group,
    string MachineModel,
    string Speed,
    string Mode,
    long InstructionLimit,
    long WallClockLimitMs,
    bool GuestClock,
    bool Statistics,
    bool AutoRefresh,
    bool DecodeMemory,
    bool Jit,
    bool OsProfile,
    bool LiveOs,
    string? DefaultExample = null,
    string? ShortLabel = null);

/// <summary>Loads machine profiles from the application profiles.json configuration.</summary>
public sealed class MachineProfileCatalog
{
    private readonly Dictionary<string, MachineProfile> _byId;

    public IReadOnlyList<MachineProfile> Profiles { get; }

    public MachineProfileCatalog(IEnumerable<MachineProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var list = profiles.ToList();
        if (list.Count == 0) throw new ArgumentException("Profile configuration is empty.", nameof(profiles));
        _byId = new Dictionary<string, MachineProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (MachineProfile profile in list)
        {
            Validate(profile);
            if (!_byId.TryAdd(profile.Id, profile))
                throw new ArgumentException($"Duplicate profile id '{profile.Id}'.", nameof(profiles));
        }
        Profiles = list;
    }

    public MachineProfile Get(string id) =>
        _byId.TryGetValue(id, out MachineProfile? profile)
            ? profile
            : throw new ArgumentException($"Unknown machine profile '{id}'.", nameof(id));

    public bool TryGet(string id, out MachineProfile profile) =>
        _byId.TryGetValue(id, out profile!);

    public static MachineProfileCatalog Load(string? path = null)
    {
        string file = path is { Length: > 0 }
            ? Path.GetFullPath(path)
            : DefaultPath();
        if (!File.Exists(file))
            throw new FileNotFoundException("Machine profile configuration not found: " + file);
        string json = File.ReadAllText(file);
        return Parse(json);
    }

    public static MachineProfileCatalog Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var document = JsonSerializer.Deserialize<ProfileFile>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        }) ?? throw new ArgumentException("Machine profile configuration is invalid JSON.", nameof(json));
        if (document.Profiles is not { Length: > 0 } profiles)
            throw new ArgumentException("Machine profile configuration must contain a non-empty 'profiles' array.", nameof(json));
        return new MachineProfileCatalog(profiles);
    }

    public static string DefaultPath()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "profiles.json");
        if (File.Exists(local)) return local;
        if (RepositoryPaths.TryRoot is { } root)
        {
            string repo = Path.Combine(root, "src", "Besm6.Session", "profiles.json");
            if (File.Exists(repo)) return repo;
        }
        return local;
    }

    private static void Validate(MachineProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.Id)) throw new ArgumentException("Profile id is required.");
        if (string.IsNullOrWhiteSpace(profile.Label)) throw new ArgumentException($"Profile '{profile.Id}' label is required.");
        if (string.IsNullOrWhiteSpace(profile.MachineModel)) throw new ArgumentException($"Profile '{profile.Id}' machineModel is required.");
        if (profile.Speed is not ("max" or "original" or "virtual"))
            throw new ArgumentException($"Profile '{profile.Id}' speed must be max, original or virtual.");
        if (profile.Mode is not ("full" or "debug"))
            throw new ArgumentException($"Profile '{profile.Id}' mode must be full or debug.");
        if (profile.InstructionLimit is < 0 or > 1_000_000_000)
            throw new ArgumentException($"Profile '{profile.Id}' instructionLimit is out of range.");
        if (profile.WallClockLimitMs is < 0 or > 3_600_000)
            throw new ArgumentException($"Profile '{profile.Id}' wallClockLimitMs is out of range.");
        if (profile.OsProfile && string.IsNullOrWhiteSpace(profile.DefaultExample))
            throw new ArgumentException($"OS profile '{profile.Id}' requires defaultExample.");
    }

    private sealed class ProfileFile
    {
        public MachineProfile[]? Profiles { get; set; }
    }
}
