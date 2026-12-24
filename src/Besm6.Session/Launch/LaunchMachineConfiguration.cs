using Besm6.Runtime.Machine;

namespace Besm6.Session.Launch;

/// <summary>Immutable coherent machine configuration: CPU, memory, execution model, devices and timing.</summary>
public sealed record LaunchMachineConfiguration(
    MachineConfigurationId Id,
    MachineCpuProfile Cpu,
    LaunchMemoryConfiguration Memory,
    bool BufferedMemory,
    bool HostedSupervisorServices,
    MachineExecutionModel ExecutionModel,
    LaunchTimingConfiguration Timing,
    LaunchDeviceConfiguration Devices,
    LaunchOsFamily OsFamily,
    LaunchEnvironment Environment,
    LaunchExecutionPath Path);
