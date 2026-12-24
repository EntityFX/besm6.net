namespace Besm6.Session.Launch;

/// <summary>Platform and host limits shared by the planner, adapters and profile import.</summary>
public static class LaunchLimitBounds
{
    public const long MaxHostedInstructionLimit = 1_000_000_000;
    public const long MaxWallClockTimeoutMs = 3_600_000;
    public const long MaxNativeInstructionBudget = 100_000_000_000;
    public const long MaxJobInstructionLimit = 1_000_000_000;

    public const long DefaultHostedInstructionLimit = 20_000_000;
    public const long DefaultStandaloneInstructionLimit = 1_000_000;
    public const long DefaultNativeInstructionBudget = 2_000_000_000;
    public const long DefaultOperatorResponseTimeoutInstructions = 5_000_000;
    public const long DefaultOperatorPlannerTimeoutInstructions = 500_000_000;
    public const long DefaultOperatorCardJobTimeoutInstructions = 300_000_000;
}
