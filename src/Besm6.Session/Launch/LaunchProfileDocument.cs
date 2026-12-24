namespace Besm6.Session.Launch;

/// <summary>
/// Portable user profile document with stable ID and typed overrides. It intentionally has no resource paths,
/// media content or secret fields.
/// </summary>
public sealed record LaunchProfileDocument
{
    public int SchemaVersion { get; init; } = LaunchProfileSerializer.CurrentSchemaVersion;
    public string Id { get; init; } = "";
    public string? Label { get; init; }
    public LaunchScenario Scenario { get; init; } = LaunchScenario.HostedDubna;
    public string? BasePresetId { get; init; }
    public LaunchOverrides Overrides { get; init; } = new();
    public string[] Aliases { get; init; } = [];
}
