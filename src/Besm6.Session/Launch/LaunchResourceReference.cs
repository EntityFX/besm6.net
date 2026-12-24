namespace Besm6.Session.Launch;

/// <summary>Portable resource reference by stable ID; contains no host path and no content.</summary>
public sealed record LaunchResourceReference(string Id, LaunchResourceKind Kind, string? DisplayName = null);
