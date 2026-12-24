namespace Besm6.Session.Jobs;

/// <summary>Structured rejection or conflict detail for a queue command.</summary>
public sealed record QueueIssue(
    QueueIssueCode Code,
    string Message,
    string? Field = null,
    string? ClientJobId = null,
    IReadOnlyDictionary<string, string>? Parameters = null);
