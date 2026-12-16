using Besm6.Architecture.Memory;
using Besm6.Jit.Integration;
using Besm6.Processor.Memory;
using Besm6.Jit.Contracts;
using Besm6.Jit.Memory;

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
        if (memory is CoreMemoryJitMemory coreAdapter)
            Core = coreAdapter.Memory;
    }

    /// <summary>Concrete plain CoreMemory for the fast path; null for generic test memories.</summary>
    public CoreMemory? Core;

    /// <summary>Owning cache for store-side code invalidation on the trusted path.</summary>
    public JitBlockCache? Cache;

    public uint K;
    public ulong A;
    public ulong Y;
    public readonly uint[] M = new uint[16];
    public uint R;
    public uint C;
    public bool CActive;
    public bool IsRightHalf;
    /// <summary>Supervisor-mode privileged index semantics (Ati/Ita/Mtj/JPlusM target registers).</summary>
    public bool SupervisorPrivileged;
    /// <summary>Set by a helper that requires a clean rollback to the reference instruction.</summary>
    public bool AbortBlock;
    /// <summary>Set when a supervisor address-control change must end the block at the next fetch.</summary>
    public bool BlockEnded;
    public uint EffectiveAddress;
    public uint RawInstruction;
    public int StackCorrection;
    public int InterceptCount;
    public uint InterceptAddress = 16;

    /// <summary>Number of guest instructions completed during the last block invocation.</summary>
    public int CompletedInstructionsInBlock;

    /// <summary>True once the current instruction fetch has succeeded and dispatch has started.</summary>
    public bool InstructionStarted;

    /// <summary>Supervisor instruction-completion callback; null for non-supervisor profiles.</summary>
    public Action? InstructionCompleted;

    /// <summary>Hardware timing adapter callback invoked after each completed instruction.</summary>
    public Action? HardwareInstructionCompleted;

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
        PrepareBlockUnchecked(plan);
    }

    /// <summary>Minimal preparation for the trusted hook fast path.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal void PrepareHookBlock(JitBlockPlan plan)
    {
        AbortBlock = false;
        BlockEnded = false;
        InstructionStarted = true;
        if (plan.HasStores)
        {
            CodeModified = false;
            BlockRangeStart = plan.WordStart;
            BlockRangeEndExclusive = plan.WordEndExclusive;
        }
    }

    /// <summary>Minimal preparation for the hook's decoded fallback block.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal void PrepareHookFallback(JitBlockPlan plan)
    {
        CompletedInstructionsInBlock = 0;
        AbortBlock = false;
        BlockEnded = false;
        InstructionStarted = true;
        if (plan.HasStores)
        {
            CodeModified = false;
            BlockRangeStart = plan.WordStart;
            BlockRangeEndExclusive = plan.WordEndExclusive;
        }
    }

    /// <summary>Fast path used by the trusted hook; memory view stays fixed per hook.</summary>
    internal void PrepareBlockUnchecked(JitBlockPlan plan)
    {
        BlockRangeStart = plan.WordStart;
        BlockRangeEndExclusive = plan.WordEndExclusive;
        CompletedInstructionsInBlock = 0;
        AbortBlock = false;
        BlockEnded = false;
        Stopped = false;
        CodeModified = false;
    }
}
