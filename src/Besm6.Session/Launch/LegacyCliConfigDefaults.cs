using Besm6.Runtime.Configuration;

namespace Besm6.Session.Launch;

/// <summary>Subset of legacy besm6.json defaults used by the CLI `run` compatibility path.</summary>
public sealed record LegacyCliConfigDefaults(
    ExecutionSpeed Speed = ExecutionSpeed.Max,
    long DefaultLimit = 20_000_000,
    bool GuestClock = false,
    bool BufferedMemory = false,
    bool SupervisorHostedServices = false,
    int MemorySize = 32768);
