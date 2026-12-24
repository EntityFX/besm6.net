namespace Besm6.Session.Launch;

/// <summary>Resource reference with validated metadata copied into the immutable plan.</summary>
public sealed record ResolvedLaunchResource(
    string Id,
    LaunchResourceKind Kind,
    string? DisplayName,
    LaunchResourceFormat Format,
    long? SizeBytes,
    bool RequiresHostedSupervisorToolchain);
