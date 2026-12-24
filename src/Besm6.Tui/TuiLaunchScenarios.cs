using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Tui;

/// <summary>First-level scenario or an advanced legacy profile exposed in the TUI launch selector.</summary>
public sealed record TuiLaunchScenarioEntry(
    string ProfileId,
    string Title,
    string Description,
    LaunchScenario Scenario,
    LaunchEnvironment Environment,
    LaunchOsFamily OsFamily,
    bool IsAdvanced);

/// <summary>
/// Builds the TUI first level (four scenarios) and the advanced configuration list from the
/// shared profile catalog, launch planner and legacy adapter. Legacy profile IDs and aliases
/// remain selectable; meaning is taken from the resolved plan instead of parsing profile IDs.
/// </summary>
public sealed class TuiLaunchScenarioCatalog
{
    private readonly MachineProfileCatalog _catalog;
    private readonly List<TuiLaunchScenarioEntry> _scenarios = [];
    private readonly List<TuiLaunchScenarioEntry> _advanced = [];
    private readonly Dictionary<string, TuiLaunchScenarioEntry> _byProfileId = new(StringComparer.OrdinalIgnoreCase);

    public TuiLaunchScenarioCatalog(MachineProfileCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
        var planner = new LaunchPlanner(catalog);
        var candidates = new List<Candidate>();
        foreach (MachineProfile profile in catalog.Profiles)
        {
            LaunchRequest request = LegacyLaunchAdapter.FromProfile(catalog, profile.Id);
            LaunchResolution resolution = planner.Resolve(request);
            LaunchScenario scenario = resolution.Plan?.Scenario ?? request.Scenario ?? LaunchScenario.HostedDubna;
            candidates.Add(new Candidate(profile, resolution, scenario));
        }

        var pinned = new List<(LaunchScenario Scenario, Candidate Candidate)>();
        foreach (LaunchScenario scenario in new[]
                 {
                     LaunchScenario.HostedDubna,
                     LaunchScenario.OsDubna,
                     LaunchScenario.OsDispak,
                     LaunchScenario.StandaloneMachine,
                 })
        {
            Candidate? candidate = ChoosePinned(scenario, candidates);
            if (candidate is not null) pinned.Add((scenario, candidate));
        }

        var pinnedIds = new HashSet<string>(pinned.Select(item => item.Candidate.Profile.Id),
            StringComparer.OrdinalIgnoreCase);
        foreach ((LaunchScenario scenario, Candidate candidate) in pinned)
        {
            (string title, string description) = DescribeScenario(scenario);
            var entry = new TuiLaunchScenarioEntry(candidate.Profile.Id, title, description, scenario,
                ResolvedEnvironment(candidate), ResolvedOsFamily(candidate), IsAdvanced: false);
            _scenarios.Add(entry);
            _byProfileId[candidate.Profile.Id] = entry;
        }
        foreach (Candidate candidate in candidates)
        {
            if (pinnedIds.Contains(candidate.Profile.Id)) continue;
            string title = candidate.Profile.ShortLabel ?? candidate.Profile.Label;
            var entry = new TuiLaunchScenarioEntry(candidate.Profile.Id, title,
                candidate.Profile.Label, candidate.Scenario,
                ResolvedEnvironment(candidate), ResolvedOsFamily(candidate), IsAdvanced: true);
            _advanced.Add(entry);
            _byProfileId[candidate.Profile.Id] = entry;
        }
        AllEntries = [.. _scenarios, .. _advanced];
    }

    public MachineProfileCatalog Catalog => _catalog;

    /// <summary>Four first-level scenario entries in presentation order.</summary>
    public IReadOnlyList<TuiLaunchScenarioEntry> Scenarios => _scenarios;

    /// <summary>Remaining catalog profiles kept accessible without losing any legacy ID.</summary>
    public IReadOnlyList<TuiLaunchScenarioEntry> Advanced => _advanced;

    /// <summary>Scenarios first, then advanced configurations (dropdown order).</summary>
    public IReadOnlyList<TuiLaunchScenarioEntry> AllEntries { get; }

    /// <summary>Profile selected by default (the hosted Dubna scenario).</summary>
    public TuiLaunchScenarioEntry DefaultEntry =>
        _scenarios.Count > 0
            ? _scenarios[0]
            : AllEntries.Count > 0
                ? AllEntries[0]
                : throw new InvalidOperationException("The profile catalog is empty.");

    public string DefaultProfileId => DefaultEntry.ProfileId;

    /// <summary>Resolves a profile ID or legacy alias to its selector entry.</summary>
    public bool TryResolveEntry(string? profileIdOrAlias, out TuiLaunchScenarioEntry entry)
    {
        if (string.IsNullOrWhiteSpace(profileIdOrAlias) || !_catalog.TryGet(profileIdOrAlias, out MachineProfile profile))
        {
            entry = null!;
            return false;
        }
        return _byProfileId.TryGetValue(profile.Id, out entry!);
    }

    public TuiLaunchScenarioEntry ResolveEntry(string profileIdOrAlias) =>
        TryResolveEntry(profileIdOrAlias, out TuiLaunchScenarioEntry entry)
            ? entry
            : throw new ArgumentException($"Unknown machine profile '{profileIdOrAlias}'.", nameof(profileIdOrAlias));

    private static Candidate? ChoosePinned(LaunchScenario scenario, List<Candidate> candidates)
    {
        Candidate? exact = candidates.FirstOrDefault(candidate =>
            candidate.Scenario == scenario && MatchesPinnedShape(scenario, candidate.Resolution.Plan));
        return exact ?? candidates.FirstOrDefault(candidate => candidate.Scenario == scenario);
    }

    private static bool MatchesPinnedShape(LaunchScenario scenario, ResolvedLaunchPlan? plan)
    {
        if (plan is null) return false;
        return scenario switch
        {
            LaunchScenario.HostedDubna => plan.Environment == LaunchEnvironment.HostedSession &&
                plan.Machine.Id == MachineConfigurationId.HostedDubnaFunctional,
            LaunchScenario.OsDubna => plan.Environment == LaunchEnvironment.NativeOsSession &&
                plan.OsFamily == LaunchOsFamily.Dubna &&
                plan.Machine.ExecutionModel == Besm6.Runtime.Machine.MachineExecutionModel.Functional,
            LaunchScenario.OsDispak => plan.Environment == LaunchEnvironment.NativeOsSession &&
                plan.OsFamily == LaunchOsFamily.Dispak &&
                plan.Machine.ExecutionModel == Besm6.Runtime.Machine.MachineExecutionModel.Functional,
            LaunchScenario.StandaloneMachine => plan.Environment == LaunchEnvironment.StandaloneMachine,
            _ => false,
        };
    }

    private static (string Title, string Description) DescribeScenario(LaunchScenario scenario) => scenario switch
    {
        LaunchScenario.HostedDubna => ("Программа Дубны (hosted, по умолчанию)",
            "Без загрузки ОС: сервисы и экстракоды предоставляет эмулятор."),
        LaunchScenario.OsDubna => ("ОС Дубна",
            "Настоящая гостевая ОС Дубна и её единая очередь заданий."),
        LaunchScenario.OsDispak => ("ОС Диспак",
            "Настоящая гостевая ОС Диспак и её единая очередь заданий."),
        LaunchScenario.StandaloneMachine => ("Самостоятельная машина",
            "Машинная программа или JSON-конфигурация; ОС не обязательна."),
        _ => (scenario.ToString(), ""),
    };

    private static LaunchEnvironment ResolvedEnvironment(Candidate candidate) =>
        candidate.Resolution.Plan?.Environment ??
        (candidate.Scenario == LaunchScenario.StandaloneMachine
            ? LaunchEnvironment.StandaloneMachine
            : candidate.Scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak
                ? LaunchEnvironment.NativeOsSession
                : LaunchEnvironment.HostedSession);

    private static LaunchOsFamily ResolvedOsFamily(Candidate candidate) =>
        candidate.Resolution.Plan?.OsFamily ?? candidate.Scenario switch
        {
            LaunchScenario.OsDubna => LaunchOsFamily.Dubna,
            LaunchScenario.OsDispak => LaunchOsFamily.Dispak,
            _ => LaunchOsFamily.None,
        };

    private sealed record Candidate(MachineProfile Profile, LaunchResolution Resolution, LaunchScenario Scenario);
}
