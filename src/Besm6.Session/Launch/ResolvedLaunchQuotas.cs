namespace Besm6.Session.Launch;

/// <summary>Effective quotas after applying the host policy (min of planner defaults and host limits).</summary>
public sealed record ResolvedLaunchQuotas(
    int MaxPendingJobs,
    long MaxJobBytes,
    long MaxStagedInputBytesPerSession);
