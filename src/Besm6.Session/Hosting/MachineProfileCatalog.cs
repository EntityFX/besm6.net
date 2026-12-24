using System.Text.Json;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Machine;
using Besm6.Session.Launch;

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
    string? ShortLabel = null,
    string? Scenario = null,
    string? Environment = null,
    string? OsFamily = null,
    string? ExecutionModel = null,
    bool? KeepOsReady = null,
    string[]? Aliases = null,
    string[]? ConfigurableFields = null);

/// <summary>Loads machine profiles from the application profiles.json configuration.</summary>
public sealed class MachineProfileCatalog
{
    public const int CurrentSchemaVersion = 1;
    public const int LegacySchemaVersion = 0;

    private readonly Dictionary<string, MachineProfile> _byId;
    private readonly Dictionary<string, MachineProfile> _byAlias;

    public IReadOnlyList<MachineProfile> Profiles { get; }

    /// <summary>Profile file schema version; legacy files without schemaVersion are read as version 0.</summary>
    public int SchemaVersion { get; }

    public MachineProfileCatalog(IEnumerable<MachineProfile> profiles) : this(profiles, LegacySchemaVersion)
    {
    }

    public MachineProfileCatalog(IEnumerable<MachineProfile> profiles, int schemaVersion)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        if (schemaVersion is not (LegacySchemaVersion or CurrentSchemaVersion))
        {
            throw new ArgumentException(
                $"Unsupported profiles schemaVersion '{schemaVersion}'. Supported versions: {CurrentSchemaVersion} " +
                $"(legacy files without schemaVersion are read as version {LegacySchemaVersion}).",
                nameof(schemaVersion));
        }
        SchemaVersion = schemaVersion;
        var list = profiles.ToList();
        if (list.Count == 0) throw new ArgumentException("Profile configuration is empty.", nameof(profiles));
        _byId = new Dictionary<string, MachineProfile>(StringComparer.OrdinalIgnoreCase);
        _byAlias = new Dictionary<string, MachineProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (MachineProfile profile in list)
        {
            Validate(profile);
            if (!_byId.TryAdd(profile.Id, profile))
                throw new ArgumentException($"Duplicate profile id '{profile.Id}'.", nameof(profiles));
        }
        foreach (MachineProfile profile in list)
        {
            if (profile.Aliases is null) continue;
            foreach (string alias in profile.Aliases)
            {
                if (string.IsNullOrWhiteSpace(alias))
                    throw new ArgumentException($"Profile '{profile.Id}' contains an empty alias.", nameof(profiles));
                if (_byId.ContainsKey(alias))
                    throw new ArgumentException(
                        $"Profile '{profile.Id}' alias '{alias}' conflicts with a profile id.", nameof(profiles));
                if (!_byAlias.TryAdd(alias, profile))
                    throw new ArgumentException(
                        $"Duplicate profile alias '{alias}' on profile '{profile.Id}'.", nameof(profiles));
            }
        }
        Profiles = list;
    }

    public MachineProfile Get(string id) =>
        TryGet(id, out MachineProfile? profile)
            ? profile
            : throw new ArgumentException($"Unknown machine profile '{id}'.", nameof(id));

    public bool TryGet(string id, out MachineProfile profile)
    {
        if (id is not null && _byId.TryGetValue(id, out MachineProfile? direct))
        {
            profile = direct;
            return true;
        }
        if (id is not null && _byAlias.TryGetValue(id, out MachineProfile? aliased))
        {
            profile = aliased;
            return true;
        }
        profile = null!;
        return false;
    }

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
        int schemaVersion = document.SchemaVersion ?? LegacySchemaVersion;
        if (schemaVersion is not (LegacySchemaVersion or CurrentSchemaVersion))
        {
            throw new ArgumentException(
                $"Unsupported profiles schemaVersion '{schemaVersion}'. Supported versions: {CurrentSchemaVersion} " +
                $"(legacy files without schemaVersion are read as version {LegacySchemaVersion}).",
                nameof(json));
        }
        if (document.Profiles is not { Length: > 0 } profiles)
            throw new ArgumentException("Machine profile configuration must contain a non-empty 'profiles' array.", nameof(json));
        return new MachineProfileCatalog(profiles, schemaVersion);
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
        if (profile.Scenario is not null &&
            (!Enum.TryParse<LaunchScenario>(profile.Scenario, ignoreCase: true, out LaunchScenario scenario) ||
             !Enum.IsDefined(scenario)))
            throw new ArgumentException($"Profile '{profile.Id}' scenario '{profile.Scenario}' is unknown.");
        if (profile.Environment is not null &&
            (!Enum.TryParse<LaunchEnvironment>(profile.Environment, ignoreCase: true, out LaunchEnvironment environment) ||
             !Enum.IsDefined(environment)))
            throw new ArgumentException($"Profile '{profile.Id}' environment '{profile.Environment}' is unknown.");
        if (profile.OsFamily is not null &&
            (!Enum.TryParse<LaunchOsFamily>(profile.OsFamily, ignoreCase: true, out LaunchOsFamily family) ||
             !Enum.IsDefined(family)))
            throw new ArgumentException($"Profile '{profile.Id}' osFamily '{profile.OsFamily}' is unknown.");
        if (profile.ExecutionModel is not null &&
            (!Enum.TryParse<MachineExecutionModel>(profile.ExecutionModel, ignoreCase: true,
                 out MachineExecutionModel executionModel) || !Enum.IsDefined(executionModel)))
            throw new ArgumentException($"Profile '{profile.Id}' executionModel '{profile.ExecutionModel}' is unknown.");
    }

    private sealed class ProfileFile
    {
        public int? SchemaVersion { get; set; }
        public MachineProfile[]? Profiles { get; set; }
    }
}
