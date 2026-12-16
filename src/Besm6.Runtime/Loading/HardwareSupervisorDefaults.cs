using System.Globalization;
using Besm6.Architecture.Isa;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Profiling;
using Besm6.Runtime.Timing.Specifications;

namespace Besm6.Runtime.Loading;

/// <summary>
/// Explicit defaults for a supervisor hardware run without a machine JSON.
/// The values mirror examples/machine-timing.json; a .dub program supplies the
/// memory image and entry point through the normal job loader.
/// </summary>
public static class HardwareSupervisorDefaults
{
    // One explicit instruction clock for all UU/AU component timings in these
    // defaults: the 110 ns cycle printed in the 1976 book's timing appendix.
    // Do not mix the legacy 100 ns Besm6Timing table with book values here.
    private const ulong InstructionCycleNs = BookTimingSpecification.NanosecondsPerCycle;

    public static MachineJobConfiguration Create(ExecutionSpeed speed, long instructionLimit,
        string memoryConfiguration = "classical32k") => new()
    {
        ExecutionModel = "hardware",
        Speed = speed.ToString().ToLowerInvariant(),
        MemoryConfiguration = memoryConfiguration,
        InstructionLimit = instructionLimit,
        ControlFlags = 0x403,
        MemoryWords = [],
        Timing = new()
        {
            BankCycleNs = 2000,
            ReadLatencyNs = 900,
            WriteVisibilityNs = 1500,
            ReadSampling = "cycleStart",
            Banking = memoryConfiguration == "classical32k" ? "documentedClassical" : "logicalLowThreeBits",
            BufferHitNs = 100,
            ArithmeticCycleNs = InstructionCycleNs,
            ControlDurationsNs = ControlDurations(),
            ArithmeticDurationsNs = ArithmeticDurations(),
            Devices = new()
            {
                ExchangeReadyNs = 20000,
                ConsoleReplyNs = 700,
                PaperFeedNs = 900,
                PrinterCharacterNs = 100,
                PrinterZeroNs = 50,
                TimerPeriodNs = 500,
                SerialPeriodNs = 30,
                DmaIssueIntervalNs = 0
            }
        }
    };

    private static Dictionary<string, ulong> ControlDurations()
    {
        var durations = Enum.GetValues<Opcode>().ToDictionary(
            opcode => opcode.ToString(), ControlNanoseconds);
        // BESM-6 extracodes are numeric opcodes (octal 050–077 and long 0200/0210),
        // not Opcode enum members, so the supervisor also needs explicit numeric keys.
        ulong entry = ExtracodeEntryNanoseconds();
        for (uint code = 0x28; code <= 0x3F; code++)
            durations.Add(code.ToString(CultureInfo.InvariantCulture), entry);
        durations.Add(((uint)0x80).ToString(CultureInfo.InvariantCulture), entry);
        durations.Add(((uint)0x88).ToString(CultureInfo.InvariantCulture), entry);
        return durations;
    }

    private static ulong ControlNanoseconds(Opcode opcode)
    {
        if (BookTimingSpecification.TryGet(opcode, out var book))
            return book.ControlSecond is { } second
                ? Math.Max(book.ControlFirst.Nanoseconds, second.Nanoseconds)
                : book.ControlFirst.Nanoseconds;
        if (ToIxTimingSpecification.TryGet(opcode, out var toIx))
            return ToIxControlNanoseconds(toIx);
        // 046/047 have no published TO-IX/book timing. The explicit fallback is
        // evaluated on the same cycle basis instead of mixing the legacy 100 ns table.
        return CycleNanoseconds((ulong)Besm6Timing.DefaultCycles);
    }

    private static ulong ExtracodeEntryNanoseconds() =>
        CycleNanoseconds((ulong)Besm6Timing.ExtracodeEntryCycles);

    private static ulong ToIxControlNanoseconds(ToIxInstructionTiming timing) =>
        CycleNanoseconds(timing.ControlSecondCycles is { } second
            ? Math.Max(timing.ControlCycles, second)
            : timing.ControlCycles);

    private static ulong CycleNanoseconds(ulong cycles) => checked(cycles * InstructionCycleNs);

    /// <summary>
    /// Native OS Dubna cold-boot timing in explicit model nanoseconds. The memory
    /// geometry/banking matches dubna128k; device periods follow the calibrated
    /// functional transcript (20 us exchange/console reply, 12.5 ms operator key
    /// interval, 2.5 ms card column, 1.4 ms/1 ms printer pulses with 100 ms/1 ms
    /// motor ramps, 3,333,000 ns serial bit / 300 Hz). The fast timer is
    /// calibrated to 12.4 ms so hardware model time agrees with the functional
    /// and reference timestamps (`.04` boot, `.18` job-end; 4 ms and 6.2 ms produced
    /// `.19`). The 20 us exchange/console reply is an explicit calibration in
    /// hardware nanoseconds, not the 20 functional scheduler ticks (2 us at 10 MHz);
    /// see docs/extracode-latency-model-time.md.
    ///
    /// Instruction UU/AU component timings use one consistent 110 ns cycle basis:
    /// book appendix 1 averages/maxima (or fixed 4/53-cycle sequences), TO-IX
    /// cycles for the supervisor opcodes missing from the book, and TO-IX §3.55
    /// 7-cycle extracode entry. This is a documented model basis, not a claim that
    /// the physical TO-II clock was 110 ns; memory and device values remain in ns.
    /// </summary>
    public static MachineJobConfiguration CreateNativeDubnaOs(ExecutionSpeed speed, long instructionLimit)
    {
        var configuration = Create(speed, instructionLimit, "dubna128k");
        configuration.NativeOs = "dubna";
        configuration.Timing!.Devices = new()
        {
            ExchangeReadyNs = 20_000,
            ConsoleReplyNs = 20_000,
            ConsoleTypingNs = 12_500_000,
            PaperFeedNs = 2_500_000,
            CardColumnNs = 2_500_000,
            PrinterCharacterNs = 1_400_000,
            PrinterZeroNs = 1_000_000,
            PrinterSlowStartNs = 100_000_000,
            PrinterFastStartNs = 1_000_000,
            TimerPeriodNs = 12_400_000,
            SerialPeriodNs = 3_333_000,
            DmaIssueIntervalNs = 0
        };
        return configuration;
    }

    private static Dictionary<string, ulong> ArithmeticDurations()
    {
        var durations = new Dictionary<string, ulong>();
        foreach (Opcode opcode in Enum.GetValues<Opcode>())
        {
            if (opcode is Opcode.Aax or Opcode.Aox or Opcode.Apx or Opcode.Aux) continue;
            if (BookTimingSpecification.TryGet(opcode, out var timing) && timing.Arithmetic is { } envelope)
            {
                durations.Add(opcode.ToString(), (envelope.Average ?? envelope.Maximum).Nanoseconds);
                continue;
            }
            if (ToIxTimingSpecification.TryGet(opcode, out var toIx) &&
                ToIxArithmeticCycles(toIx) is { } cycles)
                durations.Add(opcode.ToString(), CycleNanoseconds(cycles));
        }
        // Aex comes from the book envelope (average 2.5 cycles = 275 ns).
        return durations;
    }

    private static ulong? ToIxArithmeticCycles(ToIxInstructionTiming timing) =>
        timing.ArithmeticAverageCycles ?? timing.ArithmeticMaximumCycles ?? timing.ArithmeticMinimumCycles;
}
