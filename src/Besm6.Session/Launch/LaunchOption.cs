namespace Besm6.Session.Launch;

/// <summary>Configurable launch option whose availability is reported by <see cref="LaunchCapabilities"/>.</summary>
public enum LaunchOption
{
    FunctionalExecutionModel,
    HardwareExecutionModel,
    Jit,
    DebugMode,
    HardwareDebugMode,
    KeepOsReady,
    LiveJobQueue,
    WallClockTimeout,
    HostedInstructionLimit,
    NativeInstructionBudget,
    MultiplePendingJobs,
    PreloadJobsBeforeOsBoot,
    AddJobsWhileOsBooting,
    AddJobsWhileOsBusy,
    ReuseOsAfterQueue,
}
