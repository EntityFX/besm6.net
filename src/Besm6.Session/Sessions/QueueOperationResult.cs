using Besm6.Session.Jobs;

namespace Besm6.Session.Sessions;

/// <summary>Result of a queue control command with the resulting session snapshot.</summary>
public sealed record QueueOperationResult(
    QueueOperationStatus Status,
    SessionSnapshot Snapshot,
    IReadOnlyList<string> RemovedJobIds,
    IReadOnlyList<QueueIssue> Issues)
{
    /// <summary>True when the request was applied or was already in the requested state.</summary>
    public bool Succeeded => Status is QueueOperationStatus.Applied or QueueOperationStatus.Unchanged;
}
