namespace Besm6.Session.Launch;

/// <summary>Lifetime/aggregation scope of a launch limit.</summary>
public enum LaunchLimitScope
{
    /// <summary>One hosted or standalone program execution.</summary>
    HostedRun,
    /// <summary>Whole native OS session (boot, operator phase and queued jobs); not reset per job.</summary>
    NativeOsSession,
    /// <summary>Host wall-clock lifetime of the run/session.</summary>
    WallClock,
    /// <summary>One operator phase bound of the native OS session.</summary>
    OperatorPhase,
    /// <summary>One submitted job only; does not reset session-scoped limits.</summary>
    Job,
}
