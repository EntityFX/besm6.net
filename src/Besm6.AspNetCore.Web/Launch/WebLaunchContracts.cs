using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.AspNetCore.Web.Launch;

/// <summary>Web launch/explain request built on the trusted server from the selected scenario and form values.</summary>
public sealed record WebLaunchRequest
{
    public string? ProfileId { get; init; }
    public string? Scenario { get; init; }
    public string? Mode { get; init; }
    public string? Speed { get; init; }
    public long? InstructionLimit { get; init; }
    public long? WallClockLimitMs { get; init; }
    public bool? GuestClock { get; init; }
    public bool? Statistics { get; init; }
    public bool? AutoRefresh { get; init; }
    public bool? DecodeMemory { get; init; }
    public bool? Jit { get; init; }
    public bool? KeepOsReady { get; init; }
    public string? ExampleId { get; init; }
}

/// <summary>First-level launch scenario descriptor; labels are localized by the UI from stable ids.</summary>
public sealed record WebScenarioDescriptor(string Id, string ProfileId, string Scenario, string Label);

/// <summary>Structured launch/queue issue safe to send to the browser (no host paths).</summary>
public sealed record WebLaunchIssue(
    string Code,
    string Severity,
    string Field,
    IReadOnlyDictionary<string, string>? Parameters,
    string Message);

/// <summary>Availability of one launch option with its structured unavailable reason.</summary>
public sealed record WebLaunchOptionCapability(
    string Option,
    bool Available,
    string? ReasonCode,
    string? Field,
    IReadOnlyDictionary<string, string>? Parameters);

/// <summary>Dynamic session capabilities/progress as observed on the trusted side.</summary>
public sealed record WebLaunchSessionCapabilities(
    bool SupportsLiveQueue,
    bool CanAcceptJobsBeforeBoot,
    bool CanAcceptJobsWhileBooting,
    bool CanAcceptJobsWhileBusy,
    bool CanReuseAfterQueue,
    bool IsLive,
    long Revision);

/// <summary>Serializable summary of a resolved launch plan for the Web UI.</summary>
public sealed record WebLaunchPlan
{
    public required string Scenario { get; init; }
    public string? PresetId { get; init; }
    public int? PresetVersion { get; init; }
    public required string Environment { get; init; }
    public required string ExecutionPath { get; init; }
    public required string OsFamily { get; init; }
    public required string MachineConfiguration { get; init; }
    public required string Cpu { get; init; }
    public required string Memory { get; init; }
    public required string ExecutionModel { get; init; }
    public required string TimingKind { get; init; }
    public required bool BufferedMemory { get; init; }
    public required bool HostedSupervisorServices { get; init; }
    public required string DevicePreset { get; init; }
    public required bool IncludesMedia { get; init; }
    public required bool IncludesCardReader { get; init; }
    public required bool IncludesPaperTapeReader { get; init; }
    public required bool Drum25 { get; init; }
    public required bool HasBootImage { get; init; }
    public required bool HasReadyMarker { get; init; }
    public required string Tempo { get; init; }
    public required bool JitEnabled { get; init; }
    public required string WorkMode { get; init; }
    public required string Action { get; init; }
    public required bool KeepOsReady { get; init; }
    public required bool GuestClock { get; init; }
    public required bool CollectStatistics { get; init; }
    public required bool AutoRefresh { get; init; }
    public required bool DecodeMemory { get; init; }
    public required long InstructionLimit { get; init; }
    public required bool InstructionLimitUnlimited { get; init; }
    public required long WallClockTimeoutMs { get; init; }
    public required bool WallClockTimeoutUnlimited { get; init; }
    public required int MaxPendingJobs { get; init; }
    public required long MaxJobBytes { get; init; }
    public required long MaxStagedInputBytes { get; init; }
    public required IReadOnlyList<string> ResourceIds { get; init; }
}

/// <summary>Trusted explain result: plan, warnings/errors and capability reasons.</summary>
public sealed record WebLaunchExplanation(
    bool Succeeded,
    WebLaunchPlan? Plan,
    IReadOnlyList<WebLaunchIssue> Issues,
    IReadOnlyList<WebLaunchOptionCapability> Capabilities,
    WebLaunchSessionCapabilities Session,
    string Text)
{
    public IReadOnlyList<WebLaunchIssue> Errors => Issues.Where(issue => issue.Severity == "Error").ToArray();
    public IReadOnlyList<WebLaunchIssue> Warnings => Issues.Where(issue => issue.Severity == "Warning").ToArray();
}

/// <summary>Internal server-side resolution used by both explain and start.</summary>
public sealed record WebLaunchEvaluation(
    bool Succeeded,
    ResolvedLaunchPlan? ResolvedPlan,
    WebLaunchExplanation Explanation,
    MachineProfile? Profile)
{
    public WebLaunchPlan? Plan => Explanation.Plan;
}
