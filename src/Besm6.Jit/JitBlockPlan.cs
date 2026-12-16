using Besm6.Architecture.Isa;

namespace Besm6.Jit;

/// <summary>
/// Immutable description of a straight-line guest block: decoded instructions, the
/// covered code words, content fingerprint and sequential fallthrough metadata.
/// </summary>
public sealed class JitBlockPlan
{
    public JitBlockPlan(
        JitBlockKey key,
        JitInstruction[] instructions,
        uint wordStart,
        uint wordEndExclusive,
        ulong fingerprint,
        uint fallthroughAddress,
        bool fallthroughRightHalf,
        bool explicitInstructionFetches = false,
        bool notifyInstructionCompletion = false)
    {
        ArgumentNullException.ThrowIfNull(instructions);
        if (instructions.Length == 0)
            throw new ArgumentException("A block plan must contain at least one instruction.", nameof(instructions));
        Key = key;
        Instructions = instructions;
        InstructionArray = instructions;
        var opcodes = new Opcode[instructions.Length];
        bool hasStores = false;
        for (int index = 0; index < instructions.Length; index++)
        {
            Opcode opcode = instructions[index].Opcode;
            opcodes[index] = opcode;
            if (opcode is Opcode.Atx or Opcode.Stx or Opcode.Xts or Opcode.Its or Opcode.Sti)
                hasStores = true;
        }
        Opcodes = opcodes;
        HasStores = hasStores;
        WordStart = wordStart;
        WordEndExclusive = wordEndExclusive;
        Fingerprint = fingerprint;
        FallthroughAddress = fallthroughAddress;
        FallthroughRightHalf = fallthroughRightHalf;
        ExplicitInstructionFetches = explicitInstructionFetches;
        NotifyInstructionCompletion = notifyInstructionCompletion;
    }

    public JitBlockKey Key { get; }
    public IReadOnlyList<JitInstruction> Instructions { get; }
    internal JitInstruction[] InstructionArray { get; }
    /// <summary>Opcodes in straight-line execution order, used for exact accounting.</summary>
    public Opcode[] Opcodes { get; }
    /// <summary>True when the block contains a guest store that can set CodeModified.</summary>
    public bool HasStores { get; }
    public uint WordStart { get; }
    public uint WordEndExclusive { get; }
    public ulong Fingerprint { get; }
    public uint FallthroughAddress { get; }
    public bool FallthroughRightHalf { get; }
    /// <summary>Each instruction replays a backend fetch/prefetch before executing.</summary>
    public bool ExplicitInstructionFetches { get; }
    /// <summary>Each successful instruction notifies the supervisor completion hook.</summary>
    public bool NotifyInstructionCompletion { get; }
    public int InstructionCount => Instructions.Count;

    // Per-hook accounting cache: the total cycle cost is fixed for an accounting
    // session, so the hot path does not rescan the opcode list on every block.
    internal object? CachedAccountingSession;
    internal long CachedTotalCycles;
}
