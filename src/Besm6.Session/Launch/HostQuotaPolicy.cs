namespace Besm6.Session.Launch;

/// <summary>Host quota policy. The host may tighten the planner defaults but cannot relax them.</summary>
public sealed record HostQuotaPolicy(
    int MaxPendingJobs = LaunchQuotas.DefaultMaxPendingJobs,
    long MaxJobBytes = LaunchQuotas.DefaultMaxJobBytes,
    long MaxStagedInputBytesPerSession = LaunchQuotas.DefaultMaxStagedInputBytesPerSession);
