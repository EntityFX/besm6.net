using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.State;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Memory;
using Besm6.Processor.Supervisor;

namespace Besm6.Tests;
using Processor = global::Besm6.Processor.Cpu.Processor;

/// <summary>
/// Arithmetic fault delivery: the cause bits C# latches into the internal
/// interrupt register for overflow and division by zero.
/// SIMH additionally sets GRP_RAM_CHECK (GRP bit 4) in both cases; that is
/// covered by an explicit known-gap test below, not silently asserted away.
/// </summary>
[TestClass]
[TestCategory("Supervisor")]
public sealed class ArithmeticFaultCauseTests
{
    private static uint Half(uint opcode, uint address = 0, byte register = 0) =>
        ((uint)register << 20) | (opcode << 12) | address;

    private static (Processor Cpu, MappedMemoryBackend Memory, SupervisorControl Supervisor) Create()
    {
        var memory = new MappedMemoryBackend();
        var cpu = new Processor(memory, ProcessorProfile.Supervisor);
        // Mathematical mode: resolve pages and let arithmetic faults enter the
        // internal-interrupt path. No stop controls, no protection.
        memory.Assignment.SetPhysicalPage(0, 1);
        memory.Assignment.SetPhysicalPage(1, 2);
        memory.AssignmentBlocked = false;
        memory.ProtectionBlocked = false;
        var supervisor = (SupervisorControl)cpu.Supervisor!;
        supervisor.Mode = SupervisorMode.Mathematical;
        supervisor.Status = new(ControlUnitFlags.None);
        cpu.StartAt(8);
        return (cpu, memory, supervisor);
    }

    private static void StoreInstruction(MappedMemoryBackend memory, ulong word) =>
        memory.HostMemory.Write(1024 + 8, new(word));

    [TestMethod]
    public void DivisionByZeroLatchesDivZeroAndCheckBits()
    {
        var (cpu, memory, supervisor) = Create();
        StoreInstruction(memory, (ulong)Half((uint)Opcode.ADivX, 1024) << 24);
        memory.HostMemory.Write(2048, new(0UL));
        cpu.SetA(0x889000000000UL);
        cpu.SetY(0xAB1234567890UL);
        cpu.SetR(0);

        Assert.IsFalse(cpu.Step());
        Assert.AreEqual(0x140u, cpu.K, "internal interrupt vector");
        // SIMH GRP_DIVZERO|GRP_RAM_CHECK = 0o34000000; bits 21..23 plus bit 4.
        Assert.AreEqual(7UL << 20, supervisor.InternalInterrupts,
            "C# latches GRP_DIVZERO (0o34000000) without GRP_RAM_CHECK");
        Assert.AreEqual(0UL, supervisor.InternalInterrupts & 0x8UL,
            "C# does not model GRP_RAM_CHECK (bit 4) yet");
    }

    [TestMethod]
    public void OverflowLatchesOverflowAndCheckBits()
    {
        var (cpu, memory, supervisor) = Create();
        StoreInstruction(memory, (ulong)Half((uint)Opcode.AMulX, 1024) << 24);
        memory.HostMemory.Write(2048, new(0x868000000000UL));
        cpu.SetA(0xFE8000000000UL);
        cpu.SetY(0xAB1234567890UL);
        cpu.SetR(6);

        Assert.IsFalse(cpu.Step());
        Assert.AreEqual(0x140u, cpu.K, "internal interrupt vector");
        // SIMH GRP_OVERFLOW|GRP_RAM_CHECK = 0o14000000; bits 20..21 plus bit 4.
        Assert.AreEqual(3UL << 20, supervisor.InternalInterrupts,
            "C# latches GRP_OVERFLOW (0o14000000) without GRP_RAM_CHECK");
        Assert.AreEqual(0UL, supervisor.InternalInterrupts & 0x8UL,
            "C# does not model GRP_RAM_CHECK (bit 4) yet");
    }

    [TestMethod]
    [Ignore("known gap: SIMH sets GRP_RAM_CHECK (GRP bit 4, 0o10) together with " +
            "GRP_OVERFLOW/GRP_DIVZERO in besm6_cpu.c:2060/2068; C# latches only the " +
            "cause bits 3<<20 / 7<<20 into the internal interrupt register")]
    public void ArithmeticFaultRaisesRamCheckBit()
    {
        var (cpu, memory, supervisor) = Create();
        StoreInstruction(memory, (ulong)Half((uint)Opcode.ADivX, 1024) << 24);
        memory.HostMemory.Write(2048, new(0UL));
        cpu.SetA(0x889000000000UL);
        cpu.Step();
        Assert.AreNotEqual(0UL, supervisor.InternalInterrupts & 0x8UL);
    }

    [TestMethod]
    [Ignore("known gap: SIMH stops the run with STOP_DOUBLE_INTR when a second " +
            "internal interrupt is delivered in the same boundary loop (iintr > 1, " +
            "besm6_cpu.c ~2075); C# has no iintr/double-interrupt guard")]
    public void SecondInternalInterruptInSameBoundaryStopsWithDoubleInterrupt()
    {
        Assert.Fail("no iintr guard in the C# processor");
    }
}
