namespace Besm6.Session.Launch;

/// <summary>Provenance of one resolved value (which layer or policy set it last).</summary>
public sealed record LaunchValueProvenance(
    LaunchValueOrigin Origin,
    string? SourceId = null,
    bool ConstrainedByHostPolicy = false);
