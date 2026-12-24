namespace Besm6.Session.Resources;

/// <summary>One staged backing copy tracked by a session resource workspace.</summary>
public sealed record ResourceWorkspaceEntry(
    string StagedName,
    string SourceKey,
    long Length,
    string Sha256);
