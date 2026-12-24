namespace Besm6.Session.Launch;

/// <summary>Result of planning: either an immutable plan or structured issues, plus capabilities.</summary>
public sealed record LaunchResolution(
    ResolvedLaunchPlan? Plan,
    IReadOnlyList<LaunchIssue> Issues,
    LaunchCapabilities Capabilities)
{
    public bool Succeeded => Plan is not null && !Issues.Any(issue => issue.Severity == LaunchIssueSeverity.Error);

    public IReadOnlyList<LaunchIssue> Errors =>
        Issues.Where(issue => issue.Severity == LaunchIssueSeverity.Error).ToArray();

    public IReadOnlyList<LaunchIssue> Warnings =>
        Issues.Where(issue => issue.Severity == LaunchIssueSeverity.Warning).ToArray();
}
