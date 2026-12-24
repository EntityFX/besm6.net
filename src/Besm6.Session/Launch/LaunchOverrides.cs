using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

namespace Besm6.Session.Launch;

/// <summary>
/// Explicitly set launch overrides. Every value is nullable: absence (<c>null</c>) never overwrites an earlier layer
/// and is distinct from <c>false</c> and <c>0</c>.
/// </summary>
public sealed record LaunchOverrides
{
    /// <summary>Whole coherent machine configuration selection.</summary>
    public MachineConfigurationId? MachineConfiguration { get; init; }

    /// <summary>Geometry fields may accompany <see cref="MachineConfiguration"/> only when consistent with it.</summary>
    public MachineCpuProfile? CpuProfile { get; init; }
    public LaunchMemoryConfiguration? MemoryConfiguration { get; init; }
    public bool? BufferedMemory { get; init; }
    public bool? HostedSupervisorServices { get; init; }

    public MachineExecutionModel? ExecutionModel { get; init; }
    public ExecutionSpeed? Tempo { get; init; }
    public LaunchWorkMode? WorkMode { get; init; }
    public bool? Jit { get; init; }
    public bool? GuestClock { get; init; }
    public bool? Statistics { get; init; }
    public bool? AutoRefresh { get; init; }
    public bool? DecodeMemory { get; init; }
    public bool? KeepOsReady { get; init; }

    public long? HostedInstructionLimit { get; init; }
    public long? NativeInstructionBudget { get; init; }
    public long? WallClockTimeoutMs { get; init; }
    public long? JobInstructionLimit { get; init; }
    public long? OperatorResponseTimeoutInstructions { get; init; }
    public long? OperatorPlannerTimeoutInstructions { get; init; }
    public long? OperatorCardJobTimeoutInstructions { get; init; }

    public HardwareClockBasis? HardwareClockProfile { get; init; }
    public NativeOsDeviceTimingPreset? NativeOsDeviceProfile { get; init; }
    public bool? Drum25 { get; init; }
}
