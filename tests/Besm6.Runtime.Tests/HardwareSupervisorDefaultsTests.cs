using System.Globalization;
using Besm6.Architecture.Isa;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Processor.Memory;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Runtime.Profiling;
using Besm6.Runtime.Timing.Specifications;

namespace Besm6.Tests;

[TestClass]
public sealed class HardwareSupervisorDefaultsTests
{
    private const ulong CycleNs = BookTimingSpecification.NanosecondsPerCycle;

    [TestMethod]
    public void SupervisorHardwareDefaultsConfigureEveryExtracodeDuration()
    {
        var defaults = HardwareSupervisorDefaults.Create(ExecutionSpeed.Max, 1_000);
        var durations = defaults.Timing!.ControlDurationsNs;
        ulong extracode = (ulong)Besm6Timing.ExtracodeEntryCycles * CycleNs;
        Assert.AreEqual(7UL * 110, extracode, "TO-IX §3.55 defines a 7-cycle extracode entry.");

        for (int code = 0x28; code <= 0x3F; code++)
        {
            string key = code.ToString(CultureInfo.InvariantCulture);
            Assert.IsTrue(durations.TryGetValue(key, out ulong value), $"Missing UU duration for extracode {key}.");
            Assert.AreEqual(extracode, value, $"Wrong UU duration for extracode {key}.");
        }
        Assert.AreEqual(extracode, durations["128"]);
        Assert.AreEqual(extracode, durations["136"]);

        Assert.AreEqual(7UL * CycleNs, durations["Stop"]);
        Assert.AreEqual(3UL * CycleNs, durations["Xta"]);
        Assert.AreEqual(3UL * CycleNs, durations["APlusX"]);
        Assert.AreEqual(CycleNs, defaults.Timing.ArithmeticCycleNs);

        // The numeric keys must survive MachineTimingConfiguration parsing into the
        // supervisor execution configuration instead of being rejected as unknown opcodes.
        _ = defaults.Timing.Create();
    }

    [TestMethod]
    public void ControlAndArithmeticDurationsUseTheBookAndToIxSourceTables()
    {
        var defaults = HardwareSupervisorDefaults.CreateNativeDubnaOs(ExecutionSpeed.Max, 1_000);
        var durations = defaults.Timing!.ControlDurationsNs;

        // Every book opcode uses its published UU value; no legacy 100 ns table.
        foreach (Opcode opcode in Enum.GetValues<Opcode>())
        {
            if (!BookTimingSpecification.TryGet(opcode, out var book))
                continue;
            ulong expected = book.ControlSecond is { } second
                ? Math.Max(book.ControlFirst.Nanoseconds, second.Nanoseconds)
                : book.ControlFirst.Nanoseconds;
            Assert.AreEqual(expected, durations[opcode.ToString()],
                $"{opcode} must use the book UU value on the unified 110 ns cycle basis.");
        }

        // TO-IX entries for opcodes absent from the book appendix.
        Assert.AreEqual(2UL * CycleNs, durations[nameof(Opcode.Mod)]);
        Assert.AreEqual(3UL * CycleNs, durations[nameof(Opcode.Ext)]);
        Assert.AreEqual(3UL * CycleNs, durations[nameof(Opcode.Op33)]);
        Assert.AreEqual(7UL * CycleNs, durations[nameof(Opcode.Stop)]);
        Assert.AreEqual(7UL * CycleNs, durations[nameof(Opcode.Op36)]);
        // Explicit non-source fallback documented for unused 046/047.
        Assert.AreEqual((ulong)Besm6Timing.DefaultCycles * CycleNs, durations[nameof(Opcode.Op46)]);
        Assert.AreEqual((ulong)Besm6Timing.DefaultCycles * CycleNs, durations[nameof(Opcode.Op47)]);

        var arithmetic = defaults.Timing.ArithmeticDurationsNs;
        Assert.AreEqual(2.5 * CycleNs, arithmetic[nameof(Opcode.Aex)],
            "Aex comes from the book envelope (2.5 cycles = 275 ns), not a 400 ns fallback.");
        Assert.AreEqual(11UL * CycleNs, arithmetic[nameof(Opcode.APlusX)]);
        Assert.AreEqual(18UL * CycleNs, arithmetic[nameof(Opcode.AMulX)]);
        Assert.AreEqual(50UL * CycleNs, arithmetic[nameof(Opcode.ADivX)]);
        Assert.AreEqual(3UL * CycleNs, arithmetic[nameof(Opcode.Mod)]);
        Assert.AreEqual(8UL * CycleNs, arithmetic[nameof(Opcode.Op33)]);

        var hardware = defaults.Timing.Create();
        Assert.AreEqual(CycleNs, hardware.Execution.ArithmeticCycle.Nanoseconds);
        Assert.AreEqual(440UL, hardware.Execution.ArithmeticDuration(Opcode.Aax).Nanoseconds);
        Assert.AreEqual(440UL, hardware.Execution.ArithmeticDuration(Opcode.Aox).Nanoseconds);
        Assert.AreEqual(5830UL, hardware.Execution.ArithmeticDuration(Opcode.Apx).Nanoseconds);
        Assert.AreEqual(5830UL, hardware.Execution.ArithmeticDuration(Opcode.Aux).Nanoseconds);
        Assert.AreEqual(275UL, hardware.Execution.ArithmeticDuration(Opcode.Aex).Nanoseconds);
        Assert.AreEqual(770UL, hardware.Execution.ControlDuration((Opcode)0x38).Nanoseconds);
    }

    [TestMethod]
    public void PassportTightLoopMatchesHistoricalOneMillionShortCommandsPerSecond()
    {
        // Historical passport: ~1 million one-address commands per second
        // (1976 book §1; TO-I §2.6). The loop is the same xta/uj loop as
        // tools/ModeBenchmark: 20,000 commands consume 20,000,000 ns plus
        // 1,770 ns of cold-start edge = 0.9999115 M instructions/s.
        var job = HardwareSupervisorDefaults.Create(ExecutionSpeed.Max, 20_000, "dubna128k");
        var machine = job.CreateMachine(MachineExecutionModel.Hardware);
        machine.Cpu.Supervisor!.Status = new ControlUnitStatus(
            ControlUnitFlags.AssignmentBlocked | ControlUnitFlags.ProtectionBlocked |
            ControlUnitFlags.ExternalInterruptsBlocked);
        static Word48 Asm(string text) => new((ulong)new Besm6.Assembler.Detection.AutoDetectingAssembler().AssembleWord(text));
        void Write(uint address, Word48 word) =>
            machine.MappedMemory!.PhysicalMemory.WriteRaw(address, MemoryWord50.Form(word, false, false));
        Write(512, Asm("xta 1010, uj 1000"));
        Write(513, Asm("uj 1000, uj 1000"));
        machine.MappedMemory!.PhysicalMemory.WriteRaw(520, MemoryWord50.Form(Word48.FromDouble(1), true, true));
        machine.Cpu.StartAt(512);
        _ = machine.RunInstructions(20_000, ExecutionSpeed.Max, true);
        ulong nanoseconds = machine.HardwareTimeline.Now.Nanoseconds;
        Assert.AreEqual(20_001_770UL, nanoseconds);
        double mips = 20_000.0 / (nanoseconds / 1e9) / 1e6;
        Assert.AreEqual(0.9999115, mips, 0.000001);
    }
}
