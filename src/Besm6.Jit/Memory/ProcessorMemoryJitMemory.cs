using Besm6.Jit.Contracts;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;

namespace Besm6.Jit.Memory;

/// <summary>
/// Fallback adapter for custom operand/instruction memory implementations. It keeps
/// the same split as ProcessorMemoryAccess: instruction fetch via IInstructionMemory
/// when available, otherwise Read, while operands always use Read/Write.
/// </summary>
public sealed class ProcessorMemoryJitMemory : IJitMemory
{
    private readonly IOperandMemory _operandMemory;
    private readonly IInstructionMemory? _instructionMemory;

    public ProcessorMemoryJitMemory(IOperandMemory operandMemory, IInstructionMemory? instructionMemory = null)
    {
        _operandMemory = operandMemory ?? throw new ArgumentNullException(nameof(operandMemory));
        _instructionMemory = instructionMemory ?? operandMemory as IInstructionMemory;
    }

    public int Size => _operandMemory.Size;
    public Word48 Read(uint address) => _operandMemory.Read(address);
    public void Write(uint address, Word48 word) => _operandMemory.Write(address, word);
    public Word48 ReadInstruction(uint address) =>
        _instructionMemory is { } memory ? memory.FetchInstruction(address, false) : _operandMemory.Read(address);
    public Word48 FetchInstructionForJit(uint address, bool rightHalf) =>
        _instructionMemory is { } memory ? memory.FetchInstruction(address, rightHalf) : _operandMemory.Read(address);

    public bool RequiresExplicitInstructionFetch => _instructionMemory is not null;
    public bool RequiresFingerprintValidation => _instructionMemory is not null;
}
