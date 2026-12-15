using Besm6.Architecture.Machine;
using Besm6.Architecture.Isa;
using System.Runtime.CompilerServices;

namespace Besm6.Processor.Execution;

/// <summary>
/// Счётчики инструкций
/// </summary>
internal sealed class ProcessorInstructionAccounting : IProcessorInstructionAccounting
{
    private readonly int[] _cycles;
    private readonly int _defaultCycles;
    private int _pendingOpcode = -1;
    public long TotalInstructions { get; private set; }
    public long TotalCycles { get; private set; }
    public long CycleLimit { get; set; } = long.MaxValue;
    public bool HasPending => _pendingOpcode >= 0;
    public bool AtCycleLimit => TotalCycles >= CycleLimit;

    internal ProcessorInstructionAccounting(ReadOnlySpan<int> cycles, int defaultCycles)
    {
        if (cycles.Length != 256 || defaultCycles < 0)
            throw new ArgumentException("Accounting requires 256 nonnegative opcode costs.");
        foreach (int cost in cycles)
            if (cost < 0) throw new ArgumentException("Opcode costs cannot be negative.");
        _cycles = cycles.ToArray();
        _defaultCycles = defaultCycles;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Begin(Opcode opcode) => _pendingOpcode = (int)opcode;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Complete()
    {
        int opcode = _pendingOpcode;
        if (opcode < 0) return;
        Retire(opcode < _cycles.Length ? _cycles[opcode] : _defaultCycles);
    }

    // The unobserved loop calls this only after Begin and successful dispatch.
    // Decoded opcodes fit the table; exceptions/watch aborts never reach here.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CompleteDecodedInstruction() => Retire(_cycles[_pendingOpcode]);

    /// <summary>Cycle cost of one opcode in this accounting session.</summary>
    internal int GetOpcodeCycles(Opcode opcode)
    {
        int index = (int)opcode;
        return index < _cycles.Length ? _cycles[index] : _defaultCycles;
    }

    /// <summary>Computes the cycle cost of a straight-line instruction sequence.</summary>
    internal long ComputeCycles(ReadOnlySpan<Opcode> opcodes)
    {
        long cycles = 0;
        for (int index = 0; index < opcodes.Length; index++)
        {
            int opcode = (int)opcodes[index];
            cycles += opcode < _cycles.Length ? _cycles[opcode] : _defaultCycles;
        }
        return cycles;
    }

    /// <summary>Retires a complete JIT block with precomputed cycle cost.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal void AccountBlock(int count, long cycles)
    {
        TotalInstructions += count;
        TotalCycles += cycles;
        _pendingOpcode = -1;
    }

    /// <summary>Accounting fast path for an opt-in JIT block's completed straight-line prefix.</summary>
    internal void AccountInstructions(ReadOnlySpan<Opcode> opcodes, int count)
    {
        long cycles = 0;
        for (int index = 0; index < count; index++)
        {
            int opcode = (int)opcodes[index];
            cycles += opcode < _cycles.Length ? _cycles[opcode] : _defaultCycles;
        }
        TotalInstructions += count;
        TotalCycles += cycles;
        _pendingOpcode = -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Retire(int cycles)
    {
        _pendingOpcode = -1;
        TotalInstructions++;
        TotalCycles += cycles;
    }

    public void CancelPending() => _pendingOpcode = -1;
}
