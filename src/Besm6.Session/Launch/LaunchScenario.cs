namespace Besm6.Session.Launch;

/// <summary>First-level launch scenario. Extended legacy modes are selected through <see cref="MachineConfigurationId"/> or a preset.</summary>
public enum LaunchScenario
{
    /// <summary>Software Dubna program without booting a guest OS (default).</summary>
    HostedDubna,
    /// <summary>Real guest OS Dubna with its operator/planner queue.</summary>
    OsDubna,
    /// <summary>Real guest OS DISPAK with its operator/planner queue.</summary>
    OsDispak,
    /// <summary>Standalone supervisor machine program or machine JSON configuration.</summary>
    StandaloneMachine,
}
