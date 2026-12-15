using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;

namespace Besm6.Jit;

/// <summary>
/// Small semantic helpers called by generated code. They preserve Processor rules
/// that must not be duplicated ad hoc in IL (zero-address operand access, 48-bit
/// truncation, logical mode flag and self-modification detection).
/// </summary>
public static class JitRuntime
{
    public static ulong LoadWord(JitExecutionContext context, uint address)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (address == 0)
            return 0;
        return context.Memory.Read(address).Value;
    }

    public static void StoreWord(JitExecutionContext context, uint address, ulong value)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (address == 0)
            return;
        context.Memory.Write(address, new Word48(value));
        if (address >= context.BlockRangeStart && address < context.BlockRangeEndExclusive)
            context.CodeModified = true;
    }

    public static void SetLogical(JitExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.R = (context.R & ~(uint)RFlags.Mode) | (uint)RFlags.Log;
    }
}
