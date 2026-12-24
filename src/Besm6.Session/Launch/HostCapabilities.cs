namespace Besm6.Session.Launch;

/// <summary>Host/platform capabilities. The planner never enables an unavailable option silently.</summary>
public sealed record HostCapabilities(
    HostPlatform Platform = HostPlatform.Desktop,
    bool JitAvailable = true,
    bool DebugAvailable = true,
    bool HardwareDebugAvailable = true,
    bool HostedSessionAvailable = true,
    bool HybridAvailable = true,
    bool StandaloneMachineAvailable = true,
    bool NativeOsAvailable = true,
    bool LiveOsQueueAvailable = true);
