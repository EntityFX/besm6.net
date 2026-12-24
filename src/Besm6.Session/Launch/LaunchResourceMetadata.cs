namespace Besm6.Session.Launch;

/// <summary>Already obtained resource metadata supplied by the host in <see cref="LaunchContext"/>.</summary>
public sealed record LaunchResourceMetadata(
    string Id,
    LaunchResourceKind Kind,
    bool Exists,
    long? SizeBytes = null,
    LaunchResourceFormat Format = LaunchResourceFormat.Unknown,
    bool? RequiresHostedSupervisorToolchain = null,
    long? MaxBytes = null);
