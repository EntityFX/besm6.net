using Besm6.Session.Jobs;

namespace Besm6.Session.Sessions;

/// <summary>Result of a safe-boundary dispatch attempt.</summary>
public sealed record JobDispatchResult(
    JobDispatchStatus Status,
    JobSnapshot? Job,
    SessionSnapshot Snapshot);
