using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Numerics;
using Besm6.Processor.Cpu;
using Besm6.Runtime;
using Besm6.Runtime.Devices;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;

namespace Besm6.Tests;

[TestClass]
public sealed class SupervisorIoPeripheralConformanceTests
{
    private static (MappedMemoryBackend Memory, EventScheduler Scheduler, SupervisorIoController Io) Create()
    {
        var memory = new MappedMemoryBackend();
        var scheduler = new EventScheduler();
        return (memory, scheduler, new(memory, scheduler, () => { }));
    }

    [TestMethod]
    public void PaperReaderUnknownControlsAreIgnoredAndAbsentReaderStaysNotReady()
    {
        var (_, scheduler, io) = Create();
        Assert.AreEqual(0UL, io.ReadDevice(2073).Value & (1UL << 15)); // FS1 not attached
        io.WriteDevice(8, new(4));
        io.WriteDevice(8, new(5));
        scheduler.AdvanceTo(100);
        Assert.AreEqual(0UL, io.ReadDevice(2060).Value);
        Assert.AreEqual(0UL, io.ExternalInterrupts & (1UL << 41));

        io.AttachPaperTape(0, new byte[] { 17, 29 });
        Assert.AreNotEqual(0UL, io.ReadDevice(2073).Value & (1UL << 15));
        // reference fs_control default logs unknown commands and changes no state.
        foreach (uint unknown in new uint[] { 1, 2, 3, 6, 7 })
            io.WriteDevice(8, new(unknown));
        scheduler.AdvanceTo(500);
        Assert.AreEqual(0UL, io.ReadDevice(2060).Value);
        io.WriteDevice(8, new(0)); // motor off
        io.WriteDevice(8, new(4)); // start
        io.WriteDevice(8, new(5));
        scheduler.AdvanceTo(520);
        Assert.AreEqual(0UL, io.ReadDevice(2060).Value); // starting dummy row
        io.WriteDevice(8, new(5));
        scheduler.AdvanceTo(540);
        Assert.AreEqual(17UL, io.ReadDevice(2060).Value);
        io.WriteDevice(8, new(5));
        scheduler.AdvanceTo(560);
        Assert.AreEqual(29UL, io.ReadDevice(2060).Value);
        io.WriteDevice(8, new(5));
        scheduler.AdvanceTo(580);
        Assert.AreEqual(0UL, io.ReadDevice(2060).Value); // EOF tail row
        io.WriteDevice(8, new(5)); // next feed detaches (reference fs_control TAIL)
        Assert.AreEqual(0UL, io.ReadDevice(2073).Value & (1UL << 15));
    }

    [TestMethod]
    public void PaperTapePunchFollowsReferenceReadyPrpAndByteContracts()
    {
        var (_, scheduler, io) = Create();
        var output = new List<(int Unit, byte Value)>();
        io.PaperTapePunched += (unit, value) => output.Add((unit, value));
        // reference pl_reset clears PL1/PL2_READY; an unattached punch is not ready and ignores writes.
        Assert.AreEqual(0UL, io.ReadDevice(2114).Value & ((1UL << 11) | (1UL << 10)));
        io.WriteDevice(120, new(0x41));
        Assert.AreEqual(0, output.Count);
        Assert.AreEqual(0U, io.PeripheralInterrupts & (1U << 15));

        io.ConfigurePaperTapePunch(0);
        Assert.AreNotEqual(0UL, io.ReadDevice(2114).Value & (1UL << 11));
        Assert.AreEqual(0UL, io.ReadDevice(2114).Value & (1UL << 10));
        io.PaperPunchTicks = 50;
        io.WriteDevice(120, new(0x141)); // PL80 gets the low 8 bits (0x41, reference BITS(8))
        Assert.AreEqual(1, output.Count);
        Assert.AreEqual((0, (byte)0x41), output[0]);
        Assert.AreEqual(0UL, io.ReadDevice(2114).Value & (1UL << 11));
        Assert.AreEqual(0U, io.PeripheralInterrupts & (1U << 15)); // PRP_PTAPE1_PUNCH cleared
        io.WriteDevice(120, new(0x42)); // still busy: ignored by reference pl_control
        Assert.AreEqual(1, output.Count);
        scheduler.AdvanceTo(49);
        Assert.AreEqual(0UL, io.ReadDevice(2114).Value & (1UL << 11));
        scheduler.AdvanceTo(50);
        Assert.AreNotEqual(0UL, io.ReadDevice(2114).Value & (1UL << 11));
        Assert.AreNotEqual(0U, io.PeripheralInterrupts & (1U << 15));
        io.WriteDevice(120, new(0x42));
        Assert.AreEqual(2, output.Count);
        Assert.AreEqual((0, (byte)0x42), output[1]);

        io.ConfigurePaperTapePunch(1);
        io.WriteDevice(121, new(0x55));
        Assert.AreEqual(3, output.Count);
        Assert.AreEqual((1, (byte)0x55), output[2]);
        io.ConfigurePaperTapePunch(0, attached: false);
        io.WriteDevice(120, new(0x66));
        Assert.AreEqual(3, output.Count);
    }

    [TestMethod]
    public void CardPunchMatchesReferenceReadyPrpPhasesAndOutOfTurnReads()
    {
        var (_, scheduler, io) = Create();
        var cards = new List<(int Unit, PunchCardImage Card)>();
        io.CardPunched += (unit, card) => cards.Add((unit, card));
        Assert.AreEqual(0UL, io.ReadDevice(2114).Value & ((1UL << 15) | (1UL << 14)));
        for (uint port = 2160; port <= 2167; port++)
            Assert.AreEqual(0xFFFFFUL, io.ReadDevice(port).Value);
        io.WriteDevice(108, new(1)); // unattached: ignored
        io.WriteDevice(112, new(0xFFFFF));
        scheduler.AdvanceTo(1000);
        Assert.AreEqual(0, cards.Count);
        Assert.AreEqual(0U, io.PeripheralInterrupts);

        io.ConfigureCardPunch(0);
        ulong ready2 = io.ReadDevice(2114).Value;
        Assert.AreNotEqual(0UL, ready2 & (1UL << 15)); // PI1_READY
        Assert.AreNotEqual(0UL, ready2 & (1UL << 14)); // PI1_START
        Assert.AreEqual(0UL, ready2 & ((1UL << 13) | (1UL << 12)));
        io.CardPunchTicks = 300;
        // Out-of-turn write/read while PI_IDLE is ignored / 0xFFFFF.
        io.WriteDevice(112, new(0xFFFFE));
        Assert.AreEqual(0xFFFFFUL, io.ReadDevice(2160).Value);

        io.WriteDevice(108, new(1)); // start without culling
        scheduler.AdvanceTo(1000 + 300); // STRIKE line 0
        Assert.AreNotEqual(0U, io.PeripheralInterrupts & (1U << 17)); // PRP_PCARD1_PUNCH
        Assert.AreEqual(0U, io.PeripheralInterrupts & (1U << 19)); // PRP_PCARD1_CHECK
        io.WriteDevice(112, new(0xABCDE)); // port 0160 -> position 3, line 0
        io.WriteDevice(113, new(0x12345));
        io.WriteDevice(114, new(0x6789A));
        io.WriteDevice(115, new(0xFFFFF));
        scheduler.AdvanceTo(1000 + 300 + 100); // MOVE
        Assert.AreEqual(0U, io.PeripheralInterrupts & (1U << 17));
        scheduler.AdvanceTo(1000 + 300 + 100 + 200); // CHECK line 0
        Assert.AreNotEqual(0U, io.PeripheralInterrupts & (1U << 19));
        // pi_read returns the previous FIFO slot (cur+2)%3 in reference, not the current card.
        Assert.AreEqual(0xFFFFFUL, io.ReadDevice(2160).Value);
        io.WriteDevice(112, new(0x11111)); // out-of-turn write during CHECK is ignored

        // Stop at the last state discards nothing but returns to idle and re-enables start.
        io.WriteDevice(108, new(0)); // stop
        scheduler.AdvanceTo(10_000);
        Assert.AreEqual(0, cards.Count); // stopped before PI_LAST, so no output
        Assert.AreNotEqual(0UL, io.ReadDevice(2114).Value & (1UL << 14));

        // Complete one full 12-line card: 36 phases; it enters PAUSE after PI_LAST.
        io.WriteDevice(108, new(1));
        ulong start = 10_000;
        // Drive exact reference delays: STRIKE schedules ticks/3=100, MOVE 2*ticks/3=200,
        // CHECK ticks=300. IDLE->STRIKE takes the full rate (300).
        ulong t = start + 300; // STRIKE0
        for (int state = 0; state < 35; state++) // states 0..34 -> states 1..35
        {
            int nextDelay = (state % 3) switch { 0 => 100, 1 => 200, _ => 300 };
            t += (ulong)nextDelay;
            scheduler.AdvanceTo(t);
        }
        Assert.AreEqual(0, cards.Count);
        t += 300; // state 35 (PI_LAST) schedules rate=300 -> PI_PAUSE emits card
        scheduler.AdvanceTo(t);
        Assert.AreEqual(1, cards.Count);
        Assert.AreEqual(0, cards[0].Unit);
        Assert.AreNotEqual(0UL, io.ReadDevice(2114).Value & (1UL << 14)); // start re-enabled at PI_PAUSE
    }

    [TestMethod]
    public void EsPrinterAutoPrintsAt128CharactersAndResetsCleanly()
    {
        var (_, scheduler, io) = Create();
        io.ConfigurePrinter(0, es: true);
        io.EsPrinterTicks = 20;
        var output = new List<string>();
        io.EsPrinterOutput += (unit, text) => output.Add(text);
        io.WriteDevice(56, new(0x400 | 1));
        io.WriteDevice(56, new(0x200));
        for (int i = 0; i < 128; i++) io.WriteDevice(56, new(0x800 | 0xC1)); // ДКОИ А
        Assert.AreEqual(1, output.Count);
        Assert.AreEqual(new string('А', 128), output[0]);
        Assert.AreEqual(0UL, io.ReadDevice(2104).Value); // acknowledged, line printed, completion pending
        scheduler.AdvanceTo(19);
        Assert.AreEqual(0UL, io.ReadDevice(2104).Value);
        scheduler.AdvanceTo(20);
        Assert.AreEqual(0x40CUL, io.ReadDevice(2104).Value);
        Assert.AreEqual(8UL, io.ReadDevice(2071).Value);
        io.WriteDevice(56, new(0x1000)); // reset clears state and ДРП
        Assert.AreEqual(0UL, io.ReadDevice(2104).Value);
        Assert.AreEqual(0UL, io.ReadDevice(2071).Value);

        // Disconnected ES printer returns NOT_READY and ignores ES commands.
        io.ConfigurePrinter(1, connected: false, es: true);
        Assert.AreEqual(0x200UL, io.ReadDevice(2105).Value);
        io.WriteDevice(57, new(0x400 | 1));
        Assert.AreEqual(0x200UL, io.ReadDevice(2105).Value);
    }

    [TestMethod]
    public void PlotterRegisterMoveStatusAndMaskMatchReference()
    {
        var (_, scheduler, io) = Create();
        var output = new List<(bool Move, ulong Value)>();
        io.PlotterOutput += (move, value) => output.Add((move, value));
        Assert.AreEqual(1UL << 19, io.ReadDevice(2155).Value); // absent -> E20 set
        io.WriteDevice(106, new(0x123456789ABC));
        io.WriteRegister(29, new(0x123456789ABC)); // absent plotter output no-op
        Assert.AreEqual(0, output.Count);
        Assert.AreEqual(0U, io.PeripheralInterrupts & (1U << 7));

        io.ConfigurePlotter();
        Assert.AreEqual(0UL, io.ReadDevice(2155).Value);
        Assert.AreNotEqual(0U, io.PeripheralInterrupts & (1U << 7)); // PRP_PLOTTER ready
        io.PlotterTicks = 100;
        io.WriteRegister(29, new(0x123456789ABDUL));
        Assert.AreEqual(1, output.Count);
        Assert.AreEqual((false, 0x123456789ABDUL), output[0]);
        Assert.AreEqual(0U, io.PeripheralInterrupts & (1U << 7)); // busy
        io.WriteDevice(106, new(0x777)); // direct move does not alter PRP/timer
        Assert.AreEqual(2, output.Count);
        Assert.AreEqual((true, 0x777UL), output[1]);
        scheduler.AdvanceTo(99);
        Assert.AreEqual(0U, io.PeripheralInterrupts & (1U << 7));
        scheduler.AdvanceTo(100);
        Assert.AreNotEqual(0U, io.PeripheralInterrupts & (1U << 7));
        // 033 030 clears PRP, then 033 034 newly opening the plotter mask bit calls clc_unmasked.
        io.WriteDevice(24, Word48.Zero);
        Assert.AreEqual(0U, io.PeripheralInterrupts & (1U << 7));
        io.WriteDevice(28, new(0x80));
        Assert.AreNotEqual(0U, io.PeripheralInterrupts & (1U << 7));
        io.ConfigurePlotter(false);
        Assert.AreEqual(1UL << 19, io.ReadDevice(2155).Value);
        Assert.AreEqual(0U, io.PeripheralInterrupts & (1U << 7));
    }

    [TestMethod]
    public void OsaRegisterModelMatchesReferenceEnabledAndDisabledContracts()
    {
        var (_, _, io) = Create();
        // Disabled by default: all reads 0, all writes ignored without faults.
        Assert.IsFalse(io.OsaEnabled);
        io.WriteDevice(128 + 17, new(0x1234));
        Assert.AreEqual(0UL, io.OsaCount);
        Assert.AreEqual(0UL, io.ReadDevice(2176 + 24).Value);
        Assert.AreEqual(0UL, io.ReadDevice(2176 + 3).Value);
        io.WriteDevice(128 + 3, new(0x55)); // ignored while disabled

        io.ConfigureOsa(true);
        Assert.IsTrue(io.OsaEnabled);
        io.WriteDevice(128 + 1, new(0xABCDEF012345));
        io.WriteDevice(128 + 17, new(0x55));
        io.WriteDevice(128 + 26, new(0x123));
        io.WriteDevice(128 + 27, new(0x456));
        io.WriteDevice(128 + 28, new(0x77));
        Assert.AreEqual(0xABCDEF012345UL, io.OsaDescriptor);
        Assert.AreEqual(0x55UL, io.OsaCount);
        Assert.AreEqual(0x123UL, io.OsaControl(0));
        Assert.AreEqual(0x456UL, io.OsaControl(1));
        Assert.AreEqual(0x77U, io.OsaMask);
        io.SetOsaRequest(0xAA);
        io.WriteDevice(128 + 24, new(0x0F));
        Assert.AreEqual(0x0AU, io.OsaRequest);
        Assert.AreEqual(0x0AUL, io.ReadDevice(2176 + 24).Value);
        Assert.AreEqual(0x0FUL, io.OsaLastWrite(24));
        io.WriteDevice(128 + 0, Word48.Zero);
        Assert.AreEqual(0U, io.OsaRequest);
        var readFault = Assert.ThrowsExactly<ProcessorException>(() => io.ReadDevice(2176 + 3));
        StringAssert.Contains(readFault.Message, "Unimplemented");
        var writeFault = Assert.ThrowsExactly<ProcessorException>(() => io.WriteDevice(128 + 3, Word48.Zero));
        StringAssert.Contains(writeFault.Message, "Unimplemented");
        io.ConfigureOsa(false);
        Assert.AreEqual(0UL, io.ReadDevice(2176 + 24).Value);
        io.WriteDevice(128 + 3, Word48.Zero); // disabled again: no fault
    }

    [TestMethod]
    public void MagneticTapeRegistersMatchReferenceAbsentControllerSemantics()
    {
        var (_, _, io) = Create();
        for (uint port = 2115; port <= 2118; port++)
            Assert.AreEqual(0xFF00UL, io.ReadDevice(port).Value);
        Assert.AreEqual(Word48.Zero, io.ReadDevice(2125)); // 04115 es_status
        Assert.AreEqual(Word48.Zero, io.ReadDevice(2127)); // 04117 es_errors
        Assert.AreEqual(Word48.Zero, io.ReadDevice(2058)); // 04012 es_count
        io.WriteDevice(5, new(0x80)); // mg_io controller 2, no fault
        io.WriteDevice(6, new(0x80)); // mg_io controller 3, no fault
        Assert.AreEqual(0UL, io.ReadDevice(2077).Value);

        io.WriteDevice(64, new(1)); // 0100: MG controller 0 unit 0 move, absent -> mg_fail bit 2
        Assert.AreEqual(4UL, io.ReadDevice(2077).Value); // ctlr != 3 -> mask_fail 4
        io.WriteDevice(64, new(0x800000)); // MG_CLEARINTR alone: clears GRP done, no new fail
        Assert.AreEqual(4UL, io.ReadDevice(2077).Value);
        io.WriteDevice(6, new(0x80)); // mg_io for controller 3 clears its own fail mask only
        Assert.AreEqual(4UL, io.ReadDevice(2077).Value);

        // MG6 (controller 3, unit 24 = port 88) latches mask_fail 2; mg_io(3) clears it.
        io.WriteDevice(88, new(1));
        Assert.AreEqual(6UL, io.ReadDevice(2077).Value);
        io.WriteDevice(6, new(0x80));
        Assert.AreEqual(4UL, io.ReadDevice(2077).Value);

        // GRP_CHAN3_DONE (bit 35) is cleared by an MG_CLEARINTR write to controller 0.
        io.RaiseInterrupts(1UL << 35);
        io.WriteDevice(64, new(0x800000));
        Assert.AreEqual(0UL, io.ExternalInterrupts & (1UL << 35));

        // ES-5017 personality: selection and unattached motion latch failure.
        io.ConfigureMgEs(true);
        io.WriteDevice(72, new(1U << 8)); // unit 8 = controller 1 unit 0, rewind
        Assert.AreEqual(0, io.MgSelectedUnit);
        Assert.AreEqual(4UL, io.ReadDevice(2077).Value); // ctlr1 mask_fail 4 shares the same bit
        Assert.AreEqual(Word48.Zero, io.ReadDevice(2125));
        io.WriteDevice(72, new(1U << 12)); // ES_STOP alone returns without latching failure
        io.ConfigureMgEs(false);
        io.WriteDevice(97, new(2)); // 0141 mg_format updates controller 3 mode, no fault
    }

    [TestMethod]
    public void DksRegisterModelStatusChannelMemoryAndDoorbellMatchReference()
    {
        var (_, scheduler, io) = Create();
        Assert.IsFalse(io.DksEnabled);
        Assert.AreEqual(0, io.DksRead(0));
        io.DksWrite(1, 0x1234); // disabled still writes RAM channel 0
        Assert.AreEqual(0x1234, io.DksRead(1));
        io.DksWrite(0, 1); // select channel 1
        Assert.AreEqual(1U, io.DksCurrentChannel);
        Assert.AreEqual(0, io.DksRead(1));
        io.DksWrite(0x100, 0xABCD);
        Assert.AreEqual(0xABCD, io.DksRead(0x100));
        Assert.AreEqual(0, io.DksRead(2)); // fixed zero register

        io.ConfigureDks(true);
        Assert.AreEqual(0x1000, io.DksRead(0)); // DKS_STATUS 0400 << 2
        Assert.AreEqual(0, io.DksRead(0x100)); // reset cleared RAM
        io.DksWrite(0, 2); // DKS_CHAN
        Assert.AreEqual(0x1000, io.DksRead(0));
        io.DksWrite(0x7FFF, 0x100); // doorbell ring schedules a 20-tick event
        scheduler.AdvanceTo(20);
        Assert.AreEqual(0x100, io.DksRead(0x7FFF));
        io.ConfigureDks(false);
        Assert.AreEqual(0, io.DksRead(0));
        Assert.AreEqual(0, io.DksRead(0x7FFF));
    }

    [TestMethod]
    public void Opcode032UsesDksWhenExt32Disabled()
    {
        var machine = new MachineCore(ProcessorProfile.Supervisor);
        var io = machine.SupervisorIo!;
        Assert.IsTrue(io.Ext32Enabled);
        io.ConfigureExt32(false);
        io.ConfigureDks(true);
        // Short-format EXT (032 octal): bit 18 is the 070000 address extension and
        // selects dks_write in reference; without it the instruction performs dks_read.
        uint writeHalf = (1u << 18) | ((uint)Opcode.Ext << 12);
        uint readHalf = (uint)Opcode.Ext << 12;
        ulong word = ((ulong)writeHalf << 24) | readHalf;
        machine.Memory.Write(1024, new(word));
        machine.Cpu.StartAt(1024);
        machine.Cpu.SetA(2); // write channel cell 0 -> select DKS channel 2
        Assert.IsFalse(machine.Step());
        Assert.AreEqual(2U, io.DksCurrentChannel);
        machine.Cpu.SetA(0);
        Assert.IsFalse(machine.Step());
        Assert.AreEqual((ulong)io.DksRead(0) << 24, machine.Cpu.A.Value);
        Assert.AreEqual(0x1000UL << 24, machine.Cpu.A.Value);
    }

    [TestMethod]
    public void SerialClockUsesReference300HzModelCadenceAndInputEnablesMask()
    {
        ulong serialPeriod = NativeOsBootSession.DefaultSerialPeriodTicks;
        Assert.AreEqual(26_664UL, serialPeriod);
        var (_, scheduler, io) = Create();
        io.ConfigureSerialTerminal(1);
        io.WriteRegister(30, Word48.Zero);
        io.ReceiveSerial(1, new byte[] { 65 });
        io.StartSerialClock(serialPeriod);
        scheduler.AdvanceTo(26_663);
        Assert.AreEqual(0UL, io.ExternalInterrupts & SupervisorIoController.SerialInterrupt);
        Assert.AreEqual(0UL, io.ExternalInterruptMask);
        scheduler.AdvanceTo(26_664);
        // reference vt_clk sets GRP |= MGRP & GRP_SERIAL and vt_receive sets MGRP |= GRP_SERIAL.
        Assert.AreEqual(SupervisorIoController.SerialInterrupt, io.ExternalInterruptMask);
        Assert.AreNotEqual(0UL, io.ExternalInterrupts & SupervisorIoController.SerialInterrupt);
        Assert.AreNotEqual(0UL, io.ExternalInterrupts & SupervisorIoController.SerialInputStart);
        io.StopSerialClock();
    }
}
