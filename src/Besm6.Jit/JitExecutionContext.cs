using Besm6.Architecture.Memory;

namespace Besm6.Jit;

/// <summary>
/// Mutable architectural state consumed by generated blocks. The fields mirror the
/// ProcessorState subset needed by the PoC instruction set. A future Processor hook
/// copies ProcessorState to/from this context at block boundaries; no hot-path code
/// references this type today.
/// </summary>
public sealed class JitExecutionContext
{
    public JitExecutionContext(IJitMemory memory)
    {
        Memory = memory ?? throw new ArgumentNullException(nameof(memory));
    }

    public uint K;
    public ulong A;
    public ulong Y;
    public readonly uint[] M = new uint[16];
    public uint R;
    public uint C;
    public bool CActive;
    public bool IsRightHalf;
    public uint EffectiveAddress;
    public int StackCorrection;
    public int InterceptCount;
    public uint InterceptAddress = 16;

    /// <summary>Number of guest instructions completed during the last block invocation.</summary>
    public int CompletedInstructionsInBlock;

    /// <summary>True when the last block invocation executed STOP.</summary>
    public bool Stopped;

    /// <summary>True when a store overlapped the block's own code words.</summary>
    public bool CodeModified;

    /// <summary>Covered code word range of the block currently executing.</summary>
    public uint BlockRangeStart;
    public uint BlockRangeEndExclusive;

    /// <summary>Memory view used by runtime helpers and block validation.</summary>
    public IJitMemory Memory { get; set; }

    // Snapshot of active memory-watch targets (uint.MaxValue when inactive); checked
    // with one comparison in LoadWord/StoreWord to preserve batching watch semantics.
    public uint WatchedLoadAddress = uint.MaxValue;
    public uint WatchedStoreAddress = uint.MaxValue;
    public Action<uint, int>? MemoryWatchCheck;

    /// <summary>Prepares bookkeeping before a generated block runs.</summary>
    public void PrepareBlock(JitBlockPlan plan, IJitMemory memory)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(memory);
        Memory = memory;
        BlockRangeStart = plan.WordStart;
        BlockRangeEndExclusive = plan.WordEndExclusive;
        CompletedInstructionsInBlock = 0;
        Stopped = false;
        CodeModified = false;
    }
}
