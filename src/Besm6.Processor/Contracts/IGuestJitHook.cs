using CpuProcessor = Besm6.Processor.Cpu.Processor;

namespace Besm6.Processor.Contracts;

/// <summary>
/// Opt-in external guest-JIT hook for the unobserved functional execution fast path.
/// The interpreter remains the reference path; a null hook (the default) preserves
/// existing behaviour exactly. Implementations live in the side Besm6.Jit project.
/// </summary>
public interface IGuestJitHook
{
    /// <summary>
    /// Attempts to execute up to <paramref name="maxInstructions"/> guest instructions
    /// from the current processor state. Returns the number of guest instructions
    /// actually executed through JIT blocks (0 means the caller should run the normal
    /// interpreter for the next instruction). Successful JIT instructions must update
    /// <paramref name="completed"/>, <paramref name="tick"/> and any active processor
    /// instruction accounting exactly as the interpreter does.
    /// </summary>
    int TryExecute(
        CpuProcessor processor,
        int maxInstructions,
        ref long completed,
        ref ulong tick,
        out bool stopped,
        out bool stopRequested);

    /// <summary>
    /// Flushes any authoritative JIT state back to the Processor when the host
    /// owns boundaries between calls (for example the hosted supervisor bridge).
    /// </summary>
    void SyncState(CpuProcessor processor) { }
}
