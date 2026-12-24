namespace Besm6.Session.Launch;

/// <summary>
/// Dynamic session capabilities/type placeholder. The planner returns the predicted static baseline
/// (<see cref="IsLive"/> false, revision 0); the session coordinator fills actual runtime state later.
/// </summary>
public sealed record LaunchSessionCapabilities(
    bool SupportsLiveQueue,
    bool CanAcceptJobsBeforeBoot,
    bool CanAcceptJobsWhileBooting,
    bool CanAcceptJobsWhileBusy,
    bool CanReuseAfterQueue,
    bool IsLive = false,
    long Revision = 0);
