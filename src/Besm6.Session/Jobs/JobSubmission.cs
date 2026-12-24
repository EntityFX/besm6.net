namespace Besm6.Session.Jobs;

/// <summary>Self-contained job handed to the runtime adapter on a safe execution boundary.</summary>
public sealed record JobSubmission(
    string JobId,
    long Order,
    string ClientJobId,
    string DisplayName,
    string ContentId,
    JobContentSnapshot Content);
