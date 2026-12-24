namespace Besm6.Session.Launch;

/// <summary>
/// Structured launch issue with a stable code, affected field and parameters for localized rendering.
/// </summary>
public sealed record LaunchIssue(
    LaunchIssueCode Code,
    LaunchIssueSeverity Severity,
    string Field,
    IReadOnlyDictionary<string, string>? Parameters = null)
{
    /// <summary>Creates an issue with an optional list of message parameters.</summary>
    public static LaunchIssue Create(LaunchIssueCode code, LaunchIssueSeverity severity, string field,
        params (string Key, string Value)[] parameters)
    {
        if (parameters.Length == 0) return new(code, severity, field);
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in parameters) map[key] = value;
        return new(code, severity, field, map);
    }
}
