using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;

namespace Besm6.Jit;

/// <summary>
/// Memory view used by JIT blocks, fingerprint validation and self-modification checks.
/// It exposes operand semantics through IMemory plus optional instruction-fetch semantics
/// for buffered/mapped backends. Plain CoreMemory uses the fast path and default members.
/// </summary>
public interface IJitMemory : IMemory
{
    /// <summary>Side-effect-free instruction-source peek used for decode and fingerprinting.</summary>
    Word48 ReadInstruction(uint address) => Read(address);

    /// <summary>Real instruction fetch including control/admission/fault and buffer updates.</summary>
    Word48 FetchInstructionForJit(uint address, bool rightHalf) => Read(address);

    /// <summary>Backend prefetch side effect, if the profile has instruction buffers.</summary>
    void PrefetchInstruction(uint address) { }

    /// <summary>True when compiled blocks must replay a real fetch for every instruction.</summary>
    bool RequiresExplicitInstructionFetch => false;

    /// <summary>True when a successful instruction must notify the supervisor control layer.</summary>
    bool RequiresInstructionCompletionNotification => false;

    /// <summary>False when STOP has supervisor-specific semantics and must stay in interpreter.</summary>
    bool SupportsNativeStop => true;

    /// <summary>True when cache entries need content-fingerprint validation at block entry.</summary>
    bool RequiresFingerprintValidation => false;

    /// <summary>True when zero-address operands still carry backend timing side effects.</summary>
    bool TracksZeroOperandAddress => false;
}

/// <summary>
/// Optional hook-side callback for hardware timing adapters. The generated
/// block invokes it after each successfully completed instruction.
/// </summary>
public interface IHardwareJitMemory : IJitMemory
{
    Action HardwareInstructionCompleted { get; }
}
