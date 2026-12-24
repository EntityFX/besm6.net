namespace Besm6.Session.Launch;

/// <summary>Coherent machine configurations. Changing CPU, memory or devices selects one whole configuration.</summary>
public enum MachineConfigurationId
{
    HostedDubnaFunctional,
    DubnaBufferedFunctional,
    SupervisorFunctionalHosted,
    SupervisorHardwareClassical,
    SupervisorHardwareHosted,
    NativeOsDubnaFunctional,
    NativeOsDubnaHardware,
    NativeOsDispakFunctional,
    NativeOsDispakHardware,
    StandaloneMachineFile,
}
