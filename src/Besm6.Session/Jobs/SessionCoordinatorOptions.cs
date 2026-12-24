using Besm6.Session.Launch;

namespace Besm6.Session.Jobs;

/// <summary>Coordinator limits and optional content validation hook.</summary>
public sealed record SessionCoordinatorOptions
{
    /// <summary>Maximum number of pending jobs in the session queue.</summary>
    public int MaxPendingJobs { get; init; } = LaunchQuotas.DefaultMaxPendingJobs;

    /// <summary>Maximum size of one job content snapshot in bytes.</summary>
    public long MaxJobBytes { get; init; } = LaunchQuotas.DefaultMaxJobBytes;

    /// <summary>Maximum total content bytes retained by the session queue.</summary>
    public long MaxSessionContentBytes { get; init; } = LaunchQuotas.DefaultMaxStagedInputBytesPerSession;

    /// <summary>Optional format/encoding validator applied atomically to every captured content.</summary>
    public Func<JobContentSnapshot, string?>? ContentValidator { get; init; }

    /// <summary>
    /// Creates options from a host quota policy. Host limits are clamped to the design defaults,
    /// so the host can tighten limits but cannot relax them.
    /// </summary>
    public static SessionCoordinatorOptions FromHostPolicy(HostQuotaPolicy policy,
        Func<JobContentSnapshot, string?>? contentValidator = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.MaxPendingJobs <= 0)
            throw new ArgumentOutOfRangeException(nameof(policy), "MaxPendingJobs must be positive.");
        if (policy.MaxJobBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(policy), "MaxJobBytes must be positive.");
        if (policy.MaxStagedInputBytesPerSession <= 0)
            throw new ArgumentOutOfRangeException(nameof(policy),
                "MaxStagedInputBytesPerSession must be positive.");
        return new SessionCoordinatorOptions
        {
            MaxPendingJobs = Math.Min(policy.MaxPendingJobs, LaunchQuotas.DefaultMaxPendingJobs),
            MaxJobBytes = Math.Min(policy.MaxJobBytes, LaunchQuotas.DefaultMaxJobBytes),
            MaxSessionContentBytes = Math.Min(policy.MaxStagedInputBytesPerSession,
                LaunchQuotas.DefaultMaxStagedInputBytesPerSession),
            ContentValidator = contentValidator,
        };
    }
}
