using System.Text.Json;
using System.Text.Json.Serialization;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Machine;
using Besm6.Session.Hosting;

namespace Besm6.Session.Launch;

/// <summary>
/// Deterministic pure launch planner. It resolves contracts only: it never creates a machine,
/// reads or writes files, touches media or starts CPU execution.
/// </summary>
public sealed partial class LaunchPlanner
{
    private readonly MachineProfileCatalog? _legacyCatalog;
    private readonly IReadOnlyList<LaunchProfileDocument> _savedProfiles;

    public LaunchPlanner(MachineProfileCatalog? legacyCatalog = null,
        IEnumerable<LaunchProfileDocument>? savedProfiles = null)
    {
        _legacyCatalog = legacyCatalog;
        _savedProfiles = savedProfiles?.ToArray() ?? [];
    }

    /// <summary>Resolves a launch request into an immutable plan or structured issues.</summary>
    public LaunchResolution Resolve(LaunchRequest request, LaunchContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        context ??= new LaunchContext();
        var issues = new List<LaunchIssue>();

        MachineProfile? legacyProfile = null;
        LaunchProfileDocument? savedProfile = null;
        int? presetVersion = null;
        LaunchScenario? presetScenario = null;
        string? canonicalPresetId = null;

        if (request.PresetId is not null)
        {
            if (FindSavedProfile(request.PresetId) is { } saved)
            {
                savedProfile = saved;
                canonicalPresetId = saved.Id;
                presetVersion = saved.SchemaVersion;
                presetScenario = saved.Scenario;
                var profileIssues = LaunchProfileSerializer.Validate(saved);
                if (profileIssues.Any(issue => issue.Severity == LaunchIssueSeverity.Error))
                {
                    issues.AddRange(profileIssues);
                    return NoPlan(issues);
                }
            }
            else if (_legacyCatalog is not null && _legacyCatalog.TryGet(request.PresetId, out MachineProfile? profile))
            {
                legacyProfile = profile;
                canonicalPresetId = profile.Id;
                presetVersion = _legacyCatalog.SchemaVersion;
                presetScenario = LaunchProfileMapping.ResolveScenario(profile);
            }
            else
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.UnknownPreset, LaunchIssueSeverity.Error,
                    "presetId", ("presetId", request.PresetId)));
                return NoPlan(issues);
            }

            if (request.PresetVersion is { } requestedVersion && requestedVersion != presetVersion)
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.UnsupportedPresetVersion, LaunchIssueSeverity.Error,
                    "presetVersion", ("presetId", canonicalPresetId ?? ""),
                    ("requested", requestedVersion.ToString()),
                    ("supported", presetVersion?.ToString() ?? "")));
                return NoPlan(issues);
            }
        }

        LaunchScenario scenario;
        if (request.Scenario is { } requestedScenario)
        {
            if (!Enum.IsDefined(requestedScenario))
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidScenario, LaunchIssueSeverity.Error,
                    "scenario", ("scenario", requestedScenario.ToString())));
                return NoPlan(issues);
            }
            scenario = requestedScenario;
            if (presetScenario is { } profileScenario && profileScenario != scenario)
            {
                if (request.LegacySource is not null && legacyProfile is not null)
                {
                    issues.Add(LaunchIssue.Create(LaunchIssueCode.LegacyProfileScenarioAdjusted,
                        LaunchIssueSeverity.Info, "scenario", ("presetId", legacyProfile.Id),
                        ("profileScenario", profileScenario.ToString()), ("resolvedScenario", scenario.ToString())));
                }
                else
                {
                    issues.Add(LaunchIssue.Create(LaunchIssueCode.PresetScenarioMismatch, LaunchIssueSeverity.Error,
                        "scenario", ("presetId", canonicalPresetId ?? ""),
                        ("presetScenario", profileScenario.ToString()), ("requestedScenario", scenario.ToString())));
                    return NoPlan(issues);
                }
            }
        }
        else if (presetScenario is { } profileScenario)
        {
            scenario = profileScenario;
        }
        else
        {
            scenario = LaunchScenario.HostedDubna;
        }

        bool hasQueuedJobs = request.Resources.Any(resource => resource?.Kind == LaunchResourceKind.Job);
        LaunchEffectiveState state = LaunchEffectiveState.CreateDefaults(scenario, hasQueuedJobs);
        state.Provenance["scenario"] = request.Scenario is not null
            ? new(LaunchValueOrigin.CallOverride)
            : presetScenario is not null
                ? new(LaunchValueOrigin.ProfileOverride, canonicalPresetId)
                : new(LaunchValueOrigin.ScenarioDefault);

        if (request.MachineFile is { } machineFile)
            ApplyMachineFile(state, machineFile, request, issues);

        if (legacyProfile is not null)
        {
            LaunchOverrides profileOverrides = LaunchProfileMapping.BuildOverrides(
                legacyProfile, scenario, request, context, issues);
            ApplyOverrides(state, profileOverrides, LaunchValueOrigin.ProfileOverride, legacyProfile.Id,
                scenario, issues, request, context);
        }
        else if (savedProfile is not null)
        {
            ApplyOverrides(state, savedProfile.Overrides, LaunchValueOrigin.ProfileOverride, savedProfile.Id,
                scenario, issues, request, context);
        }

        ApplyOverrides(state, request.Overrides, LaunchValueOrigin.CallOverride, null,
            scenario, issues, request, context);
        if (request.KeepOsReady is { } keepOsReady)
        {
            state.KeepOsReady = keepOsReady;
            state.Mark("keepOsReady", LaunchValueOrigin.CallOverride, null);
        }
        if (request.Action is { } action)
        {
            state.Action = action;
            state.Mark("action", LaunchValueOrigin.CallOverride, null);
        }

        (ResolvedLaunchQuotas quotas, bool quotasValid) = ResolveQuotas(context.Quotas, issues);
        state.Provenance["quotas"] = new(LaunchValueOrigin.HostPolicy, null, true);
        state.Provenance["resources"] = request.Resources.Count > 0
            ? new(LaunchValueOrigin.CallOverride)
            : new(LaunchValueOrigin.ScenarioDefault);

        ValidatePlan(state, request, context, quotas, quotasValid, issues);
        List<ResolvedLaunchResource> resolvedResources = ValidateResources(
            state, request, context, quotas, issues);
        ResolvedLaunchLimits limits = BuildLimits(state);

        if (issues.Any(issue => issue.Severity == LaunchIssueSeverity.Error))
            return new LaunchResolution(null, issues, BuildCapabilities(state, context, quotas));

        var provenance = new SortedDictionary<string, LaunchValueProvenance>(StringComparer.Ordinal);
        foreach (var pair in state.Provenance) provenance[pair.Key] = pair.Value;

        var plan = new ResolvedLaunchPlan
        {
            Scenario = state.Scenario,
            PresetId = canonicalPresetId,
            PresetVersion = presetVersion,
            Environment = state.Machine.Environment,
            Path = state.Machine.Path,
            OsFamily = state.Machine.OsFamily,
            Machine = state.Machine,
            Tempo = state.Tempo,
            JitEnabled = state.Jit,
            WorkMode = state.WorkMode,
            Action = state.Action,
            KeepOsReady = state.KeepOsReady,
            GuestClock = state.GuestClock,
            CollectStatistics = state.Statistics,
            Presentation = new LaunchPresentation(state.AutoRefresh, state.DecodeMemory),
            Limits = limits,
            Quotas = quotas,
            Resources = resolvedResources,
            Provenance = provenance,
        };
        return new LaunchResolution(plan, issues, BuildCapabilities(state, context, quotas));
    }

    /// <summary>Alias of <see cref="Resolve"/> for explain output; performs no execution and no I/O.</summary>
    public LaunchResolution Explain(LaunchRequest request, LaunchContext? context = null) => Resolve(request, context);

    /// <summary>Returns a deterministic human-readable explanation of plan, issues and provenance.</summary>
    public string ExplainText(LaunchRequest request, LaunchContext? context = null) =>
        LaunchExplanationFormatter.Format(Explain(request, context));

    /// <summary>Returns a deterministic JSON explanation of plan, issues and provenance.</summary>
    public string ExplainJson(LaunchRequest request, LaunchContext? context = null)
    {
        LaunchResolution resolution = Explain(request, context);
        return JsonSerializer.Serialize(resolution, ExplainJsonOptions);
    }

    private static readonly JsonSerializerOptions ExplainJsonOptions = CreateExplainOptions();

    private static JsonSerializerOptions CreateExplainOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private LaunchProfileDocument? FindSavedProfile(string id)
    {
        foreach (LaunchProfileDocument document in _savedProfiles)
        {
            if (string.Equals(document.Id, id, StringComparison.OrdinalIgnoreCase)) return document;
            if (document.Aliases is not null &&
                document.Aliases.Any(alias => string.Equals(alias, id, StringComparison.OrdinalIgnoreCase)))
                return document;
        }
        return null;
    }

    private static LaunchResolution NoPlan(IReadOnlyList<LaunchIssue> issues) =>
        new(null, issues, new LaunchCapabilities(Array.Empty<LaunchOptionCapability>(),
            new LaunchSessionCapabilities(false, false, false, false, false)));

    private static (ResolvedLaunchQuotas Quotas, bool Valid) ResolveQuotas(HostQuotaPolicy policy,
        List<LaunchIssue> issues)
    {
        bool valid = true;
        if (policy.MaxPendingJobs <= 0)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidHostPolicy, LaunchIssueSeverity.Error,
                "quotas.maxPendingJobs", ("value", policy.MaxPendingJobs.ToString())));
            valid = false;
        }
        if (policy.MaxJobBytes <= 0)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidHostPolicy, LaunchIssueSeverity.Error,
                "quotas.maxJobBytes", ("value", policy.MaxJobBytes.ToString())));
            valid = false;
        }
        if (policy.MaxStagedInputBytesPerSession <= 0)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidHostPolicy, LaunchIssueSeverity.Error,
                "quotas.maxStagedInputBytesPerSession",
                ("value", policy.MaxStagedInputBytesPerSession.ToString())));
            valid = false;
        }
        int maxPending = policy.MaxPendingJobs > 0
            ? Math.Min(LaunchQuotas.DefaultMaxPendingJobs, policy.MaxPendingJobs)
            : LaunchQuotas.DefaultMaxPendingJobs;
        long maxJobBytes = policy.MaxJobBytes > 0
            ? Math.Min(LaunchQuotas.DefaultMaxJobBytes, policy.MaxJobBytes)
            : LaunchQuotas.DefaultMaxJobBytes;
        long maxStaged = policy.MaxStagedInputBytesPerSession > 0
            ? Math.Min(LaunchQuotas.DefaultMaxStagedInputBytesPerSession, policy.MaxStagedInputBytesPerSession)
            : LaunchQuotas.DefaultMaxStagedInputBytesPerSession;
        return (new ResolvedLaunchQuotas(maxPending, maxJobBytes, maxStaged), valid);
    }
}
