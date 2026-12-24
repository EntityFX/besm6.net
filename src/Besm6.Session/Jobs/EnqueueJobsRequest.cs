namespace Besm6.Session.Jobs;

/// <summary>
/// Atomic request to enqueue one or more jobs into a session queue. The request is identified
/// by <see cref="CommandId"/> for idempotent replay within the session.
/// </summary>
public sealed record EnqueueJobsRequest(
    string SessionId,
    string CommandId,
    IReadOnlyList<JobRequestItem> Jobs);
