using Besm6.Session.Jobs;

namespace Besm6.Session.Sessions;

/// <summary>
/// Immutable snapshot of the session queue. Contains no references to mutable CPU, memory,
/// device or media internals.
/// </summary>
public sealed record SessionSnapshot(
    string SessionId,
    long Revision,
    JobQueueState QueueState,
    bool IsClosing,
    bool IsClosed,
    bool HasLiveJobs,
    int PendingCount,
    int ActiveCount,
    int SucceededCount,
    int FailedCount,
    int CancelledCount,
    int InterruptedCount,
    IReadOnlyList<JobSnapshot> Jobs);
