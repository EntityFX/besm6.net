using Besm6.Architecture.Isa;
using Besm6.Architecture.Memory;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Processor.Memory;
using Besm6.Jit.Emit;
using Besm6.Jit.Memory;

namespace Besm6.Jit.Tests;

[TestClass]
public sealed class JitDifferentialTests
{
    [TestMethod]
    public void MultiInstructionBlockAcrossBothHalvesMatchesInterpreter()
    {
        var state = new InitialState { K = 1 };
        state.M[2] = 2;
        state.M[3] = 1;
        Action<CoreMemory> load = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Long(Opcode.Vtm, 1, 5),
                TestSupport.Long(Opcode.Utm, 2, 3));
            TestSupport.WriteWord(memory, 2,
                TestSupport.Short(Opcode.Xta, 2, 10),
                TestSupport.Short(Opcode.Atx, 3, 20));
            TestSupport.WriteWord(memory, 3,
                TestSupport.Long(Opcode.Stop, 0, 0),
                TestSupport.Long(Opcode.Stop, 0, 0));
            memory.Write(15, new Word48(0x123456789ABCUL));
        };

        JitRunSnapshot run = TestSupport.CompileAndRun(load, state);
        Assert.AreEqual(JitRunOutcome.Stopped, run.Result.Outcome);
        Assert.AreEqual(5, run.Result.InstructionsCompleted);
        TestSupport.CompareAfterSteps(run, 5);
        Assert.AreEqual(0x123456789ABCUL, run.JitCore.Read(21).Value);
        Assert.AreEqual(5u, run.Context.M[1]);
        Assert.AreEqual(5u, run.Context.M[2]);
    }

    [TestMethod]
    public void StackPreDecrementAndPostIncrementMatchInterpreter()
    {
        var preState = new InitialState { K = 1 };
        preState.M[15] = 100;
        Action<CoreMemory> loadPre = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Short(Opcode.Xta, 15, 0),
                TestSupport.Short(Opcode.Mod, 0, 0));
            memory.Write(99, new Word48(0x000000000077UL));
        };

        JitRunSnapshot preRun = TestSupport.CompileAndRun(loadPre, preState);
        Assert.AreEqual(JitRunOutcome.Exited, preRun.Result.Outcome);
        Assert.AreEqual(1, preRun.Result.InstructionsCompleted);
        TestSupport.CompareAfterSteps(preRun, 1);
        Assert.AreEqual(1, preRun.Context.StackCorrection);
        Assert.AreEqual(99u, preRun.Context.M[15]);
        Assert.AreEqual(0x77UL, preRun.Context.A);

        var postState = new InitialState { K = 1, A = 0x55 };
        postState.M[15] = 100;
        Action<CoreMemory> loadPost = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Short(Opcode.Atx, 15, 0),
                TestSupport.Short(Opcode.Mod, 0, 0));
        };

        JitRunSnapshot postRun = TestSupport.CompileAndRun(loadPost, postState);
        Assert.AreEqual(JitRunOutcome.Exited, postRun.Result.Outcome);
        Assert.AreEqual(1, postRun.Result.InstructionsCompleted);
        TestSupport.CompareAfterSteps(postRun, 1);
        Assert.AreEqual(0, postRun.Context.StackCorrection);
        Assert.AreEqual(101u, postRun.Context.M[15]);
        Assert.AreEqual(0x55UL, postRun.JitCore.Read(100).Value);
    }

    [TestMethod]
    public void IndexInstructionsAndRegisterTransferMatchInterpreter()
    {
        var state = new InitialState { K = 1, A = 0x12345 };
        state.M[1] = 5;
        state.M[2] = 3;
        state.M[3] = 0x2000;
        state.M[4] = 0x1111;
        Action<CoreMemory> load = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Short(Opcode.Ati, 1, 0),      // M[5] = A & 0x7fff; M0 = 0
                TestSupport.Short(Opcode.Ita, 2, 1));     // A = M[(1 + 3) & 0xf]; logical
            TestSupport.WriteWord(memory, 2,
                TestSupport.Short(Opcode.Mtj, 2, 3),      // M3 = M2; M0 = 0
                TestSupport.Short(Opcode.JPlusM, 4, 3));  // M3 = M3 + M4; M0 = 0
            TestSupport.WriteWord(memory, 3,
                TestSupport.Short(Opcode.Ntr, 1, 2),      // R = (2 + M1) & 0x3f
                TestSupport.Long(Opcode.Stop, 0, 0));
        };

        JitRunSnapshot run = TestSupport.CompileAndRun(load, state);
        Assert.AreEqual(JitRunOutcome.Stopped, run.Result.Outcome);
        Assert.AreEqual(6, run.Result.InstructionsCompleted);
        TestSupport.CompareAfterSteps(run, 6);
        Assert.AreEqual(0x12345u & 0x7FFFu, run.Context.M[5]);
        Assert.AreEqual(0u, run.Context.M[0]);
        Assert.AreEqual(3u + 0x1111u, run.Context.M[3]);
        Assert.AreEqual((2u + 5u) & 0x3Fu, run.Context.R);
    }

    [TestMethod]
    public void VjmComputesReturnWordAndBranchesLikeInterpreter()
    {
        var state = new InitialState { K = 1 };
        state.M[1] = 7;
        Action<CoreMemory> load = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Long(Opcode.Vjm, 1, 20),
                TestSupport.Long(Opcode.Stop, 0, 0));
        };

        JitRunSnapshot run = TestSupport.CompileAndRun(load, state);
        Assert.AreEqual(JitRunOutcome.Exited, run.Result.Outcome);
        Assert.AreEqual(1, run.Result.InstructionsCompleted);
        TestSupport.CompareAfterSteps(run, 1);
        Assert.AreEqual(2u, run.Context.M[1]);
        Assert.AreEqual(0u, run.Context.M[0]);
        Assert.AreEqual(20u, run.Context.K);
        Assert.IsFalse(run.Context.IsRightHalf);
        Assert.AreEqual(20u, run.Context.EffectiveAddress);
    }

    [TestMethod]
    public void ConditionalBranchesMatchInterpreterForTakenAndNotTaken()
    {
        var cases = new (Opcode Opcode, uint InitialM, bool ExpectBranch, uint ExpectedM)[]
        {
            (Opcode.Vzm, 0, true, 0),
            (Opcode.Vzm, 5, false, 5),
            (Opcode.V1m, 5, true, 5),
            (Opcode.V1m, 0, false, 0),
            (Opcode.Vlm, 0, false, 0),
            (Opcode.Vlm, 5, true, 6),
        };

        foreach ((Opcode opcode, uint initialM, bool expectBranch, uint expectedM) in cases)
        {
            var state = new InitialState { K = 1 };
            state.M[1] = initialM;
            Action<CoreMemory> load = memory =>
            {
                TestSupport.WriteWord(memory, 1,
                    TestSupport.Long(opcode, 1, 30),
                    TestSupport.Long(Opcode.Stop, 0, 0));
            };

            JitRunSnapshot run = TestSupport.CompileAndRun(load, state);
            Assert.AreEqual(JitRunOutcome.Exited, run.Result.Outcome, opcode.ToString());
            Assert.AreEqual(1, run.Result.InstructionsCompleted, opcode.ToString());
            TestSupport.CompareAfterSteps(run, 1);
            Assert.AreEqual(expectedM, run.Context.M[1], opcode.ToString());
            Assert.AreEqual(expectBranch ? 30u : 1u, run.Context.K, opcode.ToString());
            Assert.AreEqual(!expectBranch, run.Context.IsRightHalf, opcode.ToString());
        }
    }

    [TestMethod]
    public void ZeroOperandLoadAndStoreMatchInterpreter()
    {
        var loadState = new InitialState { K = 1, A = 0x1234 };
        Action<CoreMemory> load = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Short(Opcode.Xta, 1, 0),
                TestSupport.Long(Opcode.Stop, 0, 0));
        };
        JitRunSnapshot loadRun = TestSupport.CompileAndRun(load, loadState);
        Assert.AreEqual(JitRunOutcome.Stopped, loadRun.Result.Outcome);
        TestSupport.CompareAfterSteps(loadRun, 2);
        Assert.AreEqual(0UL, loadRun.Context.A);

        var storeState = new InitialState { K = 1, A = 0x5678 };
        Action<CoreMemory> store = memory =>
        {
            TestSupport.WriteWord(memory, 1,
                TestSupport.Short(Opcode.Atx, 1, 0),
                TestSupport.Long(Opcode.Stop, 0, 0));
            memory.Write(0, new Word48(0x77));
        };
        JitRunSnapshot storeRun = TestSupport.CompileAndRun(store, storeState);
        Assert.AreEqual(JitRunOutcome.Stopped, storeRun.Result.Outcome);
        TestSupport.CompareAfterSteps(storeRun, 2);
        Assert.AreEqual(0x77UL, storeRun.JitCore.Read(0).Value);
    }

    [TestMethod]
    public void SelfModifyingStoreExitsForInvalidationAndRedecode()
    {
        var state = new InitialState { K = 1 };
        state.M[1] = 0;
        state.M[2] = 0;
        DecodedInstruction left = TestSupport.Short(Opcode.Atx, 1, 1);
        DecodedInstruction oldRight = TestSupport.Long(Opcode.Vtm, 2, 3);
        DecodedInstruction newRight = TestSupport.Long(Opcode.Vtm, 2, 7);
        ulong newWord = InstructionCodec.EncodeWord(left, newRight);
        state.A = newWord;

        Action<CoreMemory> load = memory =>
        {
            memory.Write(1, TestSupport.Word(left, oldRight));
            TestSupport.WriteWord(memory, 2,
                TestSupport.Long(Opcode.Stop, 0, 0),
                TestSupport.Long(Opcode.Stop, 0, 0));
        };

        // Both memories and states are needed to continue the comparison after CodeModified.
        var cpuMemory = new CoreMemory();
        var jitCore = new CoreMemory();
        load(cpuMemory);
        load(jitCore);
        var jitMemory = new CoreMemoryJitMemory(jitCore);
        var cpu = TestSupport.CreateCpu(cpuMemory, state);
        JitExecutionContext context = TestSupport.CreateContext(state, jitMemory);
        var cache = new JitBlockCache(new ReflectionEmitBackend(), new JitCacheOptions { CompileThreshold = 1 });
        var runner = new JitBlockRunner(cache);
        var key = new JitBlockKey(1, false, TestSupport.Profile);
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(key, jitMemory));

        JitRunResult first = runner.TryRun(key, context, jitMemory);
        Assert.AreEqual(JitRunOutcome.CodeModified, first.Outcome);
        Assert.AreEqual(1, first.InstructionsCompleted);
        Assert.AreEqual(1u, context.K);
        Assert.IsTrue(context.IsRightHalf);
        Assert.AreEqual(0u, context.M[2]);
        TestSupport.CompareAfterSteps(new JitRunSnapshot(cpuMemory, jitCore, cpu, context, first, cache, key), 1);
        Assert.IsFalse(cache.TryGetCompiled(key, jitMemory, out _));

        var nextKey = new JitBlockKey(1, true, TestSupport.Profile);
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(nextKey, jitMemory));
        JitRunResult second = runner.TryRun(nextKey, context, jitMemory);
        Assert.AreEqual(JitRunOutcome.Stopped, second.Outcome);
        Assert.AreEqual(2, second.InstructionsCompleted);
        TestSupport.CompareAfterSteps(new JitRunSnapshot(cpuMemory, jitCore, cpu, context, second, cache, nextKey), 2);
        Assert.AreEqual(7u, context.M[2]);
    }

    [TestMethod]
    public void CActiveModificationIsSupportedAndBudgetPreventsPartialExecution()
    {
        var state = new InitialState { K = 1, C = 10, CActive = true };
        Action<CoreMemory> load = memory =>
        {
            TestSupport.WriteWord(memory, 1, TestSupport.Long(Opcode.Vtm, 1, 2), TestSupport.Long(Opcode.Stop, 0, 0));
        };

        JitRunSnapshot run = TestSupport.CompileAndRun(load, state);
        Assert.AreEqual(JitRunOutcome.Stopped, run.Result.Outcome);
        Assert.AreEqual(2, run.Result.InstructionsCompleted);
        TestSupport.CompareAfterSteps(run, 2);
        Assert.AreEqual(12u, run.Context.M[1]);
        Assert.AreEqual(12u, run.Context.EffectiveAddress);
        Assert.IsFalse(run.Context.CActive);

        var core = new CoreMemory();
        load(core);
        var memory = new CoreMemoryJitMemory(core);
        var cache = new JitBlockCache(new ReflectionEmitBackend(), new JitCacheOptions { CompileThreshold = 1 });
        var key = new JitBlockKey(1, false, TestSupport.Profile);
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(key, memory));
        var runner = new JitBlockRunner(cache);
        var context = new JitExecutionContext(memory) { K = 1 };
        JitRunResult budget = runner.TryRun(key, context, memory, maxInstructions: 1);
        Assert.AreEqual(JitRunOutcome.BudgetExhausted, budget.Outcome);
        Assert.AreEqual(1u, context.K);
        Assert.AreEqual(0, context.CompletedInstructionsInBlock);

        JitRunResult mismatch = runner.TryRun(new JitBlockKey(2, false, TestSupport.Profile), context, memory);
        Assert.AreEqual(JitRunOutcome.Fallback, mismatch.Outcome);
    }

    [TestMethod]
    public void RandomSupportedStraightLineBlocksMatchInterpreter()
    {
        var random = new Random(20261215);
        Opcode[] opcodes =
        {
            Opcode.Vtm, Opcode.Utm, Opcode.Xta, Opcode.Atx,
            Opcode.Ati, Opcode.Ita, Opcode.Mtj, Opcode.JPlusM, Opcode.Ntr,
        };

        for (int iteration = 0; iteration < 40; iteration++)
        {
            int length = random.Next(1, 6);
            DecodedInstruction[] instructions = new DecodedInstruction[length + 1];
            for (int index = 0; index < length; index++)
            {
                Opcode opcode = opcodes[random.Next(opcodes.Length)];
                int register = random.Next(16);
                int address = random.Next(100, 200);
                bool isLong = opcode is Opcode.Vtm or Opcode.Utm;
                instructions[index] = isLong
                    ? TestSupport.Long(opcode, register, address)
                    : TestSupport.Short(opcode, register, address);
            }
            instructions[length] = TestSupport.Long(Opcode.Stop, 0, 0);

            var state = new InitialState
            {
                K = 1,
                A = (ulong)random.NextInt64() & 0xFFFFFFFFFFFFUL,
                Y = (ulong)random.NextInt64() & 0xFFFFFFFFFFFFUL,
                R = (uint)random.Next(64),
            };
            state.M[15] = 1000;
            for (int index = 0; index < 16; index++)
                state.M[index] = (uint)random.Next(0, 32);

            Action<CoreMemory> load = memory =>
            {
                for (int index = 0; index < instructions.Length; index++)
                {
                    uint wordAddress = 1 + (uint)(index / 2);
                    if (index % 2 == 0)
                    {
                        DecodedInstruction right = index + 1 < instructions.Length
                            ? instructions[index + 1]
                            : TestSupport.Long(Opcode.Stop, 0, 0);
                        TestSupport.WriteWord(memory, wordAddress, instructions[index], right);
                    }
                }
                for (uint address = 100; address < 220; address++)
                    memory.Write(address, new Word48((ulong)address * 0x101UL));
            };

            JitRunSnapshot run = TestSupport.CompileAndRun(load, state);
            Assert.IsTrue(run.Result.Outcome is JitRunOutcome.Stopped or JitRunOutcome.CodeModified, $"iteration {iteration}: {run.Result.Outcome}");
            TestSupport.CompareAfterSteps(run, run.Result.InstructionsCompleted);
        }
    }
}
