using Besm6.Runtime.Loading;

namespace Besm6.Session.Launch;

/// <summary>Typed timing configuration selected for the machine.</summary>
public sealed record LaunchTimingConfiguration(
    LaunchTimingKind Kind,
    HardwareClockBasis? HardwareClockProfile = null,
    NativeOsDeviceTimingPreset? DeviceTimingProfile = null)
{
    /// <summary>True when machine JSON supplied an explicit timing object (required for standalone hardware).</summary>
    public bool HasExplicitMachineTiming => Kind == LaunchTimingKind.MachineJsonExplicit;
}
