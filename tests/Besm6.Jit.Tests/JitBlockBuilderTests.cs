using Besm6.Architecture.Isa;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Processor.Memory;
using Besm6.Jit.Memory;

namespace Besm6.Jit.Tests;

[TestClass]
public sealed class JitBlockBuilderTests
{
    [TestMethod]
    public void BuildsStraightLinePlanAcrossHalvesAndTracksFingerprint()
    {
        var core = new CoreMemory();
        TestSupport.WriteWord(core, 10, TestSupport.Long(Opcode.Vtm, 1, 5), TestSupport.Long(Opcode.Utm, 2, 3));
        TestSupport.WriteWord(core, 11, TestSupport.Short(Opcode.Xta, 2, 10), TestSupport.Long(Opcode.Stop, 0, 0));
        var memory = new CoreMemoryJitMemory(core);

        var builder = new JitBlockBuilder();
        JitBlockPlan? plan = builder.Build(new JitBlockKey(10, false, TestSupport.Profile), memory);

        Assert.IsNotNull(plan);
        Assert.AreEqual(4, plan.InstructionCount);
        Assert.AreEqual(10u, plan.WordStart);
        Assert.AreEqual(12u, plan.WordEndExclusive);
        Assert.AreEqual(12u, plan.FallthroughAddress);
        Assert.IsFalse(plan.FallthroughRightHalf);
        Assert.AreEqual(Opcode.Vtm, plan.Instructions[0].Opcode);
        Assert.IsFalse(plan.Instructions[0].RightHalf);
        Assert.AreEqual(Opcode.Utm, plan.Instructions[1].Opcode);
        Assert.IsTrue(plan.Instructions[1].RightHalf);
        Assert.AreEqual(Opcode.Xta, plan.Instructions[2].Opcode);
        Assert.AreEqual(Opcode.Stop, plan.Instructions[3].Opcode);
        Assert.IsTrue(plan.Instructions[3].RightHalf);

        ulong original = plan.Fingerprint;
        TestSupport.WriteWord(core, 11, TestSupport.Short(Opcode.Ntr, 2, 10), TestSupport.Long(Opcode.Stop, 0, 0));
        Assert.AreNotEqual(original, JitCodeFingerprint.Compute(memory, plan.WordStart, plan.WordEndExclusive));
    }

    [TestMethod]
    public void StopsBeforeUnsupportedInstructionAndRejectsEmptyBlocks()
    {
        var core = new CoreMemory();
        TestSupport.WriteWord(core, 20, TestSupport.Long(Opcode.Vtm, 1, 5), TestSupport.Short(Opcode.Mod, 2, 1));
        var memory = new CoreMemoryJitMemory(core);
        var builder = new JitBlockBuilder();

        JitBlockPlan? plan = builder.Build(new JitBlockKey(20, false, TestSupport.Profile), memory);
        Assert.IsNotNull(plan);
        Assert.AreEqual(1, plan.InstructionCount);
        Assert.AreEqual(20u, plan.FallthroughAddress);
        Assert.IsTrue(plan.FallthroughRightHalf);

        Assert.IsNull(builder.Build(new JitBlockKey(20, true, TestSupport.Profile), memory));
        Assert.IsNull(builder.Build(new JitBlockKey(0, false, TestSupport.Profile), memory));
        Assert.IsNull(builder.Build(new JitBlockKey(20, false, ""), memory));
    }

    [TestMethod]
    public void RespectsInstructionCapAndStopsAtTerminalBranch()
    {
        var core = new CoreMemory();
        TestSupport.WriteWord(core, 30, TestSupport.Long(Opcode.Vtm, 1, 1), TestSupport.Long(Opcode.Utm, 2, 2));
        TestSupport.WriteWord(core, 31, TestSupport.Long(Opcode.Vtm, 3, 3), TestSupport.Long(Opcode.Stop, 0, 0));
        var memory = new CoreMemoryJitMemory(core);

        JitBlockPlan? capped = new JitBlockBuilder(2).Build(new JitBlockKey(30, false, TestSupport.Profile), memory);
        Assert.IsNotNull(capped);
        Assert.AreEqual(2, capped.InstructionCount);
        Assert.AreEqual(31u, capped.FallthroughAddress);
        Assert.IsFalse(capped.FallthroughRightHalf);

        TestSupport.WriteWord(core, 40, TestSupport.Long(Opcode.Vzm, 1, 50), TestSupport.Long(Opcode.Stop, 0, 0));
        JitBlockPlan? branch = new JitBlockBuilder().Build(new JitBlockKey(40, false, TestSupport.Profile), memory);
        Assert.IsNotNull(branch);
        Assert.AreEqual(1, branch.InstructionCount);
        Assert.AreEqual(Opcode.Vzm, branch.Instructions[0].Opcode);
    }
}
