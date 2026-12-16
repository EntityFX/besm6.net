namespace Besm6.Jit;

/// <summary>
/// The live instruction source changed after a block was validated. The hook
/// invalidates the cached block and returns control to the interpreter.
/// </summary>
internal sealed class JitInstructionMismatchException : Exception
{
    internal JitInstructionMismatchException(uint address, bool rightHalf)
        : base($"Instruction source changed at 0x{address:X4}{(rightHalf ? " (right)" : "")}.")
    {
    }
}
