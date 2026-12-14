using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Processor.Memory;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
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
    public void DubnaHardwareDefaultsSelectRealTimingAndLogicalBanking()
    {
        var job = HardwareSupervisorDefaults.CreateNativeDubnaOs(ExecutionSpeed.Max, 1_000);
        Assert.AreEqual("hardware", job.ExecutionModel);
        Assert.AreEqual("dubna128k", job.MemoryConfiguration);
        Assert.AreEqual("logicalLowThreeBits", job.Timing!.Banking);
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
