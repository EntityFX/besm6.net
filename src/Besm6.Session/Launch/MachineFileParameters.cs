using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

namespace Besm6.Session.Launch;

/// <summary>
/// Explicitly present machine JSON parameters, already parsed by the host. Absent JSON fields stay <c>null</c>;
/// no host paths, media content or secrets are carried here.
/// </summary>
public sealed record MachineFileParameters(
    MachineExecutionModel? ExecutionModel = null,
    ExecutionSpeed? Speed = null,
    LaunchMemoryConfiguration? MemoryConfiguration = null,
    LaunchOsFamily? NativeOsFamily = null,
    long? InstructionLimit = null,
    bool? Drum25 = null,
    bool? HasTiming = null,
    bool? HasMedia = null,
    bool? HasJobs = null,
    bool? HasBootImage = null,
    bool? HasReadyMarker = null,
    HardwareClockBasis? HardwareClockProfile = null,
    NativeOsDeviceTimingPreset? NativeOsDeviceProfile = null);
