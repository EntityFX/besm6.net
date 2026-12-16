using Besm6.Architecture.Isa;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Processor.Cpu;
using Besm6.Processor.Memory;
using CpuProcessor = global::Besm6.Processor.Cpu.Processor;
using Besm6.Jit.Emit;
using Besm6.Jit.Memory;

namespace Besm6.Jit.Tests;

[TestClass]
public sealed class JitExtendedDifferentialTests
{
    [TestMethod]
    public void ArithmeticAndConversionInstructionsMatchInterpreter()
    {
        var state = new InitialState
        {
            K = 1,
            A = Word48.FromDouble(1.25).Value,
            Y = 0x123,
            R = (uint)RFlags.Add,
        };
        state.M[1] = 100;
        state.M[15] = 2000;
        Action<CoreMemory> load = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Short(Opcode.APlusX, 1, 1),
                TestSupport.Short(Opcode.AMinusX, 1, 2));
            TestSupport.WriteWord(memory, 2,
                TestSupport.Short(Opcode.XMinusA, 1, 3),
                TestSupport.Short(Opcode.Amx, 1, 4));
            TestSupport.WriteWord(memory, 3,
                TestSupport.Short(Opcode.AMulX, 1, 5),
                TestSupport.Short(Opcode.ADivX, 1, 6));
            TestSupport.WriteWord(memory, 4,
                TestSupport.Short(Opcode.EPlusX, 1, 7),
                TestSupport.Short(Opcode.EMinusX, 1, 8));
            TestSupport.WriteWord(memory, 5,
                TestSupport.Short(Opcode.Avx, 1, 9),
                TestSupport.Short(Opcode.EPlusN, 1, 10));
            TestSupport.WriteWord(memory, 6,
                TestSupport.Short(Opcode.EMinusN, 1, 11),
                TestSupport.Short(Opcode.Asx, 1, 12));
            TestSupport.WriteWord(memory, 7,
                TestSupport.Short(Opcode.Asn, 1, 13),
                TestSupport.Short(Opcode.Yta, 1, 14));
            TestSupport.WriteWord(memory, 8,
                TestSupport.Short(Opcode.Rte, 1, 15),
                TestSupport.Short(Opcode.Xtr, 1, 16));
            TestSupport.WriteWord(memory, 9,
                TestSupport.Short(Opcode.Ntr, 1, 17),
                TestSupport.Long(Opcode.Stop, 0, 0));
            for (uint index = 0; index < 32; index++)
            {
                double value = (index % 4) switch
                {
                    0 => 1.5,
                    1 => -0.75,
                    2 => 0.5,
                    _ => 2.0,
                };
                memory.Write(100 + index, Word48.FromDouble(value));
            }
        };

        JitRunSnapshot run = TestSupport.CompileAndRun(load, state);
        Assert.AreEqual(JitRunOutcome.Stopped, run.Result.Outcome);
        Assert.AreEqual(18, run.Result.InstructionsCompleted);
        TestSupport.CompareAfterSteps(run, 18);
    }

    [TestMethod]
    public void LogicalAndCyclicInstructionsMatchInterpreter()
    {
        var state = new InitialState
        {
            K = 1,
            A = 0x123456789ABCUL,
            Y = 0x0FEDCBA98765UL & ((1UL << 48) - 1),
            R = (uint)RFlags.Add,
        };
        state.M[1] = 100;
        state.M[15] = 2000;
        Action<CoreMemory> load = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Short(Opcode.Aax, 1, 1),
                TestSupport.Short(Opcode.Aex, 1, 2));
            TestSupport.WriteWord(memory, 2,
                TestSupport.Short(Opcode.Aox, 1, 3),
                TestSupport.Short(Opcode.Apx, 1, 4));
            TestSupport.WriteWord(memory, 3,
                TestSupport.Short(Opcode.Aux, 1, 5),
                TestSupport.Short(Opcode.Arx, 1, 6));
            TestSupport.WriteWord(memory, 4,
                TestSupport.Short(Opcode.Acx, 1, 7),
                TestSupport.Short(Opcode.Anx, 1, 8));
            TestSupport.WriteWord(memory, 5,
                TestSupport.Long(Opcode.Stop, 0, 0),
                TestSupport.Long(Opcode.Stop, 0, 0));
            for (uint index = 0; index < 16; index++)
                memory.Write(100 + index, new Word48(0x0102030405060708UL ^ (index * 0x111111111111UL)));
        };

        JitRunSnapshot run = TestSupport.CompileAndRun(load, state);
        Assert.AreEqual(JitRunOutcome.Stopped, run.Result.Outcome);
        Assert.AreEqual(9, run.Result.InstructionsCompleted);
        TestSupport.CompareAfterSteps(run, 9);
    }

    [TestMethod]
    [DataRow("stx")]
    [DataRow("xts")]
    [DataRow("its")]
    [DataRow("sti")]
    public void StackAndIndexDataInstructionsMatchInterpreter(string operation)
    {
        var state = new InitialState
        {
            K = 1,
            A = 0x123456789ABCUL,
            Y = 0x222,
            R = (uint)RFlags.Add,
        };
        state.M[1] = 0;
        state.M[15] = 200;
        state.M[10] = 0x0ABC;
        Action<CoreMemory> load = memory =>
        {
            DecodedInstruction instruction = operation switch
            {
                "stx" => TestSupport.Short(Opcode.Stx, 1, 10),
                "xts" => TestSupport.Short(Opcode.Xts, 1, 10),
                "its" => TestSupport.Short(Opcode.Its, 1, 10),
                _ => TestSupport.Short(Opcode.Sti, 1, 10),
            };
            TestSupport.WriteWord(memory, 1, instruction, TestSupport.Short(Opcode.Mod, 0, 0));
            for (uint address = 180; address <= 230; address++)
                memory.Write(address, new Word48(0x0000_0000_1000UL + address));
            memory.Write(10, new Word48(0x777));
            memory.Write(200, new Word48(0x888));
            memory.Write(199, new Word48(0x999));
        };

        JitRunSnapshot run = TestSupport.CompileAndRun(load, state);
        Assert.AreEqual(JitRunOutcome.Exited, run.Result.Outcome);
        Assert.AreEqual(1, run.Result.InstructionsCompleted);
        TestSupport.CompareAfterSteps(run, 1);
    }

    [TestMethod]
    public void UtcAndWtcModificationRegisterMatchInterpreter()
    {
        var utcState = new InitialState { K = 1 };
        utcState.M[1] = 0;
        Action<CoreMemory> loadUtc = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Long(Opcode.Utc, 1, 5),
                TestSupport.Long(Opcode.Vtm, 2, 1));
            TestSupport.WriteWord(memory, 2,
                TestSupport.Long(Opcode.Stop, 0, 0),
                TestSupport.Long(Opcode.Stop, 0, 0));
        };
        JitRunSnapshot utcRun = TestSupport.CompileAndRun(loadUtc, utcState);
        Assert.AreEqual(JitRunOutcome.Stopped, utcRun.Result.Outcome);
        TestSupport.CompareAfterSteps(utcRun, utcRun.Result.InstructionsCompleted);
        Assert.AreEqual(6u, utcRun.Context.M[2]);

        var wtcState = new InitialState { K = 1 };
        wtcState.M[1] = 50;
        Action<CoreMemory> loadWtc = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Long(Opcode.Wtc, 1, 0),
                TestSupport.Long(Opcode.Vtm, 2, 1));
            TestSupport.WriteWord(memory, 2,
                TestSupport.Long(Opcode.Stop, 0, 0),
                TestSupport.Long(Opcode.Stop, 0, 0));
            memory.Write(50, new Word48(7));
        };
        JitRunSnapshot wtcRun = TestSupport.CompileAndRun(loadWtc, wtcState);
        Assert.AreEqual(JitRunOutcome.Stopped, wtcRun.Result.Outcome);
        TestSupport.CompareAfterSteps(wtcRun, wtcRun.Result.InstructionsCompleted);
        Assert.AreEqual(8u, wtcRun.Context.M[2]);
    }

    [TestMethod]
    public void ConditionalAInstructionsMatchInterpreterInAllModes()
    {
        const ulong bit41 = 1UL << 40;
        const ulong bit48 = 1UL << 47;
        var cases = new (Opcode Opcode, uint R, ulong A, bool Branch)[]
        {
            (Opcode.Uza, (uint)RFlags.Add, 0, true),
            (Opcode.Uza, (uint)RFlags.Add, bit41, false),
            (Opcode.U1a, (uint)RFlags.Add, 0, false),
            (Opcode.U1a, (uint)RFlags.Add, bit41, true),
            (Opcode.Uza, (uint)RFlags.Mult, bit48, true),
            (Opcode.Uza, (uint)RFlags.Mult, 0, false),
            (Opcode.U1a, (uint)RFlags.Mult, bit48, false),
            (Opcode.U1a, (uint)RFlags.Mult, 0, true),
            (Opcode.Uza, (uint)RFlags.Log, 0, true),
            (Opcode.Uza, (uint)RFlags.Log, 5, false),
            (Opcode.U1a, (uint)RFlags.Log, 5, true),
            (Opcode.U1a, (uint)RFlags.Log, 0, false),
            (Opcode.Uza, 0, 0, false),
            (Opcode.U1a, 0, bit41, true),
        };

        foreach ((Opcode opcode, uint r, ulong a, bool branch) in cases)
        {
            var state = new InitialState { K = 1, A = a, Y = 0x1234, R = r };
            state.M[1] = 0;
            Action<CoreMemory> load = memory =>
            {
                TestSupport.WriteWord(memory, 1,
                    TestSupport.Long(opcode, 1, 30),
                    TestSupport.Long(Opcode.Stop, 0, 0));
            };
            JitRunSnapshot run = TestSupport.CompileAndRun(load, state);
            Assert.AreEqual(JitRunOutcome.Exited, run.Result.Outcome, $"{opcode} {r:X} {a:X}");
            Assert.AreEqual(branch ? 30u : 1u, run.Context.K, $"{opcode} {r:X} {a:X}");
            TestSupport.CompareAfterSteps(run, 1);
            Assert.AreEqual(branch, !run.Context.IsRightHalf, $"{opcode} {r:X} {a:X}");
            Assert.AreEqual(a, run.Context.Y, $"{opcode} {r:X} {a:X}");
        }
    }

    [TestMethod]
    public void DivisionByZeroExceptionMatchesInterpreterState()
    {
        var state = new InitialState
        {
            K = 1,
            A = 0x123456789ABCUL,
            Y = 0x222,
            R = (uint)RFlags.Add,
        };
        state.M[1] = 0;
        Action<CoreMemory> load = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Short(Opcode.ADivX, 1, 2),
                TestSupport.Long(Opcode.Stop, 0, 0));
            memory.Write(2, Word48.Zero);
        };

        var cpuMemory = new CoreMemory();
        var jitCore = new CoreMemory();
        load(cpuMemory);
        load(jitCore);
        var jitMemory = new CoreMemoryJitMemory(jitCore);
        CpuProcessor cpu = TestSupport.CreateCpu(cpuMemory, state);
        JitExecutionContext context = TestSupport.CreateContext(state, jitMemory);
        var cache = new JitBlockCache(new ReflectionEmitBackend(), new JitCacheOptions { CompileThreshold = 1 });
        var key = new JitBlockKey(1, false, TestSupport.Profile);
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(key, jitMemory));
        var runner = new JitBlockRunner(cache);

        ProcessorException cpuException = Assert.ThrowsExactly<ProcessorException>(() => cpu.Step());
        ProcessorException jitException = Assert.ThrowsExactly<ProcessorException>(() => runner.TryRun(key, context, jitMemory));
        Assert.AreEqual(cpuException.Message, jitException.Message);

        Assert.AreEqual(cpu.K, context.K);
        Assert.AreEqual(cpu.RightInstruction, context.IsRightHalf);
        Assert.AreEqual(cpu.A.Value, context.A);
        Assert.AreEqual(cpu.Y.Value, context.Y);
        Assert.AreEqual(cpu.R, context.R);
        Assert.AreEqual(cpu.CActive, context.CActive);
        Assert.AreEqual(cpu.EffectiveAddress, context.EffectiveAddress);
        Assert.AreEqual(cpu.GetM(1), context.M[1]);
        Assert.AreEqual(0, context.CompletedInstructionsInBlock);
    }

    [TestMethod]
    public void DivisionMatchesInterpreterAcrossRandomOperands()
    {
        var random = new Random(0x5EED);
        for (int caseIndex = 0; caseIndex < 128; caseIndex++)
        {
            ulong a = (ulong)random.NextInt64() & 0xFFFFFFFFFFFFUL;
            ulong y = (ulong)random.NextInt64() & 0xFFFFFFFFFFFFUL;
            ulong divisor = (ulong)random.NextInt64() & 0xFFFFFFFFFFFFUL;
            uint r = (uint)random.Next(0, 64);
            var state = new InitialState { K = 1, A = a, Y = y, R = r };
            state.M[1] = 4;
            Action<CoreMemory> load = memory =>
            {
                TestSupport.WriteWord(memory, 1,
                    TestSupport.Short(Opcode.ADivX, 1, 16),
                    TestSupport.Long(Opcode.Stop, 0, 0));
                memory.Write(20, new Word48(divisor));
            };

            var cpuMemory = new CoreMemory();
            var jitCore = new CoreMemory();
            load(cpuMemory);
            load(jitCore);
            var jitMemory = new CoreMemoryJitMemory(jitCore);
            CpuProcessor cpu = TestSupport.CreateCpu(cpuMemory, state);
            JitExecutionContext context = TestSupport.CreateContext(state, jitMemory);
            var cache = new JitBlockCache(new ReflectionEmitBackend(), new JitCacheOptions { CompileThreshold = 1 });
            var key = new JitBlockKey(1, false, TestSupport.Profile);
            Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(key, jitMemory));
            var runner = new JitBlockRunner(cache);

            ProcessorException? cpuException = null;
            ProcessorException? jitException = null;
            try
            {
                cpu.Step();
                // The JIT block also contains the trailing STOP halfword; mirror it.
                cpu.Step();
            }
            catch (ProcessorException ex) { cpuException = ex; }
            try { runner.TryRun(key, context, jitMemory); }
            catch (ProcessorException ex) { jitException = ex; }

            Assert.AreEqual(cpuException?.Message, jitException?.Message, $"case {caseIndex}");
            Assert.AreEqual(cpu.K, context.K, $"K case {caseIndex}");
            Assert.AreEqual(cpu.RightInstruction, context.IsRightHalf, $"half case {caseIndex}");
            Assert.AreEqual(cpu.A.Value, context.A, $"A case {caseIndex}");
            Assert.AreEqual(cpu.Y.Value, context.Y, $"Y case {caseIndex}");
            Assert.AreEqual(cpu.R, context.R, $"R case {caseIndex}");
            Assert.AreEqual(cpu.CActive, context.CActive, $"CActive case {caseIndex}");
            Assert.AreEqual(cpu.GetM(1), context.M[1], $"M1 case {caseIndex}");
            if (cpuException is null)
                Assert.AreEqual(cpuMemory.Read(20).Value, jitCore.Read(20).Value, $"mem case {caseIndex}");
        }
    }

    [TestMethod]
    public void ArithmeticOverflowExceptionMatchesInterpreterState()
    {
        const ulong maxMantissa = (1UL << 40) - 1;
        const ulong largeWord = (0x7FUL << 41) | maxMantissa;
        var state = new InitialState
        {
            K = 1,
            A = largeWord,
            Y = 0x123,
            R = (uint)RFlags.Add,
        };
        state.M[1] = 0;
        Action<CoreMemory> load = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Short(Opcode.APlusX, 1, 2),
                TestSupport.Long(Opcode.Stop, 0, 0));
            memory.Write(2, new Word48(largeWord));
        };

        var cpuMemory = new CoreMemory();
        var jitCore = new CoreMemory();
        load(cpuMemory);
        load(jitCore);
        var jitMemory = new CoreMemoryJitMemory(jitCore);
        CpuProcessor cpu = TestSupport.CreateCpu(cpuMemory, state);
        JitExecutionContext context = TestSupport.CreateContext(state, jitMemory);
        var cache = new JitBlockCache(new ReflectionEmitBackend(), new JitCacheOptions { CompileThreshold = 1 });
        var key = new JitBlockKey(1, false, TestSupport.Profile);
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(key, jitMemory));
        var runner = new JitBlockRunner(cache);

        ProcessorException cpuException = Assert.ThrowsExactly<ProcessorException>(() => cpu.Step());
        ProcessorException jitException = Assert.ThrowsExactly<ProcessorException>(() => runner.TryRun(key, context, jitMemory));
        Assert.AreEqual("Arithmetic overflow", jitException.Message);
        Assert.AreEqual(cpuException.Message, jitException.Message);
        Assert.AreEqual(cpu.K, context.K);
        Assert.AreEqual(cpu.RightInstruction, context.IsRightHalf);
        Assert.AreEqual(cpu.A.Value, context.A);
        Assert.AreEqual(cpu.Y.Value, context.Y);
        Assert.AreEqual(cpu.R, context.R);
        Assert.AreEqual(cpu.CActive, context.CActive);
        Assert.AreEqual(cpu.EffectiveAddress, context.EffectiveAddress);
    }
}
