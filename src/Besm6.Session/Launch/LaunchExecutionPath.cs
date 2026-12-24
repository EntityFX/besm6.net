namespace Besm6.Session.Launch;

/// <summary>Concrete runtime adapter path selected by the plan.</summary>
public enum LaunchExecutionPath
{
    /// <summary>MachineFactory.CreateRunSession hosted functional path.</summary>
    HostedRunSession,
    /// <summary>MachineFactory hosted supervisor services path (CPU Supervisor, functional).</summary>
    HostedSupervisorMachine,
    /// <summary>HardwareSupervisorDefaults hosted toolchain path (CPU Supervisor, hardware, 512K).</summary>
    HostedHardwareSupervisor,
    /// <summary>HardwareSupervisorDefaults standalone hardware supervisor path.</summary>
    StandaloneHardwareSupervisor,
    /// <summary>MachineJobConfiguration standalone machine JSON path.</summary>
    StandaloneMachineJson,
    /// <summary>NativeOsBootSession cold boot path for either guest OS family.</summary>
    NativeOsBoot,
}
