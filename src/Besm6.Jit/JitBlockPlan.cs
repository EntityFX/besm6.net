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
        bool fallthroughRightHalf)
    {
        ArgumentNullException.ThrowIfNull(instructions);
        if (instructions.Length == 0)
            throw new ArgumentException("A block plan must contain at least one instruction.", nameof(instructions));
        Key = key;
        Instructions = instructions;
        var opcodes = new Opcode[instructions.Length];
        for (int index = 0; index < instructions.Length; index++)
            opcodes[index] = instructions[index].Opcode;
        Opcodes = opcodes;
        WordStart = wordStart;
        WordEndExclusive = wordEndExclusive;
        Fingerprint = fingerprint;
        FallthroughAddress = fallthroughAddress;
        FallthroughRightHalf = fallthroughRightHalf;
    }

    public JitBlockKey Key { get; }
    public IReadOnlyList<JitInstruction> Instructions { get; }
    /// <summary>Opcodes in straight-line execution order, used for exact accounting.</summary>
    public Opcode[] Opcodes { get; }
    public uint WordStart { get; }
    public uint WordEndExclusive { get; }
    public ulong Fingerprint { get; }
    public uint FallthroughAddress { get; }
    public bool FallthroughRightHalf { get; }
    public int InstructionCount => Instructions.Count;
}
