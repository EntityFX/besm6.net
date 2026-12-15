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
/// Arithmetic fault delivery: the cause bits C# latches into the internal
/// interrupt register for overflow and division by zero, matching reference
/// GRP_OVERFLOW|GRP_RAM_CHECK / GRP_DIVZERO|GRP_RAM_CHECK.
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
        // reference GRP_DIVZERO|GRP_RAM_CHECK = 0o34000010 (bits 21..23 plus bit 4).
        Assert.AreEqual((7UL << 20) | 8UL, supervisor.InternalInterrupts,
            "division by zero latches GRP_DIVZERO and GRP_RAM_CHECK");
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
        // reference GRP_OVERFLOW|GRP_RAM_CHECK = 0o14000010 (bits 20..21 plus bit 4).
        Assert.AreEqual((3UL << 20) | 8UL, supervisor.InternalInterrupts,
            "overflow latches GRP_OVERFLOW and GRP_RAM_CHECK");
    }

    [TestMethod]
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
    public void SecondInternalInterruptInSameBoundaryStopsWithDoubleInterrupt()
    {
        var (cpu, memory, supervisor) = Create();
        // First fault: division by zero at 0010 (oct).
        StoreInstruction(memory, (ulong)Half((uint)Opcode.ADivX, 1024) << 24);
        memory.HostMemory.Write(2048, new(0UL));
        cpu.SetA(0x889000000000UL);
        cpu.SetR(0);
        Assert.IsFalse(cpu.Step());
        Assert.AreEqual(0x140u, cpu.K);

        // Handler first instruction also faults before any instruction completes:
        // reference iintr becomes 2 -> STOP_DOUBLE_INTR.
        memory.HostMemory.Write(0x140, new((ulong)Half((uint)Opcode.ADivX, 1024) << 24));
        memory.HostMemory.Write(1024, new(0UL));
        var stop = Assert.ThrowsExactly<ProcessorException>(() => cpu.Step());
        Assert.AreEqual("Double interrupt", stop.Message);
        Assert.AreEqual(0x140u, cpu.K);
        Assert.AreEqual((7UL << 20) | 8UL, supervisor.InternalInterrupts);
    }

    [TestMethod]
    public void ExternalInterruptWaitsOneInstructionAfterInternalEntry()
    {
        var (cpu, memory, supervisor) = Create();
        // First fault enters internal interrupt at 0140 (no external pending yet).
        StoreInstruction(memory, (ulong)Half((uint)Opcode.ADivX, 1024) << 24);
        memory.HostMemory.Write(2048, new(0UL));
        cpu.SetA(0x889000000000UL);
        cpu.SetR(0);
        Assert.IsFalse(cpu.Step());
        Assert.AreEqual(0x140u, cpu.K);

        // Isolate the iintr guard: external interrupt enable is clear in this
        // status (as if the handler had already released INTR_DISABLE) and an
        // external request is pending before the first handler instruction.
        supervisor.Status = new(ControlUnitFlags.None);
        var io = new PendingIo();
        supervisor.Io = io;
        // Handler first instruction: branch to 0150 (direct physical in interrupt mode).
        memory.PhysicalMemory.WriteRaw(0x140,
            MemoryWord50.Form(new((ulong)Half((uint)Opcode.Uj, 0x150) << 24), false, false));
        memory.PhysicalMemory.WriteRaw(0x150,
            MemoryWord50.Form(new((ulong)Half((uint)Opcode.Uj, 0x170) << 24), false, false));
        memory.PhysicalMemory.WriteRaw(0x141,
            MemoryWord50.Form(new((ulong)Half((uint)Opcode.Uj, 0x160) << 24), false, false));

        Assert.IsFalse(io.Latched, "external entry must not precede the internal handler instruction");
        cpu.Step();
        Assert.AreEqual(0x150u, cpu.K, "the internal handler instruction executes first");
        Assert.IsFalse(io.Latched, "iintr blocks external acceptance until one instruction completes");
        Assert.IsTrue(supervisor.AcceptsExternalInterrupt);

        cpu.Step();
        Assert.IsTrue(io.Latched, "after one completed instruction the pending external is accepted");
        Assert.AreEqual(0x160u, cpu.K, "external vector 0141 executed before the old 0150");
    }

    private sealed class PendingIo : ISupervisorIo
    {
        public bool Latched { get; private set; }
        public ulong PendingExternalInterrupts => 1;
        public bool PendingPeripheralInterrupt => true;
        public void LatchPeripheralInterrupt() => Latched = true;
        public Word48 ReadRegister(uint register) => Word48.Zero;
        public void WriteRegister(uint register, Word48 value) { }
        public Word48 ReadDevice(uint address) => Word48.Zero;
        public void WriteDevice(uint address, Word48 value) { }
    }

    [TestMethod]
    public void AvostDisabledEntersArithmeticInterruptDespiteHaltControls()
    {
        var (cpu, memory, supervisor) = Create();
        // Reset state has RUU_AVOST_DISABLE set (ArithmeticStopBlocked == true):
        // reference STOP_DIVZERO skips the stop ret when AVOST is disabled.
        Assert.IsTrue(supervisor.ArithmeticStopBlocked);
        supervisor.Status = new(ControlUnitFlags.StopOnInternalInterrupt |
            ControlUnitFlags.StopOnControlInterrupt);
        StoreInstruction(memory, (ulong)Half((uint)Opcode.ADivX, 1024) << 24);
        memory.HostMemory.Write(2048, new(0UL));
        cpu.SetA(0x889000000000UL);
        cpu.SetR(0);

        Assert.IsFalse(cpu.Step());
        Assert.AreEqual(0x140u, cpu.K);
        Assert.AreEqual((7UL << 20) | 8UL, supervisor.InternalInterrupts);
    }

    [TestMethod]
    public void AvostEnabledWithHaltControlsStopsBeforeInterruptEntry()
    {
        var (cpu, memory, supervisor) = Create();
        // 002 register 0100 bit 0 clear clears RUU_AVOST_DISABLE.
        supervisor.Mode = SupervisorMode.Extracode;
        supervisor.WriteRegister(0x40, Word48.Zero);
        supervisor.Mode = SupervisorMode.Mathematical;
        Assert.IsFalse(supervisor.ArithmeticStopBlocked);
        supervisor.Status = new(ControlUnitFlags.StopOnInternalInterrupt);
        StoreInstruction(memory, (ulong)Half((uint)Opcode.ADivX, 1024) << 24);
        memory.HostMemory.Write(2048, new(0UL));
        cpu.SetA(0x889000000000UL);
        cpu.SetR(0);

        var stop = Assert.ThrowsExactly<SupervisorHaltException>(() => cpu.Step());
        Assert.AreEqual((7UL << 20) | 8UL, stop.Signal);
        Assert.AreEqual(8u, cpu.K, "STOP_DIVZERO returns before op_int_1");
        Assert.AreEqual(0UL, supervisor.InternalInterrupts,
            "reference latches GRP cause only after the halt-control check");
    }
}
