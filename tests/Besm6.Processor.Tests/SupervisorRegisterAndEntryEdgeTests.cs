using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Cpu;
using Besm6.Processor.Memory;
using Besm6.Processor.Supervisor;

namespace Besm6.Tests;
using Processor = global::Besm6.Processor.Cpu.Processor;

/// <summary>
/// Interrupt entry/return saved-status fields, M20 modification restoration,
/// and the 002 special-register range. These pin the documented TO-8/reference
/// encodings without changing product behavior.
/// </summary>
[TestClass]
[TestCategory("Supervisor")]
public sealed class SupervisorRegisterAndEntryEdgeTests
{
    private static uint Half(Opcode opcode, uint address = 0, byte register = 0) =>
        ((uint)register << 20) | ((uint)opcode << 12) | address;

    private static (Processor Cpu, MappedMemoryBackend Memory, ISupervisorControl Supervisor) Create(
        uint left, uint right = 0)
    {
        var memory = new MappedMemoryBackend();
        memory.HostMemory.Write(8, new(((ulong)left << 24) | right));
        var cpu = new Processor(memory, ProcessorProfile.Supervisor);
        cpu.StartAt(8);
        return (cpu, memory, cpu.Supervisor!);
    }

    [TestMethod]
    public void ExternalEntryCapturesAddressControlsModeAndModificationFlag()
    {
        var (cpu, _, supervisor) = Create(0);
        supervisor.Status = new((ControlUnitFlags)0x407); // address controls + stop-on-internal
        supervisor.Mode = SupervisorMode.Extracode;
        cpu.StartAt(0x123);
        cpu.C = 42;
        cpu.CActive = true;

        supervisor.EnterExternal();

        // SPSW = (PSW & address controls) | supervisor mode | MOD_RK.
        Assert.AreEqual(0x417u, supervisor.SavedFlags);
        Assert.AreEqual(0x123u, supervisor.ReadModifier(27));
        Assert.AreEqual(0x141u, cpu.K);
        Assert.IsFalse(cpu.RightInstruction);
        Assert.IsFalse(cpu.CActive);
        Assert.AreEqual(SupervisorMode.Interrupt, supervisor.Mode);
        Assert.AreEqual(0x407u, supervisor.Status.EncodedControls);
    }

    [TestMethod]
    public void InternalEntrySavesHalfNextWordAndModificationFields()
    {
        var (cpu, _, supervisor) = Create(0);
        supervisor.Status = new((ControlUnitFlags)0x417);
        supervisor.Mode = SupervisorMode.Extracode;
        cpu.StartAt(0x456);
        cpu.C = 42;
        cpu.CActive = true;

        supervisor.EnterInternal(1UL << 19, 0x123, 0x300u /* right + next */);

        Assert.AreEqual(0x717u, supervisor.SavedFlags);
        Assert.AreEqual(0x123u, supervisor.ReadModifier(27));
        Assert.AreEqual(0x140u, cpu.K);
        Assert.IsFalse(cpu.RightInstruction);
        Assert.IsFalse(cpu.CActive);
        Assert.AreEqual(SupervisorMode.Interrupt, supervisor.Mode);
        Assert.AreEqual(0x417u, supervisor.Status.EncodedControls);
    }

    [TestMethod]
    public void ReturnFromInterruptRestoresModificationOnlyWithNonZeroM20()
    {
        var (cpu, _, supervisor) = Create(0);
        supervisor.Status = new((ControlUnitFlags)0x417); // keep MatchWriteAddress 0x10
        supervisor.WriteModifier(26, 0x222);
        supervisor.WriteModifier(23, 0x100u | 0x10u | (uint)SupervisorMode.Extracode << 2);
        cpu.C = 77;

        supervisor.ReturnFromInterrupt(2);
        Assert.AreEqual(0x222u, cpu.K);
        Assert.IsTrue(cpu.RightInstruction);
        Assert.AreEqual(SupervisorMode.Extracode, supervisor.Mode);
        Assert.IsTrue(cpu.CActive, "SPSW_MOD_RK with non-zero M20 re-arms modification");
        Assert.AreEqual(0x10u, supervisor.Status.EncodedControls,
            "return keeps only the current write-watch bit and SPSW address controls");

        supervisor.WriteModifier(26, 0x333);
        cpu.C = 0;
        supervisor.ReturnFromInterrupt(2);
        Assert.AreEqual(0x333u, cpu.K);
        Assert.IsFalse(cpu.CActive, "zero M20 clears MOD_RK at return");
    }

    [TestMethod]
    public void ModInstructionWritesRpRzAndClearsGrpThrough002Range()
    {
        var (cpu, memory, _) = Create(Half(Opcode.Mod, 0x10));
        cpu.SetA(1UL | (2UL << 5) | (3UL << 10) | (4UL << 15));
        cpu.Step();
        CollectionAssert.AreEqual(new uint[] { 1, 2, 3, 4 }, memory.Assignment.GetAssignmentGroup(0));

        var (cpuRz, memoryRz, _) = Create(Half(Opcode.Mod, 0x18));
        cpuRz.SetA(0x5AUL << 20);
        cpuRz.Step();
        Assert.AreEqual(0x5Au, memoryRz.Assignment.OperandProtectionMask);

        var (cpuGrp, _, supervisorGrp) = Create(Half(Opcode.Mod, 0x1F));
        supervisorGrp.LatchInternalCause(0x1234);
        cpuGrp.SetA(0);
        cpuGrp.Step();
        Assert.AreEqual(0UL, supervisorGrp.InternalInterrupts);
    }

    [TestMethod]
    public void SpecialModifierRegisterRangeEdges()
    {
        var (cpu, _, supervisor) = Create(0);
        cpu.SetM(3, 0x1234);
        Assert.AreEqual(0x1234u, supervisor.ReadModifier(3));

        supervisor.WriteModifier(0, 123);
        Assert.AreEqual(0u, cpu.GetM(0), "M0 address modification is never stored");
        Assert.AreEqual(0u, supervisor.ReadModifier(0));

        supervisor.WriteModifier(3, 0x1FFFF);
        Assert.AreEqual(0x7FFFu, cpu.GetM(3), "modifier writes are 15-bit");

        supervisor.WriteModifier(16, 0x1234);
        Assert.AreEqual(0x1234u, cpu.C);
        Assert.AreEqual(0x1234u, supervisor.ReadModifier(16));

        supervisor.WriteModifier(23, 0xFFFF);
        Assert.AreEqual(0x73Fu, supervisor.SavedFlags);
        supervisor.WriteModifier(26, 0x1ABCD);
        Assert.AreEqual(0x2BCDu, supervisor.ReadModifier(26));
        supervisor.WriteModifier(27, 0x7654);
        Assert.AreEqual(0x7654u, supervisor.ReadModifier(27));

        Assert.ThrowsExactly<ProcessorException>(() => supervisor.ReadModifier(17));
        Assert.ThrowsExactly<ProcessorException>(() => supervisor.ReadModifier(28));
        Assert.ThrowsExactly<ProcessorException>(() => supervisor.ReadModifier(29));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => supervisor.ReadModifier(32));
        supervisor.WriteModifier(17, 0x403);
        Assert.AreEqual(0x403u, supervisor.Status.EncodedControls);

        supervisor.LatchInternalCause(0x1234);
        supervisor.WriteRegister(0x1F, new(0x6));
        Assert.AreEqual(0x4UL, supervisor.InternalInterrupts,
            "GRP write clears bits by ACC&value OR-latch semantics");
    }

    [TestMethod]
    public void RuuControlRegisterBitsMapToStoreParityAndAvostFlags()
    {
        var (_, memory, supervisor) = Create(0);
        supervisor.WriteRegister(0x45, Word48.Zero); // AVOST disable + left invert
        Assert.IsTrue(supervisor.ArithmeticStopBlocked);
        Assert.IsFalse(memory.InvertRightStoreControl);
        Assert.IsTrue(memory.InvertLeftStoreControl);

        supervisor.WriteRegister(0x42, Word48.Zero); // right invert only
        Assert.IsFalse(supervisor.ArithmeticStopBlocked);
        Assert.IsTrue(memory.InvertRightStoreControl);
        Assert.IsFalse(memory.InvertLeftStoreControl);
    }
}
