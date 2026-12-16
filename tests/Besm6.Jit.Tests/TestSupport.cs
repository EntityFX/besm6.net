using Besm6.Architecture.Isa;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Processor.Memory;
using CpuProcessor = global::Besm6.Processor.Cpu.Processor;
using Besm6.Jit.Contracts;
using Besm6.Jit.Emit;
using Besm6.Jit.Memory;

namespace Besm6.Jit.Tests;

internal sealed class InitialState
{
    internal uint K = 1;
    internal ulong A = 0;
    internal ulong Y = 0;
    internal uint R = 0;
    internal uint C = 0;
    internal bool CActive = false;
    internal uint EffectiveAddress = 0;
    internal readonly uint[] M = new uint[16];
}

internal sealed record JitRunSnapshot(
    CoreMemory CpuMemory,
    CoreMemory JitCore,
    CpuProcessor Cpu,
    JitExecutionContext Context,
    JitRunResult Result,
    JitBlockCache Cache,
    JitBlockKey Key);

internal static class TestSupport
{
    internal const string Profile = "dubna-core";

    internal static DecodedInstruction Short(Opcode opcode, int register, int address) =>
        new((byte)register, opcode, (ushort)address, InstructionFormat.Short);

    internal static DecodedInstruction Long(Opcode opcode, int register, int address) =>
        new((byte)register, opcode, (ushort)address, InstructionFormat.Long);

    internal static Word48 Word(DecodedInstruction left, DecodedInstruction right) =>
        new(InstructionCodec.EncodeWord(left, right));

    internal static void WriteWord(
        CoreMemory memory, uint address, DecodedInstruction left, DecodedInstruction right) =>
        memory.Write(address, Word(left, right));

    internal static CpuProcessor CreateCpu(CoreMemory memory, InitialState state)
    {
        var cpu = new CpuProcessor(memory)
        {
            K = state.K,
            A = Word48.FromInt48(state.A),
            Y = Word48.FromInt48(state.Y),
            R = state.R,
            C = state.C,
            CActive = state.CActive,
            EffectiveAddress = state.EffectiveAddress,
        };
        for (int index = 0; index < state.M.Length; index++)
            cpu.SetM(index, state.M[index]);
        return cpu;
    }

    internal static JitExecutionContext CreateContext(InitialState state, IJitMemory memory)
    {
        var context = new JitExecutionContext(memory)
        {
            K = state.K,
            A = state.A,
            Y = state.Y,
            R = state.R,
            C = state.C,
            CActive = state.CActive,
            EffectiveAddress = state.EffectiveAddress,
            IsRightHalf = false,
            StackCorrection = 0,
            InterceptCount = 0,
            InterceptAddress = 16,
        };
        Array.Copy(state.M, context.M, state.M.Length);
        return context;
    }

    internal static JitRunSnapshot CompileAndRun(
        Action<CoreMemory> load,
        InitialState state,
        JitCacheOptions? options = null,
        IJitBackend? backend = null,
        int maxInstructions = int.MaxValue)
    {
        var cpuMemory = new CoreMemory();
        var jitCore = new CoreMemory();
        load(cpuMemory);
        load(jitCore);

        CpuProcessor cpu = CreateCpu(cpuMemory, state);
        var jitMemory = new CoreMemoryJitMemory(jitCore);
        JitExecutionContext context = CreateContext(state, jitMemory);
        var cache = new JitBlockCache(
            backend ?? new ReflectionEmitBackend(),
            options ?? new JitCacheOptions { CompileThreshold = 1 });
        var key = new JitBlockKey(state.K, false, Profile);
        JitObserveOutcome observed = cache.Observe(key, jitMemory);
        if (observed != JitObserveOutcome.Compiled)
            throw new AssertFailedException($"Expected a compiled block, got {observed}.");
        var runner = new JitBlockRunner(cache);
        JitRunResult result = runner.TryRun(key, context, jitMemory, maxInstructions);
        return new JitRunSnapshot(cpuMemory, jitCore, cpu, context, result, cache, key);
    }

    internal static void CompareAfterSteps(JitRunSnapshot run, int steps)
    {
        CpuProcessor cpu = run.Cpu;
        CoreMemory cpuMemory = run.CpuMemory;
        CoreMemory jitCore = run.JitCore;
        JitExecutionContext context = run.Context;

        bool stopped = false;
        for (int index = 0; index < steps; index++)
            stopped = cpu.Step();

        Assert.AreEqual(cpu.K, context.K, $"K mismatch cpuR={cpu.R} ctxR={context.R} cpuA={cpu.A.Value:X} ctxA={context.A:X} cpuY={cpu.Y.Value:X} ctxY={context.Y:X} cpuC={cpu.CActive}/{cpu.C} ctxC={context.CActive}/{context.C}");
        Assert.AreEqual(cpu.RightInstruction, context.IsRightHalf, "right-half mismatch");
        Assert.AreEqual(cpu.A.Value, context.A, "A mismatch");
        Assert.AreEqual(cpu.Y.Value, context.Y, "Y mismatch");
        Assert.AreEqual(cpu.R, context.R, "R mismatch");
        Assert.AreEqual(cpu.C, context.C, "C mismatch");
        Assert.AreEqual(cpu.CActive, context.CActive, "CActive mismatch");
        Assert.AreEqual(cpu.EffectiveAddress, context.EffectiveAddress, "EffectiveAddress mismatch");
        for (int index = 0; index < 16; index++)
            Assert.AreEqual(cpu.GetM(index), context.M[index], $"M[{index}] mismatch");

        for (uint address = 0; address < 32768; address++)
        {
            if (cpuMemory.Read(address).Value != jitCore.Read(address).Value)
                Assert.Fail($"Memory mismatch at address 0x{address:X4}");
        }

        Assert.AreEqual(stopped, context.Stopped, "STOP flag mismatch");
        Assert.AreEqual(steps, context.CompletedInstructionsInBlock, "completed instruction count mismatch");
    }
}

