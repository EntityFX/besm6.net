using Besm6.Runtime.Configuration;

namespace Besm6.Session.Launch;

/// <summary>Legacy CLI `run` flags after parsing, preserving the CLI-over-config priority.</summary>
public sealed record LegacyCliRunOptions(
    long? Limit = null,
    bool Stats = false,
    bool GuestClock = false,
    bool BufferedMemory = false,
    bool SupervisorHostedServices = false,
    bool SupervisorHardware = false,
    ExecutionSpeed? SpeedOverride = null);
