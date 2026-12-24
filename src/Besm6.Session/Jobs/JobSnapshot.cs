namespace Besm6.Session.Jobs;

/// <summary>
/// Immutable view of one job. It never references mutable machine, CPU or media internals.
/// </summary>
public sealed record JobSnapshot(
    string JobId,
    long Order,
    string ClientJobId,
    string DisplayName,
    string ContentId,
    JobStatus Status,
    int? RuntimeJobIndex,
    long StartInstruction,
    long EndInstruction,
    string? ErrorMessage,
    long UpdatedRevision);
