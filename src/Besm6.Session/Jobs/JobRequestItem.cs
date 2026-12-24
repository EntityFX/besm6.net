namespace Besm6.Session.Jobs;

/// <summary>
/// One ordered job request inside <see cref="EnqueueJobsRequest"/>. Content is referenced by
/// a prepared content ID and captured by the coordinator at acceptance time.
/// </summary>
public sealed record JobRequestItem(
    string ClientJobId,
    string DisplayName,
    string ContentId);
