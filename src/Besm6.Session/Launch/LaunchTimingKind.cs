namespace Besm6.Session.Launch;

/// <summary>Origin/kind of the timing model configuration.</summary>
public enum LaunchTimingKind
{
    /// <summary>Hosted functional session timing (model scheduler).</summary>
    HostedDefault,
    /// <summary>Standalone machine JSON with explicit timing object.</summary>
    MachineJsonExplicit,
    /// <summary>Standalone machine JSON without timing (functional only).</summary>
    MachineJsonNone,
    /// <summary>HardwareSupervisorDefaults timing.</summary>
    HardwareSupervisorDefaults,
    /// <summary>Native OS functional timing from the machine configuration.</summary>
    NativeOsFunctional,
    /// <summary>Native OS hardware timing preset.</summary>
    NativeOsHardwarePreset,
}
