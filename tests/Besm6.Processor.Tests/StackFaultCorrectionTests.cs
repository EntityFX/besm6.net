using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.State;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Memory;
using Besm6.Processor.Supervisor;

namespace Besm6.Tests;
using Processor = global::Besm6.Processor.Cpu.Processor;

/// <summary>
/// Stack correction on the fault path. Normal push/pop is covered by
/// ProcessorStackSemanticsTests; this file pins what the supervisor fault path
/// does with corr_stack today and records the SIMH difference explicitly.
/// </summary>
[TestClass]
[TestCategory("Supervisor")]
public sealed class StackFaultCorrectionTests
{
    private static uint Half(uint opcode, uint address = 0, byte register = 0) =>
        ((uint)register << 20) | (opcode << 12) | address;

    private static (Processor Cpu, MappedMemoryBackend Memory, SupervisorControl Supervisor) Create()
    {
        var memory = new MappedMemoryBackend();
        var cpu = new Processor(memory, ProcessorProfile.Supervisor);
        memory.Assignment.SetPhysicalPage(0, 1); // instruction sheet
        memory.AssignmentBlocked = true;          // operands stay physical
        memory.ProtectionBlocked = true;
        var supervisor = (SupervisorControl)cpu.Supervisor!;
        supervisor.Mode = SupervisorMode.Mathematical;
        supervisor.Status = new(ControlUnitFlags.None);
        cpu.StartAt(8);
        return (cpu, memory, supervisor);
    }

    [TestMethod]
    public void SupervisorFaultLeavesStackDecrementedUntilHostCorrection()
    {
        var (cpu, memory, _) = Create();
        // ADivX 0(17): PrepareStack pre-decrements M[017] before the operand read.
        memory.HostMemory.Write(1024 + 8, new((ulong)Half((uint)Opcode.ADivX, 0, 15) << 24));
        memory.HostMemory.Write(1024, new(0UL)); // divisor at the decremented top
        cpu.SetM(15, 0x401);                     // 2001 (oct)
        cpu.SetA(0x889000000000UL);
        cpu.SetY(0xAB1234567890UL);
        cpu.SetR(0);

        Assert.IsFalse(cpu.Step());
        Assert.AreEqual(0x140u, cpu.K, "internal interrupt entry");
        Assert.AreEqual(0x400u, cpu.GetM(15),
            "C# supervisor fault path does not apply corr_stack automatically");

        cpu.StackCorrection();
        Assert.AreEqual(0x401u, cpu.GetM(15),
            "the host bridge publishes the pre-decrement correction");
    }

    [TestMethod]
    [Ignore("known gap: SIMH applies corr_stack at the fault itself " +
            "(M[017] += corr_stack in sim_instr, besm6_cpu.c:1930); the C# " +
            "supervisor fault path leaves M[017] decremented until the host calls " +
            "Processor.StackCorrection()")]
    public void SupervisorFaultAppliesStackCorrectionAutomatically()
    {
        Assert.Fail("no automatic corr_stack publication in the supervisor fault path");
    }
}
