namespace Besm6.Jit;

/// <summary>Result of a generated block invocation.</summary>
public enum JitBlockExit
{
    /// <summary>The block ran to its normal end; state K/IsRightHalf point at the next instruction.</summary>
    Exited = 0,
    /// <summary>STOP was executed; the state already reflects the completed STOP instruction.</summary>
    Stopped = 1,
    /// <summary>A store changed code covered by this block; the dispatcher must invalidate and re-decode.</summary>
    CodeModified = 2,
    /// <summary>The caller-supplied instruction budget was smaller than the block size.</summary>
    BudgetExhausted = 3,
    /// <summary>A runtime helper requested a clean fallback before completing the current instruction.</summary>
    Aborted = 4,
}
