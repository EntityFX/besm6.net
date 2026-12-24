namespace Besm6.Session.Launch;

/// <summary>Configuration capabilities and separate dynamic session capabilities for a resolved plan.</summary>
public sealed record LaunchCapabilities(
    IReadOnlyList<LaunchOptionCapability> Options,
    LaunchSessionCapabilities Session);
