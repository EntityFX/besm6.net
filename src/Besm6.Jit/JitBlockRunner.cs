namespace Besm6.Jit;

public enum JitRunOutcome
{
    Fallback,
    Exited,
    Stopped,
    CodeModified,
    BudgetExhausted,
}

/// <summary>Side-project runner; never required by the existing interpreter path.</summary>
public sealed record JitRunResult(
    JitRunOutcome Outcome,
    CompiledJitBlock? Block,
    int InstructionsCompleted,
    int ExitCode);

/// <summary>
/// Safe execution wrapper: returns Fallback whenever no valid compiled block exists
/// or the current CPU state cannot use it (for example CActive is armed). The caller
/// remains responsible for the interpreter fallback and for recording hotness.
/// </summary>
public sealed class JitBlockRunner
{
    private readonly JitBlockCache _cache;

    public JitBlockRunner(JitBlockCache cache)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
    }

    public JitBlockCache Cache => _cache;

    public JitRunResult TryRun(
        JitBlockKey key,
        JitExecutionContext context,
        IJitMemory memory,
        int maxInstructions = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(memory);
        if (maxInstructions < 0)
            throw new ArgumentOutOfRangeException(nameof(maxInstructions));

        if (context.CActive)
            return new JitRunResult(JitRunOutcome.Fallback, null, 0, 0);
        if (context.K != key.NormalizedAddress || context.IsRightHalf != key.RightHalf)
            return new JitRunResult(JitRunOutcome.Fallback, null, 0, 0);

        if (!_cache.TryGetCompiled(key, memory, out CompiledJitBlock? block))
            return new JitRunResult(JitRunOutcome.Fallback, null, 0, 0);

        JitBlockPlan plan = block.Plan;
        if (plan.InstructionCount > maxInstructions)
            return new JitRunResult(JitRunOutcome.BudgetExhausted, block, 0, (int)JitBlockExit.BudgetExhausted);

        context.PrepareBlock(plan, memory);
        int exitCode = block.Delegate(context, maxInstructions);
        var exit = (JitBlockExit)exitCode;
        if (exit == JitBlockExit.CodeModified)
        {
            _cache.InvalidateRange(plan.WordStart, (int)(plan.WordEndExclusive - plan.WordStart));
            return new JitRunResult(JitRunOutcome.CodeModified, block, context.CompletedInstructionsInBlock, exitCode);
        }

        JitRunOutcome outcome = exit switch
        {
            JitBlockExit.Exited => JitRunOutcome.Exited,
            JitBlockExit.Stopped => JitRunOutcome.Stopped,
            JitBlockExit.CodeModified => JitRunOutcome.CodeModified,
            JitBlockExit.BudgetExhausted => JitRunOutcome.BudgetExhausted,
            _ => JitRunOutcome.Exited,
        };
        return new JitRunResult(outcome, block, context.CompletedInstructionsInBlock, exitCode);
    }
}
