using Besm6.Architecture.Isa;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Processor.Cpu;
using Besm6.Processor.Execution;
using Besm6.Processor.Memory;
using CpuProcessor = global::Besm6.Processor.Cpu.Processor;

namespace Besm6.Jit.Tests;

[TestClass]
public sealed class JitProcessorHookTests
{
    [TestMethod]
    public void HookExecutesLoopAndMatchesInterpreter()
    {
        CoreMemory serialMemory = BuildLoopMemory();
        CoreMemory jitMemory = BuildLoopMemory();
        CpuProcessor serial = new(serialMemory);
        CpuProcessor jit = new(jitMemory);
        serial.K = 1;
        jit.K = 1;
        serial.SetA(0x1234);
        jit.SetA(0x1234);

        long serialCompleted = 0, jitCompleted = 0;
        ulong serialTick = 0, jitTick = 0;
        using (var hook = JitProcessorHook.Attach(jit, new JitCacheOptions { CompileThreshold = 1 }))
        {
            Assert.IsTrue(serial.ExecuteUnobservedBlock(64, ref serialCompleted, ref serialTick));
            Assert.IsTrue(jit.ExecuteUnobservedBlock(64, ref jitCompleted, ref jitTick));
            Assert.IsTrue(hook.Stats.JitBlocksExecuted > 0);
            Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
            Assert.AreEqual(0, hook.Stats.FallbackAttempts);
        }

        Assert.AreEqual(serialCompleted, jitCompleted);
        Assert.AreEqual(serialTick, jitTick);
        AssertSameState(serial, jit, serialMemory, jitMemory);
    }

    [TestMethod]
    public void HookWatchpointAbortMatchesBatchedInterpreter()
    {
        CoreMemory serialMemory = BuildWatchMemory();
        CoreMemory jitMemory = BuildWatchMemory();
        CpuProcessor serial = new(serialMemory);
        CpuProcessor jit = new(jitMemory);
        foreach (CpuProcessor cpu in new[] { serial, jit })
        {
            cpu.K = 1;
            cpu.SetA(456);
            cpu.SetM(1, 0);
            cpu.SetM(15, 32);
            cpu.MemoryWatchpointBatchingEnabled = true;
            cpu.ArmDebugWatch(1, false, 1, 16, 8);
        }
        IProcessorInstructionAccounting serialAccounting = serial.BeginInstructionAccounting(new int[256], 2);
        IProcessorInstructionAccounting jitAccounting = jit.BeginInstructionAccounting(new int[256], 2);

        long serialCompleted = 0, jitCompleted = 0;
        ulong serialTick = 0, jitTick = 0;
        using (var hook = JitProcessorHook.Attach(jit, new JitCacheOptions { CompileThreshold = 1 }))
        {
            Assert.IsFalse(serial.ExecuteUnobservedBlock(32, ref serialCompleted, ref serialTick));
            Assert.IsFalse(jit.ExecuteUnobservedBlock(32, ref jitCompleted, ref jitTick));
            Assert.AreEqual(1, hook.Stats.WatchAborts);
        }

        Assert.AreEqual(serialCompleted, jitCompleted);
        Assert.AreEqual(1L, jitCompleted);
        Assert.AreEqual(serialTick, jitTick);
        Assert.AreEqual(serialAccounting.TotalInstructions, jitAccounting.TotalInstructions);
        Assert.AreEqual(serialAccounting.TotalCycles, jitAccounting.TotalCycles);
        Assert.AreEqual(serialAccounting.HasPending, jitAccounting.HasPending);
        Assert.IsTrue(jitAccounting.HasPending);
        AssertSameState(serial, jit, serialMemory, jitMemory);
        Assert.AreEqual(123UL, jitMemory.Read(16).Value);
    }

    private static CoreMemory BuildLoopMemory()
    {
        var memory = new CoreMemory();
        TestSupport.WriteWord(memory, 1,
            TestSupport.Long(Opcode.Vtm, 1, 5),
            TestSupport.Long(Opcode.Vtm, 0, 0));
        TestSupport.WriteWord(memory, 2,
            TestSupport.Long(Opcode.Utm, 1, 0x7FFF),
            TestSupport.Long(Opcode.V1m, 1, 2));
        TestSupport.WriteWord(memory, 3,
            TestSupport.Long(Opcode.Stop, 0, 0),
            TestSupport.Long(Opcode.Stop, 0, 0));
        return memory;
    }

    private static CoreMemory BuildWatchMemory()
    {
        var memory = new CoreMemory();
        TestSupport.WriteWord(memory, 1,
            TestSupport.Short(Opcode.Atx, 1, 16),
            TestSupport.Long(Opcode.Stop, 0, 0));
        TestSupport.WriteWord(memory, 8,
            TestSupport.Long(Opcode.Vtm, 2, 7),
            TestSupport.Long(Opcode.Stop, 0, 0));
        memory.Write(16, new Word48(123));
        return memory;
    }

    private static void AssertSameState(
        CpuProcessor serial, CpuProcessor jit, CoreMemory serialMemory, CoreMemory jitMemory)
    {
        Assert.AreEqual(serial.K, jit.K);
        Assert.AreEqual(serial.RightInstruction, jit.RightInstruction);
        Assert.AreEqual(serial.A.Value, jit.A.Value);
        Assert.AreEqual(serial.Y.Value, jit.Y.Value);
        Assert.AreEqual(serial.R, jit.R);
        Assert.AreEqual(serial.C, jit.C);
        Assert.AreEqual(serial.CActive, jit.CActive);
        Assert.AreEqual(serial.EffectiveAddress, jit.EffectiveAddress);
        Assert.AreEqual(serial.InterceptCount, jit.InterceptCount);
        Assert.AreEqual(serial.InterceptAddr, jit.InterceptAddr);
        for (int index = 0; index < 16; index++)
            Assert.AreEqual(serial.GetM(index), jit.GetM(index), $"M[{index}]");
        Assert.AreEqual(serial.MutableState.StackCorrection, jit.MutableState.StackCorrection);
        Assert.AreEqual(serial.MutableState.PreviousDebugAbort, jit.MutableState.PreviousDebugAbort);
        Assert.AreEqual(
            serial.MutableState.DebugState.DebugMemoryArmed,
            jit.MutableState.DebugState.DebugMemoryArmed);
        for (uint address = 0; address < 32768; address++)
            Assert.AreEqual(serialMemory.Read(address), jitMemory.Read(address), $"memory {address}");
    }
}
