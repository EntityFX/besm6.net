namespace Besm6.Session.Launch;

/// <summary>Host-supplied context: platform capabilities, quota policy and already obtained resource metadata.</summary>
public sealed record LaunchContext
{
    public HostCapabilities Host { get; init; } = new();
    public HostQuotaPolicy Quotas { get; init; } = new();
    public IReadOnlyDictionary<string, LaunchResourceMetadata> ResourceMetadata { get; init; } =
        new Dictionary<string, LaunchResourceMetadata>(StringComparer.Ordinal);
}
