namespace Besm6.Session.Launch;

/// <summary>All resolved limits of a launch plan, each with its own scope and effective value.</summary>
public sealed record ResolvedLaunchLimits(
    ResolvedLimit HostedInstructionLimit,
    ResolvedLimit NativeInstructionBudget,
    ResolvedLimit WallClockTimeoutMs,
    ResolvedLimit OperatorResponseTimeoutInstructions,
    ResolvedLimit OperatorPlannerTimeoutInstructions,
    ResolvedLimit OperatorCardJobTimeoutInstructions,
    ResolvedLimit JobInstructionLimit);
