using Besm6.Runtime.Timing;
using Besm6.Architecture.Isa;
using Besm6.Architecture.Numerics;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Extracodes;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Runtime.Profiling;

namespace Besm6.Tests;

[TestClass]
public sealed class HostedOriginalTimingTests
{
    private static Word48 Code(string source) => new(Besm6.Assembler.Legacy.Assembler.Asm(source));

    [TestMethod]
    public void JsonCoefficientsReachLoaderAndAffectOnlyOriginal()
    {
        double Run(ExecutionSpeed speed, double timeFactor, double mathFactor)
        {
            var config = System.Text.Json.JsonSerializer.Deserialize<Config>(
                "{\"originalTimeFactor\":" + timeFactor.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                ",\"originalMathFactor\":" + mathFactor.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}")!;
            config.Speed = speed;
            var machine = new MachineCore();
            var loader = MachineFactory.CreateLoader(config, machine);
            Assert.AreEqual(timeFactor, loader.OriginalTimeFactor);
            Assert.AreEqual(mathFactor, loader.OriginalMathFactor);
            loader.CollectStatistics = true;
            loader.Output = _ => { };
            machine.LoadProgram([Code("xta 20, *50 1"), Code("stop")], 1);
            machine.Memory.Write(16, Word48.FromDouble(.5));
            Assert.IsTrue(loader.RunLoaded().Success);
            Assert.AreEqual(3L, loader.Statistics!.CompletedInstructions);
            return loader.Statistics.ModelSeconds!.Value;
        }
        double original = Run(ExecutionSpeed.Original, 1, 2);
        Assert.IsTrue(original is > .00012 and < .000125);
        Assert.AreEqual(original * 2, Run(ExecutionSpeed.Original, 2, 2), 1e-12);
        Assert.AreEqual(.00006, Run(ExecutionSpeed.Original, 1, 3) - original, 1e-12);
        foreach (var speed in new[] { ExecutionSpeed.Max, ExecutionSpeed.Virtual })
            Assert.AreEqual(Run(speed, 1, 1), Run(speed, 3, 4));
    }

    [TestMethod]
    public void ConfigAndLoaderRejectNonpositiveOrNonfiniteCoefficients()
    {
        foreach (double value in new[] { 0d, -1, double.NaN, double.PositiveInfinity })
        {
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Config { OriginalTimeFactor = value });
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Config { OriginalMathFactor = value });
            var loader = new DubnaLoader(new MachineCore());
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => loader.OriginalTimeFactor = value);
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => loader.OriginalMathFactor = value);
        }
    }

    [TestMethod]
    public void OperandReturnDoesNotBlockIndependentControlWhenOverlapIsSelected()
    {
        var calendar = new HostedTimingCalendar(new HostedTimingParameters(OperandTransfersOverlapControl: true));
        ulong ready = calendar.Read(8);
        calendar.Execute(330, 1210, ready);
        Assert.AreEqual(330UL, calendar.ControlNanoseconds);
        Assert.AreEqual(2110UL, calendar.Nanoseconds);
        calendar.Execute(440, 0, calendar.ControlNanoseconds);
        Assert.AreEqual(770UL, calendar.ControlNanoseconds);
        calendar.WaitForArithmetic();
        Assert.AreEqual(2110UL, calendar.ControlNanoseconds);
    }

    [TestMethod]
    public void RetainedStoreRemainsABufferHitAfterWritebackCompletes()
    {
        var calendar = new HostedTimingCalendar(new HostedTimingParameters(RetainStoredOperands: true));
        calendar.Store(8);
        calendar.Execute(3000, 0, 0);
        Assert.AreEqual(3330UL, calendar.Read(8));
    }

    [TestMethod]
    public void ImpossibleCalibrationParametersAreRejected()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HostedTimingCalendar(new HostedTimingParameters(ModelTimeFactor: double.NaN)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HostedTimingCalendar(new HostedTimingParameters(OperandBufferCapacity: 0)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HostedTimingCalendar(new HostedTimingParameters(InstructionFetchOverlapNanoseconds: 901)));
    }

    [TestMethod]
    public void IndependentControlOverlapsArithmeticButConsumerWaits()
    {
        var calendar = new HostedTimingCalendar(new HostedTimingParameters());
        calendar.Execute(330, 5500, 0); // Book divide: 3 UU / 50 AU cycles, 110 ns.
        Assert.AreEqual(5500UL, calendar.Nanoseconds);
        calendar.Execute(440, 0, calendar.ControlNanoseconds); // independent modifier
        Assert.AreEqual(770UL, calendar.ControlNanoseconds);
        Assert.AreEqual(5500UL, calendar.Nanoseconds);
        calendar.WaitForArithmetic();
        Assert.AreEqual(5500UL, calendar.ControlNanoseconds);
        calendar.Execute(330, 1210, calendar.ControlNanoseconds); // dependent addition
        Assert.AreEqual(6710UL, calendar.Nanoseconds);
    }

    [TestMethod]
    public void SameBankWaitsWhileAnotherBankCanReturnEarlier()
    {
        var calendar = new HostedTimingCalendar(new HostedTimingParameters());
        Assert.AreEqual(900UL, calendar.Read(8));
        Assert.AreEqual(2900UL, calendar.Read(16));
        Assert.AreEqual(900UL, calendar.Read(9));
        Assert.AreEqual(330UL, calendar.Read(8)); // operand buffer hit: TO-IX 4.2 0.33 us
    }

    [TestMethod]
    public void PendingStoreForwardsAndInvalidatesInstructionBuffer()
    {
        var calendar = new HostedTimingCalendar(new HostedTimingParameters());
        calendar.Fetch(8);
        Assert.AreEqual(900UL, calendar.ControlNanoseconds);
        calendar.Store(8);
        Assert.AreEqual(1230UL, calendar.Read(8));
        calendar.Fetch(8); // store forwarding, no stale instruction-buffer hit
        Assert.AreEqual(1230UL, calendar.ControlNanoseconds);
        calendar.Execute(4000, 0, calendar.ControlNanoseconds);
        calendar.Fetch(8); // no forwarded entry was installed as an instruction hit
        Assert.AreEqual(6130UL, calendar.ControlNanoseconds);
    }

    [TestMethod]
    public void FullStoreBufferWaitsForCapacity()
    {
        var calendar = new HostedTimingCalendar(new HostedTimingParameters());
        for (uint address = 8; address < 16; address++) calendar.Store(address);
        Assert.AreEqual(0UL, calendar.ControlNanoseconds);
        calendar.Store(16);
        Assert.AreEqual(2000UL, calendar.ControlNanoseconds);
    }

    [TestMethod]
    public void ShadowBuffersMatchPhysicalFourInstructionFourOperandEightStoreOrganization()
    {
        var parameters = new HostedTimingParameters(InstructionFetchOverlapNanoseconds: 0);
        Assert.AreEqual(4, parameters.OperandBufferCapacity);

        var operands = new HostedTimingCalendar(parameters);
        for (uint address = 8; address < 12; address++) operands.Read(address);
        Assert.AreEqual(330UL, operands.Read(11));
        Assert.AreEqual(330UL, operands.Read(8));
        operands.Read(12); // fifth entry evicts the oldest operand
        Assert.IsTrue(operands.Read(8) > 330UL, "Fifth operand must evict the oldest of four entries.");

        var instructions = new HostedTimingCalendar(parameters);
        for (uint address = 8; address < 12; address++) instructions.Fetch(address);
        ulong beforeHit = instructions.ControlNanoseconds;
        instructions.Fetch(8);
        Assert.AreEqual(beforeHit + 330UL, instructions.ControlNanoseconds);
        instructions.Fetch(12); // fifth word evicts the oldest instruction word
        ulong beforeMiss = instructions.ControlNanoseconds;
        instructions.Fetch(8);
        Assert.IsTrue(instructions.ControlNanoseconds - beforeMiss >= 900UL,
            "Fifth instruction word must evict the oldest of four entries.");
    }

    [TestMethod]
    public void MathAliasesHaveSameEstimatedCostAndTimerIsAService()
    {
        Assert.AreEqual(60_000UL, HostedMathTiming.Nanoseconds((Opcode)0x28, 1));
        Assert.AreEqual(60_000UL, HostedMathTiming.Nanoseconds((Opcode)0x29, 0));
        Assert.AreEqual(60_000UL, HostedMathTiming.Nanoseconds((Opcode)0x29, 1));
        Assert.AreEqual(60_000UL, HostedMathTiming.Nanoseconds((Opcode)0x2a, 0));
        Assert.AreEqual(75_000UL, HostedMathTiming.Nanoseconds((Opcode)0x2b, 0));
        Assert.AreEqual(5_000UL, HostedMathTiming.Nanoseconds((Opcode)0x28, 28808));
        Assert.AreEqual(5_000UL, HostedMathTiming.Nanoseconds((Opcode)0x29, 2));
    }

    [TestMethod]
    public void FloorUsesDocumented25MicrosecondsAndIsNotMathCalibrated()
    {
        // Book §6: elementary functions 55–90 µs, [x] 25 µs.
        const ulong floor = 25_000;
        Assert.AreEqual(floor, HostedMathTiming.Nanoseconds((Opcode)0x28, 7));
        Assert.AreEqual(floor, HostedMathTiming.Nanoseconds((Opcode)0x2f, 0));

        var floorEstimate = HostedMathTiming.Lookup((Opcode)0x2f, 0);
        Assert.AreEqual(floor, floorEstimate.Nanoseconds);
        Assert.IsFalse(floorEstimate.ApplyMathCalibration,
            "FLOOR is documented at 25 µs and is outside the Whetstone transcendental fit.");

        foreach (uint opcode in new uint[] { 0x29, 0x2a, 0x2b, 0x2c, 0x2d, 0x2e })
            Assert.IsTrue(HostedMathTiming.Lookup((Opcode)opcode, 0).ApplyMathCalibration,
                $"Expected calibrated math class for 0x{opcode:X}.");
        Assert.IsTrue(HostedMathTiming.Lookup((Opcode)0x28, 0).ApplyMathCalibration); // SQRT
        // Raw per-function assumptions stay within the book's 55-90 us envelope.
        for (uint function = 0; function <= 7; function++)
        {
            var math = HostedMathTiming.Lookup((Opcode)0x28, function);
            if (function == 7)
                Assert.AreEqual(floor, math.Nanoseconds);
            else
                Assert.IsTrue(math.Nanoseconds is >= 55_000 and <= 90_000,
                    $"Function {function} raw estimate {math.Nanoseconds} ns is outside 55-90 us.");
        }
        // *50 7 is FLOOR, not a transcendental.
        Assert.IsFalse(HostedMathTiming.Lookup((Opcode)0x28, 7).ApplyMathCalibration);
        // Unassessed hosted services keep the explicit generic tariff without MathFactor.
        var service = HostedMathTiming.Lookup((Opcode)0x28, 28808);
        Assert.AreEqual(HostedMathTiming.UnassessedServiceNanoseconds, service.Nanoseconds);
        Assert.IsFalse(service.ApplyMathCalibration);
    }

    [TestMethod]
    public void ToIxFallbacksUseBookCycleBasisInsteadOfLegacy100Nanoseconds()
    {
        // Stop is absent from BookTimingSpecification; TO-IX §3.61 gives UU 7 cycles.
        // With ModelTimeFactor=1, the model must add 7*110 = 770 ns (not a 200 ns
        // legacy fallback and not 700 ns from a mixed 100 ns cycle basis).
        var machine = new MachineCore();
        var loader = new DubnaLoader(machine)
        {
            Speed = ExecutionSpeed.Original,
            OriginalTimeFactor = 1,
            OriginalMathFactor = 1,
            CollectStatistics = true,
            Output = _ => { }
        };
        machine.LoadProgram([Code("stop")], 1);
        Assert.IsTrue(loader.RunLoaded().Success);
        // Fetch overlaps up to 900 ns; stop's TO-IX 7*110 = 770 ns remains.
        Assert.AreEqual(770e-9, loader.Statistics!.ModelSeconds!.Value, 1e-12);
    }

    [TestMethod]
    public void IndexedModifiedMathCallUsesItsEffectiveFunctionAndDetachesHooks()
    {
        var machine = new MachineCore();
        machine.LoadProgram([Code("vtm 1(1), utc 1"), Code("*50 (1), stop")], 1);
        var handler = new ExtracodeHandler(machine, _ => null, _ => null, _ => null);
        machine.Cpu.ExtracodeDispatch = handler.Handle;
        Action<uint, bool, uint, uint> outside = (_, _, _, _) => { };
        machine.Cpu.TraceInstruction = outside;
        using (var timing = new HostedOriginalTiming(machine.Cpu.State, machine.Cpu))
        {
            machine.Cpu.SetA(Word48.FromDouble(.5).Value);
            machine.Step(); machine.Step();
            ulong before = timing.Nanoseconds;
            machine.Step();
            Assert.IsTrue(timing.Nanoseconds - before is >= 63_000 and < 65_000);
        }
        Assert.AreEqual(outside, machine.Cpu.TraceInstruction);
        Assert.IsNull(machine.Cpu.InstructionExecuted);
    }

    [TestMethod]
    public void CompletedOriginalRunReportsStatisticalTimeAndLegacyModesDoNot()
    {
        foreach (var speed in new[] { ExecutionSpeed.Original, ExecutionSpeed.Max, ExecutionSpeed.Virtual })
        {
            var machine = new MachineCore();
            machine.LoadProgram([Code("vtm 1(1), stop")], 1);
            var loader = new DubnaLoader(machine) { Speed = speed, CollectStatistics = true };
            Assert.IsTrue(loader.RunLoaded().Success);
            Assert.AreEqual((long)Besm6Timing.CyclesOf(Opcode.Vtm) + Besm6Timing.CyclesOf(Opcode.Stop),
                loader.Statistics!.ModelCycles);
            Assert.AreEqual(2L, loader.Statistics.CompletedInstructions);
            if (speed == ExecutionSpeed.Original)
            {
                Assert.IsTrue(loader.Statistics.StatisticalModelSeconds!.Value is > 0 and < .001);
                Assert.AreEqual(loader.Statistics.StatisticalModelSeconds, loader.Statistics.ModelSeconds);
            }
            else Assert.IsNull(loader.Statistics.StatisticalModelSeconds);
            Assert.IsNull(machine.Cpu.TraceInstruction);
            Assert.IsNull(machine.Cpu.InstructionExecuted);
        }
    }
}
