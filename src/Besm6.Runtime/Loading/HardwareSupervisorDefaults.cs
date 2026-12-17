using System.Globalization;
using Besm6.Architecture.Isa;
using Besm6.Architecture.State;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Profiling;
using Besm6.Runtime.Timing.Calendar;
using Besm6.Runtime.Timing.Specifications;

namespace Besm6.Runtime.Loading;

/// <summary>Explicit instruction cycle basis for supervisor hardware defaults.</summary>
public enum HardwareClockBasis
{
    /// <summary>Unified 110 ns cycle printed in the 1976 book timing appendix.</summary>
    Book110,
    /// <summary>Unified 100 ns (10 MHz) cycle from TO-II §1.1, with the same published cycle counts.</summary>
    ToIi100
}

/// <summary>Explicit native OS device timing preset.</summary>
public enum NativeOsDeviceTimingPreset
{
    /// <summary>Transcript-compatible calibration preserves the Dubna OS `.04`/`.18` timestamps.</summary>
    Transcript,
    /// <summary>Published peripheral references: timer 250 Hz/4 ms, VU-700 700 cards/min, serial 250 Hz/4 ms.</summary>
    Historical
}

/// <summary>
/// Explicit defaults for a supervisor hardware run without a machine JSON.
/// The values mirror examples/machine-timing.json; a .dub program supplies the
/// memory image and entry point through the normal job loader.
/// </summary>
public static class HardwareSupervisorDefaults
{
    private const ulong ToIiCycleNs = 100;
    private const ulong BufferHitNs = 330; // TO-IX §4.2 / p.101: fast buffer cycle 0.33 us.
    public const ulong HistoricalTimerPeriodNs = 4_000_000; // TO-IX §9.87: 250 Hz (4 ms).
    // TO-VI §5.7: VU-700 700 cards/min, 80 columns, one interrupt per two columns.
    public const ulong HistoricalCardColumnNs = 2_142_857;
    public const ulong HistoricalSerialPeriodNs = 4_000_000; // TO-IX §9.87: 250 Hz generator.

    public static HardwareClockBasis ParseClockBasis(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "book110" => HardwareClockBasis.Book110,
        "toii100" => HardwareClockBasis.ToIi100,
        _ => throw new ArgumentException("hardwareClockProfile must be 'book110' or 'toii100'.")
    };

    public static NativeOsDeviceTimingPreset ParseDevicePreset(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "transcript" => NativeOsDeviceTimingPreset.Transcript,
        "historical" => NativeOsDeviceTimingPreset.Historical,
        _ => throw new ArgumentException("nativeOsDeviceProfile must be 'transcript' or 'historical'.")
    };

    private static ulong CycleNanoseconds(HardwareClockBasis basis) => basis switch
    {
        HardwareClockBasis.Book110 => BookTimingSpecification.NanosecondsPerCycle,
        HardwareClockBasis.ToIi100 => ToIiCycleNs,
        _ => throw new ArgumentOutOfRangeException(nameof(basis))
    };

    public static MachineJobConfiguration Create(ExecutionSpeed speed, long instructionLimit,
        string memoryConfiguration = "classical32k",
        HardwareClockBasis clockBasis = HardwareClockBasis.Book110)
    {
        ulong cycleNs = CycleNanoseconds(clockBasis);
        return new()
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
                BufferHitNs = BufferHitNs,
                ArithmeticCycleNs = cycleNs,
                ControlDurationsNs = ControlDurations(cycleNs),
                ArithmeticDurationsNs = ArithmeticDurations(cycleNs),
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
    }

    /// <summary>
    /// Hardware supervisor defaults for hosted Dubna toolchain .dub jobs.
    /// Uses the hosted mathematical space geometry and logical MRAM banking
    /// required by the mapped 32K mathematical view.
    /// </summary>
    public static MachineCore CreateHostedHardwareMachine(ExecutionSpeed speed, long instructionLimit,
        HardwareClockBasis clockBasis = HardwareClockBasis.Book110)
    {
        var configuration = Create(speed, instructionLimit, "extended512k", clockBasis);
        var machine = MachineCore.CreateHostedSupervisorHardware();
        machine.Cpu.Supervisor!.Status = new ControlUnitStatus((ControlUnitFlags)configuration.ControlFlags);
        machine.Cpu.StartAt(configuration.EntryAddress);
        machine.UseHardwareExecution(configuration.Timing!.Create());
        return machine;
    }

    private static Dictionary<string, ulong> ControlDurations(ulong cycleNs)
    {
        var durations = Enum.GetValues<Opcode>().ToDictionary(
            opcode => opcode.ToString(), opcode => ControlNanoseconds(opcode, cycleNs));
        // BESM-6 extracodes are numeric opcodes (octal 050–077 and long 0200/0210),
        // not Opcode enum members, so the supervisor also needs explicit numeric keys.
        ulong entry = ExtracodeEntryNanoseconds(cycleNs);
        for (uint code = 0x28; code <= 0x3F; code++)
            durations.Add(code.ToString(CultureInfo.InvariantCulture), entry);
        durations.Add(((uint)0x80).ToString(CultureInfo.InvariantCulture), entry);
        durations.Add(((uint)0x88).ToString(CultureInfo.InvariantCulture), entry);
        return durations;
    }

    private static ulong ControlNanoseconds(Opcode opcode, ulong cycleNs)
    {
        if (BookTimingSpecification.TryGet(opcode, out var book))
        {
            var control = book.ControlSecond is { } second
                ? book.ControlFirst.Nanoseconds >= second.Nanoseconds ? book.ControlFirst : second
                : book.ControlFirst;
            return ScaleBookDuration(control, cycleNs);
        }
        if (ToIxTimingSpecification.TryGet(opcode, out var toIx))
            return ToIxControlNanoseconds(toIx, cycleNs);
        // 046/047 have no published TO-IX/book timing. The explicit fallback is
        // evaluated on the same cycle basis instead of mixing the legacy 100 ns table.
        return CycleNanoseconds((ulong)Besm6Timing.DefaultCycles, cycleNs);
    }

    private static ulong ScaleBookDuration(HardwareDuration duration, ulong cycleNs)
    {
        ulong scaled = checked(duration.Nanoseconds * cycleNs);
        if (scaled % BookTimingSpecification.NanosecondsPerCycle != 0)
            throw new InvalidOperationException("Book duration is not an exact multiple of its cycle basis.");
        return scaled / BookTimingSpecification.NanosecondsPerCycle;
    }

    private static ulong ExtracodeEntryNanoseconds(ulong cycleNs) =>
        CycleNanoseconds((ulong)Besm6Timing.ExtracodeEntryCycles, cycleNs);

    private static ulong ToIxControlNanoseconds(ToIxInstructionTiming timing, ulong cycleNs) =>
        CycleNanoseconds(timing.ControlSecondCycles is { } second
            ? Math.Max(timing.ControlCycles, second)
            : timing.ControlCycles, cycleNs);

    private static ulong CycleNanoseconds(ulong cycles, ulong cycleNs) => checked(cycles * cycleNs);

    /// <summary>
    /// Native OS Dubna cold-boot timing in explicit model nanoseconds. The memory
    /// geometry/banking matches dubna128k. The default Transcript preset follows
    /// the calibrated functional transcript (20 us exchange/console reply, 12.5 ms
    /// operator key interval, 2.5 ms card column, 1.4 ms/1 ms printer pulses with
    /// 100 ms/1 ms motor ramps, 3,333,000 ns serial bit / 300 Hz). The fast timer
    /// is calibrated to 12.4 ms so hardware model time agrees with the functional
    /// and reference timestamps (`.04` boot, `.18` job-end; 4 ms and 6.2 ms produced
    /// `.19`). The 20 us exchange/console reply is an explicit calibration in
    /// hardware nanoseconds, not the 20 functional scheduler ticks (2 us at 10 MHz);
    /// see docs/extracode-latency-model-time.md.
    ///
    /// The explicit Historical preset replaces only the values with published
    /// peripheral references: timer 250 Hz/4 ms and serial 250 Hz/4 ms (TO-IX
    /// §9.87), card column 2,142,857 ns (VU-700 700 cards/min, two-column event,
    /// TO-VI §5.7). Exchange/console reply, operator typing and printer start
    /// remain transcript calibrations because TO provides no matching numeric value.
    ///
    /// Instruction UU/AU component timings use one consistent cycle basis:
    /// Book110 (the 1976 book appendix 1 averages/maxima, fixed 4/53-cycle
    /// sequences and TO-IX cycles for opcodes missing from the book, including
    /// the 7-cycle extracode entry) or ToIi100 (same published cycle counts at
    /// the TO-II §1.1 10 MHz/100 ns cycle). Neither is mixed with the legacy
    /// 100 ns Besm6Timing table; memory and device values remain in ns.
    /// </summary>
    public static MachineJobConfiguration CreateNativeDubnaOs(ExecutionSpeed speed, long instructionLimit,
        HardwareClockBasis clockBasis = HardwareClockBasis.Book110,
        NativeOsDeviceTimingPreset devicePreset = NativeOsDeviceTimingPreset.Transcript)
    {
        var configuration = Create(speed, instructionLimit, "dubna128k", clockBasis);
        configuration.NativeOs = "dubna";
        configuration.Timing!.Devices = NativeDubnaDevices(devicePreset);
        return configuration;
    }

    private static MachineDeviceTimingConfiguration NativeDubnaDevices(NativeOsDeviceTimingPreset preset)
    {
        if (!Enum.IsDefined(preset)) throw new ArgumentOutOfRangeException(nameof(preset));
        bool historical = preset == NativeOsDeviceTimingPreset.Historical;
        return new()
        {
            ExchangeReadyNs = 20_000,
            ConsoleReplyNs = 20_000,
            ConsoleTypingNs = 12_500_000,
            PaperFeedNs = 2_500_000,
            CardColumnNs = historical ? HistoricalCardColumnNs : 2_500_000,
            PrinterCharacterNs = 1_400_000,
            PrinterZeroNs = 1_000_000,
            PrinterSlowStartNs = 100_000_000,
            PrinterFastStartNs = 1_000_000,
            TimerPeriodNs = historical ? HistoricalTimerPeriodNs : 12_400_000,
            SerialPeriodNs = historical ? HistoricalSerialPeriodNs : 3_333_000,
            DmaIssueIntervalNs = 0
        };
    }

    private static Dictionary<string, ulong> ArithmeticDurations(ulong cycleNs)
    {
        var durations = new Dictionary<string, ulong>();
        foreach (Opcode opcode in Enum.GetValues<Opcode>())
        {
            if (opcode is Opcode.Aax or Opcode.Aox or Opcode.Apx or Opcode.Aux) continue;
            if (BookTimingSpecification.TryGet(opcode, out var timing) && timing.Arithmetic is { } envelope)
            {
                durations.Add(opcode.ToString(), ScaleBookDuration(envelope.Average ?? envelope.Maximum, cycleNs));
                continue;
            }
            if (ToIxTimingSpecification.TryGet(opcode, out var toIx) &&
                ToIxArithmeticCycles(toIx) is { } cycles)
                durations.Add(opcode.ToString(), CycleNanoseconds(cycles, cycleNs));
        }
        // Aex comes from the book envelope (average 2.5 cycles = 250/275 ns).
        return durations;
    }

    private static ulong? ToIxArithmeticCycles(ToIxInstructionTiming timing) =>
        timing.ArithmeticAverageCycles ?? timing.ArithmeticMaximumCycles ?? timing.ArithmeticMinimumCycles;
}
