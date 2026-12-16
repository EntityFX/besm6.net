using Besm6.Architecture.Isa;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Processor.Memory;
using Besm6.Jit.Memory;

namespace Besm6.Jit.Tests;

[TestClass]
public sealed class BridgeTests
{
    [TestMethod]
    public void CaptureCopiesObservableProcessorState()
    {
        var core = new CoreMemory();
        TestSupport.WriteWord(core, 1, TestSupport.Long(Opcode.Stop, 0, 0), TestSupport.Long(Opcode.Stop, 0, 0));
        var state = new InitialState
        {
            K = 1,
            A = 0x1234,
            Y = 0x5678,
            R = 0x15,
            C = 7,
            CActive = false,
            EffectiveAddress = 9,
        };
        state.M[3] = 42;
        var cpu = TestSupport.CreateCpu(core, state);
        var context = ProcessorJitBridge.Capture(cpu, new CoreMemoryJitMemory(core));

        Assert.AreEqual(cpu.K, context.K);
        Assert.AreEqual(cpu.A.Value, context.A);
        Assert.AreEqual(cpu.Y.Value, context.Y);
        Assert.AreEqual(cpu.R, context.R);
        Assert.AreEqual(cpu.C, context.C);
        Assert.AreEqual(cpu.RightInstruction, context.IsRightHalf);
        Assert.AreEqual(cpu.GetM(3), context.M[3]);
    }

    [TestMethod]
    public void ApplyPublicStateRoundTripsLeftHalfStateAndRejectsUnrepresentableState()
    {
        var core = new CoreMemory();
        var state = new InitialState
        {
            K = 10,
            A = 0xABC,
            Y = 0xDEF,
            R = 0x04,
            C = 3,
            CActive = false,
            EffectiveAddress = 12,
        };
        state.M[5] = 77;
        var cpu = TestSupport.CreateCpu(core, state);
        JitExecutionContext context = ProcessorJitBridge.Capture(cpu, new CoreMemoryJitMemory(core));
        context.K = 20;
        context.A = 0x111;
        context.M[5] = 99;

        ProcessorJitBridge.ApplyPublicState(context, cpu);
        Assert.AreEqual(20u, cpu.K);
        Assert.AreEqual(0x111UL, cpu.A.Value);
        Assert.AreEqual(99u, cpu.GetM(5));
        Assert.IsFalse(cpu.RightInstruction);

        context.IsRightHalf = true;
        Assert.ThrowsExactly<NotSupportedException>(() => ProcessorJitBridge.ApplyPublicState(context, cpu));
        context.IsRightHalf = false;
        context.StackCorrection = 1;
        Assert.ThrowsExactly<NotSupportedException>(() => ProcessorJitBridge.ApplyPublicState(context, cpu));
    }
}
