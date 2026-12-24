using System.Text.Json.Serialization;

namespace Besm6.Session.Jobs;

/// <summary>Outcome kind of an enqueue command.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EnqueueJobsStatus>))]
public enum EnqueueJobsStatus
{
    /// <summary>The batch was accepted atomically.</summary>
    Accepted,
    /// <summary>The same command was already accepted with the same content; the original receipt is returned.</summary>
    Replayed,
    /// <summary>The command ID was already used with different request content.</summary>
    Conflict,
    /// <summary>The whole batch was rejected; no job was accepted.</summary>
    Rejected,
}

/// <summary>Result of <c>SessionCoordinator.EnqueueJobs</c>.</summary>
public sealed record EnqueueJobsResult(
    EnqueueJobsStatus Status,
    QueueReceipt? Receipt,
    IReadOnlyList<QueueIssue> Issues)
{
    /// <summary>True for accepted and idempotently replayed commands.</summary>
    public bool Succeeded => Status is EnqueueJobsStatus.Accepted or EnqueueJobsStatus.Replayed;
}
