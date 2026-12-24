namespace Besm6.Session.Resources;

/// <summary>Result of staging a working copy into a session resource workspace.</summary>
public sealed record StagedResource(
    string Name,
    string SourceKey,
    long Length,
    string Sha256,
    bool Reused);
