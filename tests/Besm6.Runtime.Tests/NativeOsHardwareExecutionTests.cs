using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Processor.Memory;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Runtime.Timing;
using Besm6.Runtime.Timing.Calendar;
using Besm6.Runtime.Timing.Memory;

namespace Besm6.Runtime.Tests;

[TestClass]
public sealed class NativeOsHardwareExecutionTests
{
    private static MachineJobConfiguration NativeJob(string execution = "functional") => new()
    {
        ExecutionModel = execution,
        NativeOs = "dubna",
        Drum25 = true,
        MemoryConfiguration = "dubna128k",
        EntryAddress = 512,
        ControlFlags = 1027
    };

    [TestMethod]
    public void FunctionalRemainsTheDefaultNativeOsExecutionModel()
    {
        var session = NativeOsBootSession.Create(NativeJob());
        Assert.AreEqual(MachineExecutionModel.Functional, session.Machine.ExecutionModel);
        Assert.IsFalse(session.Machine.SupervisorIo!.UsesHardwareTiming);
        session.Boot.PowerOn();
        var result = session.Boot.ClearPageZero();
        Assert.IsTrue(result.Stopped, result.ToString());
        Assert.IsTrue(session.Machine.Clock.Tick > 0);
        Assert.AreEqual(0UL, session.Machine.HardwareTimeline.Now.Nanoseconds);
    }

    [TestMethod]
    public void HardwareOptionSelectsHardwareModelWithDubnaTiming()
    {
        var session = NativeOsBootSession.Create(NativeJob(), new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Hardware,
            PrinterUnits = 2,
            Speed = ExecutionSpeed.Max
        });
        Assert.AreEqual(MachineExecutionModel.Hardware, session.Machine.ExecutionModel);
        Assert.IsTrue(session.Machine.SupervisorIo!.UsesHardwareTiming);
        Assert.AreEqual(MemoryConfiguration.Dubna128K, session.Machine.MappedMemory!.PhysicalMemory.Configuration);
        session.Boot.PowerOn();
        var result = session.Boot.ClearPageZero();
        Assert.IsTrue(result.Stopped, result.ToString());
        Assert.IsTrue(result.Instructions > 0);
        Assert.IsTrue(session.Machine.HardwareTimeline.Now.Nanoseconds > 0);
        Assert.AreEqual(0UL, session.Machine.Clock.Tick);
    }

    [TestMethod]
    public void NativeCardJobQueueRunsSequentiallyOnOneBoot()
    {
        string configPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "examples", "machines", "native-dubna-card.json"));
        string deckPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "examples", "decks", "hello.dub"));
        if (!File.Exists(configPath) || !File.Exists(deckPath)) Assert.Inconclusive("Native OS example media are unavailable.");
        var configuration = MachineJobConfiguration.Load(configPath);
        foreach (var media in configuration.Devices?.Media ?? [])
        {
            if (string.IsNullOrWhiteSpace(media.File)) continue;
            if (!File.Exists(Path.GetFullPath(media.File, configuration.AssetDirectory)))
                Assert.Inconclusive("Native OS media are unavailable: " + media.File);
        }
        configuration.Jobs.Add(new MachineNativeJob
        {
            Kind = "card", File = deckPath, Name = "second-hello"
        });
        var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Functional,
            Speed = ExecutionSpeed.Max,
            InstructionBudget = 100_000_000,
            ChunkInstructions = 100_000,
            PrinterUnits = 1
        });
        session.Prepare();
        var result = session.RunOperator();

        Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
        Assert.IsTrue(session.PlannerReached, session.ConsoleText);
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.IsTrue(session.CardJobCompleted);
        Assert.AreEqual(2, session.Jobs.Count);
        Assert.IsTrue(session.Jobs.All(job => job.Started && job.Completed && !job.Failed));
        Assert.AreEqual("card-deck-hello", session.Jobs[0].Name);
        Assert.AreEqual("second-hello", session.Jobs[1].Name);
        Assert.IsTrue(session.Jobs[1].StartInstruction >= session.Jobs[0].EndInstruction);
        Assert.IsTrue(session.Jobs[1].PrinterLineStart >= session.Jobs[0].PrinterLineEnd);
        Assert.IsTrue(session.PrinterLines.Count(line => line.Contains("HELLO FROM OS DUBNA")) >= 4);
        Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(session.ConsoleText, "ПЛАНИРОВЩИК").Count);
        Assert.IsTrue(session.Instructions < 40_000_000, session.Instructions.ToString());
    }

    [TestMethod]
    public void NativeCardSessionAcceptsLiveJobsAfterPlanner()
    {
        string configPath = Path.Combine(RepositoryPaths.Root, "examples", "machines", "native-dubna-media.json");
        string deckPath = Path.Combine(RepositoryPaths.Root, "examples", "decks", "hello.dub");
        if (!File.Exists(configPath) || !File.Exists(deckPath))
            Assert.Inconclusive("Native OS example media are unavailable.");
        var configuration = MachineJobConfiguration.Load(configPath);
        var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Functional,
            Speed = ExecutionSpeed.Max,
            InstructionBudget = 100_000_000,
            ChunkInstructions = 100_000,
            PrinterUnits = 1
        });
        session.Prepare();
        var booted = session.RunOperator();
        Assert.IsNull(booted.ErrorMessage, booted.ErrorMessage);
        Assert.IsTrue(session.PlannerReached, session.ConsoleText);
        Assert.IsTrue(session.IsLive);
        Assert.AreEqual(0, session.Jobs.Count);
        string deck = File.ReadAllText(deckPath);

        session.EnqueueJob(new NativeOsJobInput("card", deck, 0, "live-one.dub"));
        var first = session.RunOperator();
        Assert.IsNull(first.ErrorMessage, first.ErrorMessage);
        Assert.IsTrue(session.AllJobsCompleted);
        Assert.IsTrue(session.CardJobCompleted);
        Assert.AreEqual(1, session.Jobs.Count);
        Assert.IsTrue(session.PrinterLines.Any(line => line.Contains("HELLO FROM OS DUBNA")));

        session.EnqueueJob(new NativeOsJobInput("card", deck, 0, "live-two.dub"));
        var second = session.RunOperator();
        Assert.IsNull(second.ErrorMessage, second.ErrorMessage);
        Assert.IsTrue(session.AllJobsCompleted);
        Assert.AreEqual(2, session.Jobs.Count);
        Assert.AreEqual("live-two.dub", session.Jobs[1].Name);
        Assert.IsTrue(session.PrinterLines.Count(line => line.Contains("HELLO FROM OS DUBNA")) >= 4);
        Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(session.ConsoleText, "ПЛАНИРОВЩИК").Count);
        Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(session.ConsoleText, "W23").Count);
    }

    [TestMethod]
    public void NativeOsHardwareSessionHonorsConfiguredProfilesAndOptionOverride()
    {
        var job = NativeJob("hardware");
        job.HardwareClockProfile = "toii100";
        job.NativeOsDeviceProfile = "historical";
        var session = NativeOsBootSession.Create(job, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Hardware,
            Speed = ExecutionSpeed.Max,
            PrinterUnits = 0
        });
        Assert.AreEqual(HardwareClockBasis.ToIi100, session.ClockBasis);
        Assert.AreEqual(NativeOsDeviceTimingPreset.Historical, session.DeviceTimingPreset);

        var overridden = NativeOsBootSession.Create(job, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Hardware,
            Speed = ExecutionSpeed.Max,
            PrinterUnits = 0,
            ClockBasis = HardwareClockBasis.Book110,
            DeviceTimingPreset = NativeOsDeviceTimingPreset.Transcript
        });
        Assert.AreEqual(HardwareClockBasis.Book110, overridden.ClockBasis);
        Assert.AreEqual(NativeOsDeviceTimingPreset.Transcript, overridden.DeviceTimingPreset);

        job.HardwareClockProfile = "unknown";
        Assert.ThrowsExactly<ArgumentException>(() => NativeOsBootSession.Create(job, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Hardware, Speed = ExecutionSpeed.Max, PrinterUnits = 0
        }));
    }

    [TestMethod]
    public void DubnaHardwareDefaultsSelectRealTimingAndLogicalBanking()
    {
        var job = HardwareSupervisorDefaults.CreateNativeDubnaOs(ExecutionSpeed.Max, 1_000);
        Assert.AreEqual("hardware", job.ExecutionModel);
        Assert.AreEqual("dubna128k", job.MemoryConfiguration);
        Assert.AreEqual("logicalLowThreeBits", job.Timing!.Banking);
        Assert.AreEqual(330UL, job.Timing.BufferHitNs);
        var devices = job.Timing.Devices!;
        Assert.AreEqual(20_000UL, devices.ExchangeReadyNs);
        Assert.AreEqual(12_400_000UL, devices.TimerPeriodNs);
        Assert.AreEqual(2_500_000UL, devices.PaperFeedNs);
        Assert.AreEqual(2_500_000UL, devices.CardColumnNs);
        Assert.AreEqual(1_400_000UL, devices.PrinterCharacterNs);
        Assert.AreEqual(1_000_000UL, devices.PrinterZeroNs);
        Assert.AreEqual(100_000_000UL, devices.PrinterSlowStartNs);
        Assert.AreEqual(1_000_000UL, devices.PrinterFastStartNs);
        Assert.AreEqual(20_000UL, devices.ConsoleReplyNs);
        Assert.AreEqual(12_500_000UL, devices.ConsoleTypingNs);
        Assert.AreEqual(3_333_000UL, devices.SerialPeriodNs);
        foreach (string opcode in new[]
                 {
                     nameof(Opcode.APlusX), nameof(Opcode.AMinusX), nameof(Opcode.XMinusA), nameof(Opcode.Amx),
                     nameof(Opcode.Avx), nameof(Opcode.ADivX), nameof(Opcode.AMulX), nameof(Opcode.EPlusX),
                     nameof(Opcode.EMinusX), nameof(Opcode.EPlusN), nameof(Opcode.EMinusN), nameof(Opcode.Aex)
                 })
            Assert.IsTrue(job.Timing.ArithmeticDurationsNs.ContainsKey(opcode), opcode);
        var hardware = job.Timing.Create();
        Assert.IsNotNull(hardware);
        Assert.AreEqual(MramBanking.LogicalLowThreeBits, hardware.Memory.Banking);
    }

    private const uint IdleLoopAddress = 0x100;
    private const ulong FarCalendarEventNs = 5_000_000;

    private static MachineCore CreateHardwareIdleLoopMachine(bool scheduleCalendarEvent)
    {
        var machine = MachineCore.CreateNativeDubna128K();
        var job = HardwareSupervisorDefaults.CreateNativeDubnaOs(ExecutionSpeed.Max, 100);
        machine.UseHardwareExecution(job.Timing!.Create());
        machine.Simulation.EnableDubnaIdleSkip = true;
        machine.Cpu.Supervisor!.Status = new ControlUnitStatus(ControlUnitFlags.None);

        var load = InstructionCodec.EncodeHalf(
            new DecodedInstruction(0, Opcode.Xta, 0x200, InstructionFormat.Short));
        var arx = InstructionCodec.EncodeHalf(
            new DecodedInstruction(0, Opcode.Arx, 0x1EF, InstructionFormat.Short));
        var atx = InstructionCodec.EncodeHalf(
            new DecodedInstruction(0, Opcode.Atx, 0x200, InstructionFormat.Short));
        var aex = InstructionCodec.EncodeHalf(
            new DecodedInstruction(0, Opcode.Aex, 0x201, InstructionFormat.Short));
        var branch = InstructionCodec.EncodeHalf(
            new DecodedInstruction(0, Opcode.U1a, (ushort)IdleLoopAddress, InstructionFormat.Long));
        machine.Memory.Write(0x1EF, new Word48(1));
        machine.Memory.Write(0x200, new Word48(1));
        machine.Memory.Write(0x201, new Word48(1));
        machine.LoadProgram(
        [
            new Word48(((ulong)load << 24) | arx),
            new Word48(((ulong)atx << 24) | aex),
            new Word48((ulong)branch << 24)
        ], (int)IdleLoopAddress);

        // The external-interrupt vector must terminate deterministically if entered.
        var stop = InstructionCodec.EncodeHalf(
            new DecodedInstruction(0, Opcode.Stop, 0, InstructionFormat.Long));
        machine.Memory.Write(0x141, new Word48((ulong)stop << 24));
        if (scheduleCalendarEvent)
            machine.HardwareTimeline.ScheduleAt(new HardwareInstant(FarCalendarEventNs), static () => { });
        return machine;
    }

    [TestMethod]
    public void HardwareIdleSkipWaitsForNextCalendarEventWithoutPendingInterrupt()
    {
        var machine = CreateHardwareIdleLoopMachine(scheduleCalendarEvent: true);
        machine.RunInstructions(5, ExecutionSpeed.Max);
        Assert.AreEqual(FarCalendarEventNs, machine.HardwareTimeline.Now.Nanoseconds);
    }

    [TestMethod]
    public void HardwareIdleSkipDoesNotBypassPendingExternalInterrupt()
    {
        var machine = CreateHardwareIdleLoopMachine(scheduleCalendarEvent: true);
        machine.SupervisorIo!.WriteRegister(30, new Word48(SupervisorIoController.TimerInterrupt));
        bool interruptRaised = false;
        ulong? vectorEntryNs = null;
        machine.Cpu.TraceInstruction = (k, right, _, opcode) =>
        {
            if (!right && k == IdleLoopAddress + 2 && (Opcode)opcode == Opcode.U1a && !interruptRaised)
            {
                interruptRaised = true;
                machine.SupervisorIo.RaiseInterrupts(SupervisorIoController.TimerInterrupt);
            }
            else if (!right && k == 0x141 && vectorEntryNs is null)
            {
                vectorEntryNs = machine.HardwareTimeline.Now.Nanoseconds;
            }
        };
        machine.RunInstructions(6, ExecutionSpeed.Max);
        Assert.IsTrue(interruptRaised);
        Assert.IsNotNull(vectorEntryNs);
        Assert.IsTrue(vectorEntryNs.Value < FarCalendarEventNs, $"vector entry at {vectorEntryNs} ns");
    }

    [TestMethod]
    public void HardwarePrepareRunsClearPageZeroAndProgram9ToDispatcher()
    {
        string? directory = NativeDubnaBoot.FindOsDubnaMediaDirectory();
        if (directory is null) Assert.Inconclusive("os-dubna pristine media are not available; set BESM6_OSDUBNA_IMAGES.");
        var job = NativeJob();
        job.Devices = new()
        {
            Media =
            [
                new() { Role = "dd-drum0", Kind = "drum", Unit = 1, VolumeId = 25,
                    File = Path.Combine(directory, "dubdrum2.bin"), ReadOnly = true, AllowUnwritten = true },
                new() { Role = "ms-drums", Kind = "drum", Unit = 0, VolumeId = 10,
                    File = Path.Combine(directory, "dubdrum1.bin"), ReadOnly = true, AllowUnwritten = true },
                new() { Role = "disk0", Kind = "disk", Unit = 0, VolumeId = 0,
                    File = Path.Combine(directory, "disk9.bin"), ReadOnly = true, AllowUnwritten = true },
                new() { Role = "disk4", Kind = "disk", Unit = 4, VolumeId = 4,
                    File = Path.Combine(directory, "disk11.bin"), ReadOnly = true, AllowUnwritten = true }
            ]
        };
        var session = NativeOsBootSession.Create(job, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Hardware,
            Drum25 = true,
            PrinterUnits = 0,
            InstructionBudget = 100_000_000
        });
        var steps = session.Prepare();
        Assert.IsTrue(steps.All(step => step.Success), string.Join("; ", steps));
        Assert.IsTrue(session.Machine.SupervisorIo!.CompletedDrumTransfers >= 32);
        Assert.AreEqual(MachineExecutionModel.Hardware, session.Machine.ExecutionModel);
        Assert.IsTrue(session.Machine.HardwareTimeline.Now.Nanoseconds > 0);
    }
}
