using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Assembler.Legacy;
using Besm6.Processor.Memory;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;

namespace Besm6.Runtime.Tests;

[TestClass]
public sealed class ExtracodeLatencyTests
{
    private static Word48 Asm(string text) => new((ulong)Besm6.Assembler.Legacy.Assembler.Asm(text));

    private static void WriteWord(MachineCore machine, uint address, Word48 word) =>
        machine.MappedMemory!.PhysicalMemory.WriteRaw(address, MemoryWord50.Form(word, false, false));

    [TestMethod]
    public void GuestOwnedExtracodeEntersVectorAndDeviceLatencyIsTwentyTicks()
    {
        var machine = MachineCore.CreateNativeDubna128K();
        var boot = new NativeDubnaBoot(machine);
        boot.PowerOn();
        machine.Cpu.Supervisor!.Status = new(ControlUnitFlags.AssignmentBlocked |
            ControlUnitFlags.ProtectionBlocked | ControlUnitFlags.ExternalInterruptsBlocked);
        machine.SupervisorIo!.CreateScratchDrum(1);

        // 1000: *70 (whole-word extracode) -> guest vector 0x178 (0o570)
        // 1001: uj 1001 (keep executing while the scheduled DMA completes)
        WriteWord(machine, 0x200, Asm("*70, uj 1001"));
        WriteWord(machine, 0x201, Asm("uj 1001, uj 1001"));
        // 0178: issue 033 2 from a preloaded accumulator (KUS below), then
        // return through M26. Using separate words avoids relying on the right
        // half merely to issue the exchange.
        WriteWord(machine, 0x178, Asm("*33 2, ntr 0"));
        WriteWord(machine, 0x179, Asm("ij (2), stop"));
        WriteWord(machine, 0x1002, new Word48(0x000000062280UL)); // 0140 1200
        machine.Cpu.A = new Word48(0x000000062280UL);
        machine.Cpu.StartAt(0x200);

        Assert.IsNull(machine.Cpu.ExtracodeDispatch, "Guest routing must not install a host dispatcher.");
        var result = machine.RunInstructions(1_000);
        Assert.IsTrue(result.Outcome.LimitExceeded, result.Outcome.ToString());

        var sample = machine.SupervisorIo.Latency.Find("drum2");
        Assert.IsNotNull(sample, "The guest 033 2 exchange must be observed.");
        Assert.AreEqual(1, sample.Requests);
        Assert.AreEqual(20UL, sample.LastTicks, "Functional DMA completion delay is 20 scheduler ticks.");
        Assert.AreEqual(20UL, sample.MinTicks);
        Assert.AreEqual(20UL, sample.MaxTicks);
        // Modeled time, not wall clock: 20 ticks at 10 MHz = 2 microseconds.
        Assert.AreEqual(2.0, ModelTime.TicksToMicroseconds(20, 10.0), 1e-12);
        Assert.AreEqual(0x201U, machine.Cpu.K, "The guest loop at 1001 continues after the vector return.");
    }

    [TestMethod]
    public void HostedExtracodeServiceLatencyIsSynchronousInModelTicks()
    {
        var machine = new MachineCore();
        using var handler = new ExtracodeHandler(machine, _ => null, _ => null, _ => null);
        handler.ModelTimeSource = () => machine.ModelTicks;

        Assert.IsTrue(handler.Handle(new ExtracodeCall(Extracode.E50, 0, 0, 0, false)));

        var sample = handler.Latency.Find("E50");
        Assert.IsNotNull(sample);
        Assert.AreEqual(1, sample.Requests);
        Assert.AreEqual(0UL, sample.LastTicks,
            "Hosted services complete inside the same instruction tick; they do not advance model time.");
    }

    [TestMethod]
    public void NativeSupervisorRoutesMathE50ToGuestVectorWithoutHostMath()
    {
        var machine = MachineCore.CreateNativeDubna128K();
        var boot = new NativeDubnaBoot(machine);
        boot.PowerOn();
        machine.Cpu.Supervisor!.Status = new(ControlUnitFlags.AssignmentBlocked |
            ControlUnitFlags.ProtectionBlocked | ControlUnitFlags.ExternalInterruptsBlocked);

        // 1000: *50 (E50) in the left half; whole-word extracode.
        // 1001: uj 1001 keeps the model running after the guest return.
        WriteWord(machine, 0x200, Asm("*50, uj 1001"));
        WriteWord(machine, 0x201, Asm("uj 1001, uj 1001"));
        // Guest vector for E50 is 0x140 + 0x28 = 0x168. The handler stops:
        // reaching 0x168 proves the guest vector, not a host math shortcut.
        WriteWord(machine, 0x168, Asm("stop, stop"));
        machine.Cpu.A = Word48.FromDouble(12345);
        var trace = new List<string>();
        machine.Cpu.InstructionTrace = r =>
        {
            if (trace.Count < 20)
                trace.Add($"K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} op={r.Instruction.Opcode}");
        };
        machine.Cpu.StartAt(0x200);

        Assert.IsNull(machine.Cpu.ExtracodeDispatch);
        Assert.IsFalse(machine.UsesHostedSupervisorServices);
        var before = machine.ModelTicks;
        var result = machine.RunInstructions(200);
        Assert.IsTrue(result.Outcome.Stopped, result.Outcome + " Trace: " + string.Join("; ", trace));
        Assert.AreEqual(0x168U, machine.Cpu.K, "The guest E50 vector must execute, not a host math shortcut.");
        Assert.IsTrue(machine.ModelTicks > before, result.Outcome.ToString());
    }

    [TestMethod]
    public void CpuExecutedDeviceInstructionsResumeTheRightHalf()
    {
        var machine = MachineCore.CreateNativeDubna128K();
        var boot = new NativeDubnaBoot(machine);
        boot.PowerOn();
        machine.Cpu.Supervisor!.Status = new(ControlUnitFlags.AssignmentBlocked |
            ControlUnitFlags.ProtectionBlocked | ControlUnitFlags.ExternalInterruptsBlocked);
        machine.SupervisorIo!.ConfigurePrinter(0);
        var resetMode = machine.Cpu.Supervisor!.Mode; // reference resets in extracode mode.

        // 033 0 (printer solenoid release, no state change) in the left half;
        // the right half UJ must execute immediately, unlike whole-word *50..*77.
        WriteWord(machine, 0x200, Asm("ext 0, uj 1002"));
        machine.Cpu.StartAt(0x200);
        var result = machine.RunInstructions(2);
        Assert.AreEqual(0x202U, machine.Cpu.K, result.Outcome.ToString());
        // The device instruction must not change the supervisor mode at all.
        Assert.AreEqual(resetMode, machine.Cpu.Supervisor!.Mode);

        // 046/047 are also CPU-executed and leave the right half pending.
        WriteWord(machine, 0x210, Asm("*46 1, uj 1012"));
        machine.Cpu.StartAt(0x210);
        result = machine.RunInstructions(2);
        Assert.AreEqual(0x20AU, machine.Cpu.K, result.Outcome.ToString());
    }

    [TestMethod]
    public void ModelTimeCounterAdvancesOneTickPerCompletedInstruction()
    {
        var machine = MachineCore.CreateNativeDubna128K();
        var boot = new NativeDubnaBoot(machine);
        boot.PowerOn();
        WriteWord(machine, 0x200, Asm("uj 1000, uj 1000"));
        machine.Cpu.StartAt(0x200);
        var before = machine.ModelTicks;
        machine.RunInstructions(5);
        Assert.AreEqual(before + 5, machine.ModelTicks);
    }
}
