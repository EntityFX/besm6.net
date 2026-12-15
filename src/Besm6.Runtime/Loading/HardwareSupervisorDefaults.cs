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
            ArithmeticCycleNs = 100,
            ControlDurationsNs = ControlDurations(),
            ArithmeticDurationsNs = new(),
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
            opcode => opcode.ToString(), Cycles);
        // BESM-6 extracodes are numeric opcodes (octal 050–077 and long 0200/0210),
        // not Opcode enum members, so the supervisor also needs explicit numeric keys.
        for (uint code = 0x28; code <= 0x3F; code++)
            durations.Add(code.ToString(CultureInfo.InvariantCulture), Cycles((Opcode)code));
        durations.Add(((uint)0x80).ToString(CultureInfo.InvariantCulture), Cycles((Opcode)0x80));
        durations.Add(((uint)0x88).ToString(CultureInfo.InvariantCulture), Cycles((Opcode)0x88));
        return durations;
    }

    private static ulong Cycles(Opcode opcode) =>
        (ulong)Besm6Timing.CyclesOf(opcode) * Besm6Timing.NanosecondsPerCycle;

    /// <summary>
    /// Native OS Dubna cold-boot timing in explicit model nanoseconds. The memory
    /// geometry/banking matches dubna128k; device periods follow the calibrated
    /// functional transcript (20 us exchange/console reply, 12.5 ms operator key
    /// interval, 2.5 ms card column, 1.4 ms/1 ms printer pulses with 100 ms/1 ms
    /// motor ramps, 3,333,000 ns serial bit / 300 Hz). The fast timer is
    /// calibrated to 12.4 ms so hardware model time agrees with the functional
    /// and reference timestamps (`.04` boot, `.18` job-end; 4 ms and 6.2 ms produced
    /// `.19`). Arithmetic durations use the published average (maximum when no
    /// average exists) for variable AU sequences; fixed Aax/Aox/Apx/Aux sequences
    /// stay on their explicit fixed completion timing.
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
        configuration.Timing.ArithmeticDurationsNs = ArithmeticDurations();
        return configuration;
    }

    private static Dictionary<string, ulong> ArithmeticDurations()
    {
        var durations = new Dictionary<string, ulong>();
        foreach (Opcode opcode in Enum.GetValues<Opcode>())
        {
            if (opcode is Opcode.Aax or Opcode.Aox or Opcode.Apx or Opcode.Aux) continue;
            if (!BookTimingSpecification.TryGet(opcode, out var timing) || timing.Arithmetic is not { } envelope)
                continue;
            durations.Add(opcode.ToString(), (envelope.Average ?? envelope.Maximum).Nanoseconds);
        }
        // Aex has no published Book envelope; keep an explicit small comparison deadline.
        durations.TryAdd(nameof(Opcode.Aex), 400);
        return durations;
    }
}
