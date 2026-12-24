namespace Besm6.Session.Resources;

/// <summary>Stable identity of a queue/staging quota.</summary>
public enum ResourceQuotaKind
{
    /// <summary>Maximum number of pending jobs in one session queue.</summary>
    PendingJobs,
    /// <summary>Maximum size of one job/input file in bytes.</summary>
    JobBytes,
    /// <summary>Maximum total staged input bytes retained by one session workspace.</summary>
    StagedInputBytes,
}
