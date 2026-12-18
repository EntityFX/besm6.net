using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Runtime.Devices;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Runtime.Timing;

namespace Besm6.Tests;

[TestClass]
public sealed class MachineDeviceConfigurationTests
{
    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public void StartupClocksUseTheirSelectedCalendarAndPanelsAreSeparateFromPhysicalStorage(bool hardware)
    {
        var job = Job(hardware);
        job.MemoryWords.Add(new() { Address = 2, Panel = true, Raw50 = MemoryWord50.Form(new(123), true, true).RawValue });
        job.MemoryWords.Add(new() { Address = 2, Raw50 = MemoryWord50.Form(new(456), true, true).RawValue });
        job.Devices = new() { StartTimer = true, IncludeSlowClock = true, StartSerialClock = true,
            TimerPeriodTicks = 10UL, SerialPeriodTicks = 5UL,
            ScratchDrums = new() { 0, 1 }, SerialTerminals = new() { 1 }, Printers = new() { 0 } };
        var machine = job.CreateMachine();
        Assert.AreEqual(123UL, machine.MappedMemory!.GetPanel(2).Data.Value);
        Assert.AreEqual(456UL, machine.MappedMemory.PhysicalMemory.ReadRaw(2).Data.Value);
        Assert.AreEqual(hardware, machine.SupervisorIo!.UsesHardwareTiming);
        var before = machine.MappedMemory.GetPanel(2);
        machine.ResetCpu();
        Assert.AreEqual(before, machine.MappedMemory.GetPanel(2));
        Assert.AreEqual(hardware ? MachineExecutionModel.Hardware : MachineExecutionModel.Functional, machine.ExecutionModel);
        Assert.ThrowsExactly<InvalidOperationException>(() => machine.UseFunctionalExecution());
        machine.SupervisorIo.StopTimer(); machine.SupervisorIo.StopSerialClock();
        machine.UseFunctionalExecution();
        Assert.IsFalse(machine.SupervisorIo.UsesHardwareTiming);
    }

    [TestMethod]
    public void RelativeAttachmentsAreVerifiedAndImagesRemainLocalMemoryCopies()
    {
        string directory = TestWorkspace.NewDirectory("besm6-job");
        Directory.CreateDirectory(directory);
        try
        {
            byte[] bytes = new byte[SupervisorIoController.ZoneWords * 8];
            for (int i = 0; i < SupervisorIoController.ZoneWords; i++)
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * 8, 8), 2UL << 48);
            File.WriteAllBytes(Path.Combine(directory, "numeric.bin"), bytes);
            File.WriteAllText(Path.Combine(directory, "input.txt"), "*NAME TEST\n*END FILE\n");
            var job = Job(false);
            job.Devices = new()
            {
                DiskImages = new() { new() { Unit = 0, File = "numeric.bin", Sha256 = Convert.ToHexString(SHA256.HashData(bytes)), ReadOnly = false } },
                PaperTapes = new() { new() { Reader = 0, File = "input.txt", Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, "input.txt")))) } }
            };
            string path = Path.Combine(directory, "job.json");
            File.WriteAllText(path, JsonSerializer.Serialize(job));
            var loaded = MachineJobConfiguration.Load(path);
            var first = loaded.CreateMachine(); var second = loaded.CreateMachine();
            Assert.AreEqual(SupervisorIoController.ZoneWords, first.SupervisorIo!.SnapshotDisk(0).Length);
            CollectionAssert.AreEqual(first.SupervisorIo.SnapshotDisk(0), second.SupervisorIo!.SnapshotDisk(0));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Path.Combine(directory, "numeric.bin")));
            loaded.Devices!.DiskImages[0].Sha256 = new string('0', 64);
            Assert.ThrowsExactly<ArgumentException>(() => loaded.CreateMachine());
        }
        finally { Directory.Delete(directory, true); }
    }

    [TestMethod]
    public void InvalidUnitsClocksDuplicatesAndPanelAddressesFailBeforeExecution()
    {
        foreach (var devices in new MachineDeviceConfiguration[]
        {
            new() { ScratchDrums = new() { 0, 0 } }, new() { Printers = new() { 2 } },
            new() { EsPrinters = new() { 2 } }, new() { EsPrinters = new() { 0, 0 } },
            new() { CardPunches = new() { 2 } }, new() { CardPunches = new() { 0, 0 } },
            new() { PaperTapePunches = new() { 2 } }, new() { PaperTapePunches = new() { 1, 1 } },
            new() { Consoles = new() { 2 } }, new() { Consoles = new() { 0, 0 } },
            new() { ConsoleTerminal = "bogus" },
            new() { SerialTerminals = new() { 0 } }, new() { ScratchDisks = new() { new() { Unit = 16 } } },
            new() { ScratchDisks = new() { new() { Unit = 0 }, new() { Unit = 0 } } },
            new() { StartTimer = true }, new() { StartSerialClock = true }
        })
        {
            var job = Job(false); job.Devices = devices;
            Assert.ThrowsExactly<ArgumentException>(() => job.CreateMachine());
        }
        var panel = Job(false); panel.MemoryWords.Add(new() { Address = 8, Panel = true });
        Assert.ThrowsExactly<ArgumentException>(() => panel.CreateMachine());
    }

    [TestMethod]
    public void ConsoleTerminalAndEsPrinterSelectionsAreConfigDriven()
    {
        var job = Job(false);
        job.Devices = new()
        {
            Printers = new() { 0 }, EsPrinters = new() { 1 },
            ConsoleTerminal = "consul", ConsoleAuthenticBackspace = false
        };
        var machine = job.CreateMachine();
        var io = machine.SupervisorIo!;
        Assert.AreEqual(ConsoleTerminalMode.Consul, io.ConsoleTerminal(0));
        Assert.IsFalse(io.ConsoleAuthenticBackspace(0));
        Assert.AreEqual(0x200UL, io.ReadDevice(2104).Value); // printer 0 stays АЦПУ-128
        Assert.AreEqual(0UL, io.ReadDevice(2105).Value);     // printer 1 is АЦПУ ЕС, idle
        Assert.AreEqual(0UL, io.ReadDevice(2073).Value & (3UL << 18)); // both attached

        var defaultJob = Job(false);
        defaultJob.Devices = new() { Printers = new() { 0 } };
        var reference = defaultJob.CreateMachine().SupervisorIo!;
        Assert.AreEqual(ConsoleTerminalMode.Vidi, reference.ConsoleTerminal(0));
        Assert.IsTrue(reference.ConsoleAuthenticBackspace(0));
        Assert.AreEqual(0x200UL, reference.ReadDevice(2104).Value); // regular default
    }

    [TestMethod]
    public void OneJobSelectsIndependentClockRatesThroughEitherOwner()
    {
        var job = Job(true);
        job.Devices = new() { StartTimer = true, StartSerialClock = true,
            TimerPeriodTicks = 10, SerialPeriodTicks = 5 };
        var functional = job.CreateMachine(MachineExecutionModel.Functional);
        var hardware = job.CreateMachine(MachineExecutionModel.Hardware);
        Assert.AreEqual(5UL, ((EventScheduler)functional.Scheduler).NextEventTick!.Value);
        Assert.AreEqual(30UL, hardware.HardwareTimeline.NextEventTime!.Value.Nanoseconds);
        functional.Scheduler.AdvanceTo(10);
        Assert.AreNotEqual(0UL, functional.SupervisorIo!.ExternalInterrupts & SupervisorIoController.TimerInterrupt);
        hardware.HardwareTimeline.AdvanceTo(new(500));
        Assert.AreNotEqual(0UL, hardware.SupervisorIo!.ExternalInterrupts & SupervisorIoController.TimerInterrupt);
        Assert.AreEqual(0UL, hardware.Clock.Tick);
        Assert.AreEqual(0UL, functional.HardwareTimeline.Now.Nanoseconds);
    }

    [TestMethod]
    public void AdmittedDevicePlanIsIndependentOfMutableDto()
    {
        var devices = new MachineDeviceConfiguration { StartTimer = true, TimerPeriodTicks = 10 };
        var admit = devices.Prepare(Directory.GetCurrentDirectory(), MachineExecutionModel.Functional);
        devices.StartTimer = false; devices.TimerPeriodTicks = 0;
        var machine = Job(false).CreateMachine(); admit(machine.SupervisorIo!);
        machine.Scheduler.AdvanceTo(10);
        Assert.AreNotEqual(0UL, machine.SupervisorIo!.ExternalInterrupts & SupervisorIoController.TimerInterrupt);
    }

    [TestMethod]
    public void PeripheralSelectionsAttachPunchesPlotterAndConsoles()
    {
        var job = Job(false);
        job.Devices = new()
        {
            Printers = new() { 0 }, EsPrinters = new() { 1 },
            CardPunches = new() { 0 }, PaperTapePunches = new() { 1 },
            Plotter = true, Consoles = new() { 0, 1 }, SerialTerminals = new() { 1, 2 }
        };
        var io = job.CreateMachine().SupervisorIo!;
        Assert.IsTrue(io.PlotterAttached);
        Assert.AreEqual(0UL, io.ReadDevice(2155).Value); // attached plotter clears E20
        ulong ready = io.ReadDevice(2114).Value;
        Assert.AreNotEqual(0UL, ready & (1UL << 15)); // PI1_READY
        Assert.AreNotEqual(0UL, ready & (1UL << 10)); // PL2_READY
        Assert.AreNotEqual(0x200UL, io.ReadDevice(2105).Value); // ES printer 1 attached
        io.ReceiveConsole(0, (byte)'A');
        io.ReceiveConsole(1, (byte)'B');
        io.ReceiveSerial(2, new byte[] { 65 });
        Assert.ThrowsExactly<InvalidOperationException>(() => io.ReceiveSerial(3, new byte[] { 65 }));
    }

    [TestMethod]
    public void ConfigurePeripheralsAppliesOptionsWithoutAttachingMediaOrClocks()
    {
        var io = Job(false).CreateMachine().SupervisorIo!;
        var devices = new MachineDeviceConfiguration
        {
            CardPunches = new() { 1 }, PaperTapePunches = new() { 0 }, Plotter = true,
            Consoles = new() { 1 }, SerialTerminals = new() { 3 },
            StartTimer = true, TimerPeriodTicks = 10
        };
        devices.ConfigurePeripherals(io, MachineExecutionModel.Functional, includeClocks: false);
        Assert.IsTrue(io.PlotterAttached);
        ulong ready = io.ReadDevice(2114).Value;
        Assert.AreNotEqual(0UL, ready & (1UL << 13)); // PI2_READY
        Assert.AreNotEqual(0UL, ready & (1UL << 11)); // PL1_READY
        io.ReceiveConsole(1, (byte)'A');
        io.ReceiveSerial(3, new byte[] { 65 });
        Assert.ThrowsExactly<InvalidOperationException>(() => io.ReceiveConsole(0, (byte)'A'));
        Assert.ThrowsExactly<InvalidOperationException>(() => io.ReceiveSerial(4, new byte[] { 65 }));
    }

    private static MachineJobConfiguration Job(bool hardware) => new()
    {
        ExecutionModel = hardware ? "hardware" : "functional",
        MemoryWords = new() { new() { Address = 8, Raw50 = MemoryWord50.Form(new(Assembler.Legacy.Assembler.Asm("stop, stop")), false, false).RawValue } },
        Timing = new()
        {
            BankCycleNs = 2000, ReadLatencyNs = 900, WriteVisibilityNs = 1500,
            BufferHitNs = 100, ArithmeticCycleNs = 100, ControlDurationsNs = new() { ["Stop"] = 300 },
            Devices = new() { ExchangeReadyNs = 20000, ConsoleReplyNs = 700, PaperFeedNs = 900,
                PrinterCharacterNs = 100, PrinterZeroNs = 50, TimerPeriodNs = 500, SerialPeriodNs = 30 }
        }
    };

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public void HardwareIoDecoratorMustIdentifyTheActualSharedBus(bool foreign)
    {
        var job = Job(true);
        job.MemoryWords[0].Raw50 = MemoryWord50.Form(new(Assembler.Legacy.Assembler.Asm("ext 4003, stop")), false, false).RawValue;
        job.Timing!.ControlDurationsNs["Ext"] = 300;
        var machine = job.CreateMachine();
        var controller = foreign ? Job(false).CreateMachine().SupervisorIo! : machine.SupervisorIo!;
        var decorator = new Decorator(controller); machine.Cpu.Supervisor!.Io = decorator;
        if (foreign) Assert.ThrowsExactly<InvalidOperationException>(() => machine.RunInstructions(10));
        else
        {
            Assert.IsTrue(machine.RunInstructions(10).Outcome.Stopped);
            Assert.AreEqual(1, decorator.Calls);
            Assert.AreEqual(0UL, machine.Clock.Tick);
        }
    }

    private sealed class Decorator(SupervisorIoController inner) : IHardwareSupervisorIo
    {
        public SupervisorIoController HardwareController => inner;
        public int Calls { get; private set; }
        public ulong PendingExternalInterrupts => inner.PendingExternalInterrupts;
        public bool PendingPeripheralInterrupt => inner.PendingPeripheralInterrupt;
        public void LatchPeripheralInterrupt() => inner.LatchPeripheralInterrupt();
        public Word48 ReadRegister(uint register) { Calls++; return inner.ReadRegister(register); }
        public void WriteRegister(uint register, Word48 value) { Calls++; inner.WriteRegister(register, value); }
        public Word48 ReadDevice(uint port) { Calls++; return inner.ReadDevice(port); }
        public void WriteDevice(uint port, Word48 value) { Calls++; inner.WriteDevice(port, value); }
    }
}
