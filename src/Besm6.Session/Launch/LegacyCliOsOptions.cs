using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

namespace Besm6.Session.Launch;

/// <summary>Legacy CLI `os` command flags applied on top of machine JSON parameters.</summary>
public sealed record LegacyCliOsOptions(
    long? Limit = null,
    ExecutionSpeed? Speed = null,
    MachineExecutionModel? ExecutionModel = null,
    bool? Drum25 = null,
    HardwareClockBasis? ClockProfile = null,
    NativeOsDeviceTimingPreset? DeviceProfile = null,
    bool? RunCardJob = null);
