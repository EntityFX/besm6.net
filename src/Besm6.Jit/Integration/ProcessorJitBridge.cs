using Besm6.Architecture.Numerics;
using CpuProcessor = Besm6.Processor.Cpu.Processor;
using Besm6.Jit.Contracts;

namespace Besm6.Jit.Integration;

/// <summary>
/// Minimal public-surface bridge between Processor and the side JIT. It documents
/// the state mapping and lets tools/tests capture the observable architectural
/// state. The eventual hot-path hook should copy ProcessorState internally at the
/// block boundary; that hook is intentionally not present in this PoC.
/// </summary>
public static class ProcessorJitBridge
{
    public static JitExecutionContext Capture(CpuProcessor cpu, IJitMemory memory)
    {
        ArgumentNullException.ThrowIfNull(cpu);
        ArgumentNullException.ThrowIfNull(memory);
        var context = new JitExecutionContext(memory)
        {
            K = cpu.K,
            A = cpu.A.Value,
            Y = cpu.Y.Value,
            R = cpu.R,
            C = cpu.C,
            CActive = cpu.CActive,
            EffectiveAddress = cpu.EffectiveAddress,
            IsRightHalf = cpu.RightInstruction,
            InterceptCount = cpu.InterceptCount,
            InterceptAddress = cpu.InterceptAddr,
        };
        for (int index = 0; index < context.M.Length; index++)
            context.M[index] = cpu.GetM(index);
        return context;
    }

    /// <summary>
    /// Copies state that can be represented through the public Processor API.
    /// Right-half state and pending stack correction require an internal boundary
    /// hook and are rejected explicitly rather than silently lost.
    /// </summary>
    public static void ApplyPublicState(JitExecutionContext context, CpuProcessor cpu)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(cpu);
        if (context.IsRightHalf)
            throw new NotSupportedException("The public Processor API cannot restore the right-half flag; use an internal Processor hook.");
        if (context.StackCorrection != 0)
            throw new NotSupportedException("The public Processor API cannot restore pending stack correction; use an internal Processor hook.");

        cpu.StartAt(context.K);
        cpu.A = Word48.FromInt48(context.A);
        cpu.Y = Word48.FromInt48(context.Y);
        cpu.R = context.R;
        cpu.C = context.C;
        cpu.CActive = context.CActive;
        cpu.EffectiveAddress = context.EffectiveAddress;
        cpu.InterceptCount = context.InterceptCount;
        cpu.InterceptAddr = context.InterceptAddress;
        for (int index = 0; index < context.M.Length; index++)
            cpu.SetM(index, context.M[index]);
    }
}
