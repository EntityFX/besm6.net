namespace Besm6.Session.Launch;

/// <summary>Execution environment/path family selected by the launch plan.</summary>
public enum LaunchEnvironment
{
    /// <summary>Hosted functional Dubna session with emulator services.</summary>
    HostedSession,
    /// <summary>Explicitly named hybrid: supervisor CPU with hosted services or hardware hosted toolchain.</summary>
    Hybrid,
    /// <summary>Standalone supervisor machine (no guest OS boot).</summary>
    StandaloneMachine,
    /// <summary>Native guest OS boot on the supervisor machine.</summary>
    NativeOsSession,
}
