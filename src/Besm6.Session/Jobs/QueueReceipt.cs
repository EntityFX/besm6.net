namespace Besm6.Session.Jobs;

/// <summary>
/// Confirmation of an accepted enqueue command. Acceptance means the jobs were recorded and
/// their content was fixed; it does not imply execution or successful completion.
/// </summary>
public sealed record QueueReceipt(
    string SessionId,
    string CommandId,
    IReadOnlyList<string> JobIds,
    IReadOnlyList<JobSnapshot> Jobs,
    long Revision,
    JobQueueState QueueState);
