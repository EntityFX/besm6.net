using Besm6.Architecture.Isa;

namespace Besm6.Jit;

/// <summary>One decoded guest halfword inside a JIT block plan.</summary>
public readonly record struct JitInstruction(
    uint WordAddress,
    bool RightHalf,
    Opcode Opcode,
    byte Register,
    ushort OperandAddress,
    InstructionFormat Format,
    uint RawHalf);
