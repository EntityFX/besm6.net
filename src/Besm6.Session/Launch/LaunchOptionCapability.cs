namespace Besm6.Session.Launch;

/// <summary>Availability of one launch option and, when unavailable, its structured reason.</summary>
public sealed record LaunchOptionCapability(
    LaunchOption Option,
    bool Available,
    LaunchIssueCode? ReasonCode = null,
    string? Field = null,
    IReadOnlyDictionary<string, string>? Parameters = null);
