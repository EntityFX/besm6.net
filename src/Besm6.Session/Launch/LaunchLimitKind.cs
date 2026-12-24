namespace Besm6.Session.Launch;

/// <summary>Identity of an explicit launch limit. Limits are never passed as one unscoped number.</summary>
public enum LaunchLimitKind
{
    /// <summary>Hosted/standalone instruction limit; 0 means unlimited.</summary>
    HostedInstructionLimit,
    /// <summary>Native OS instruction budget; 0 (or absence) selects the 2_000_000_000 Runtime default.</summary>
    NativeInstructionBudget,
    /// <summary>Host wall-clock timeout in milliseconds; 0 means no timeout.</summary>
    WallClockTimeout,
    /// <summary>Native OS operator response timeout in guest instructions.</summary>
    OperatorResponseTimeout,
    /// <summary>Native OS planner prompt timeout in guest instructions.</summary>
    OperatorPlannerTimeout,
    /// <summary>Native OS card/DISPAK job completion timeout in guest instructions.</summary>
    OperatorCardJobTimeout,
    /// <summary>Optional per-job instruction limit; 0 means no per-job limit and never resets the session budget.</summary>
    JobInstructionLimit,
}
