using Besm6.Runtime.Configuration;

namespace Besm6.Session.Launch;

/// <summary>Immutable concrete launch plan with all effective values and their provenance.</summary>
public sealed record ResolvedLaunchPlan
{
    public required LaunchScenario Scenario { get; init; }
    public string? PresetId { get; init; }
    public int? PresetVersion { get; init; }
    public required LaunchEnvironment Environment { get; init; }
    public required LaunchExecutionPath Path { get; init; }
    public required LaunchOsFamily OsFamily { get; init; }
    public required LaunchMachineConfiguration Machine { get; init; }
    public required ExecutionSpeed Tempo { get; init; }
    public required bool JitEnabled { get; init; }
    public required LaunchWorkMode WorkMode { get; init; }
    public required LaunchAction Action { get; init; }
    public required bool KeepOsReady { get; init; }
    public required bool GuestClock { get; init; }
    public required bool CollectStatistics { get; init; }
    public required LaunchPresentation Presentation { get; init; }
    public required ResolvedLaunchLimits Limits { get; init; }
    public required ResolvedLaunchQuotas Quotas { get; init; }
    public required IReadOnlyList<ResolvedLaunchResource> Resources { get; init; }
    public required IReadOnlyDictionary<string, LaunchValueProvenance> Provenance { get; init; }
}
