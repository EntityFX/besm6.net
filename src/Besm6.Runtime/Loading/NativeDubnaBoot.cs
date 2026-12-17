using System.Text;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Processor.Cpu;
using Besm6.Processor.Memory;
using Besm6.Processor.Supervisor;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Encoding;
using Besm6.Runtime.Machine;

namespace Besm6.Runtime.Loading;

/// <summary>
/// Native cold start of OS Dubna, following the reference build scripts rather than
/// the hosted MONSYS shortcut:
///
///   reset -> clear page 0 through ТР1–ТР3 -> program 9 (drum 25 -> pages 0..31)
///   -> load ТР1–ТР7 from boot_dubna-25.b6 -> patch the DD checksum word
///   -> reset + PC=1000 -> console dialog.
///
/// The class only performs host/operator actions (switch changes, program
/// selection, starting the CPU); the guest code itself executes on the normal
/// supervisor CPU. It does not install hosted extracode services, so э50..э77
/// enter the guest vectors exactly as reference does.
///
/// A complete run additionally requires the DD/MS media from os-dubna
/// (dubdrum1.bin, dubdrum2.bin, disk9.bin). <see cref="AttachMedia"/> accepts
/// explicit paths; <see cref="FindOsDubnaMediaDirectory"/> locates the usual
/// checkout for local verification. Without media the program 9 ROM still
/// loads (device reads fail honestly), which is the tested pre-M0 milestone.
/// </summary>
public sealed class NativeDubnaBoot
{
    public const uint DispatcherEntry = 0x200;
    public const uint DiscChecksumWord = 0x4AF;

    private readonly MachineCore _machine;
    private readonly MappedMemoryBackend _memory;
    private readonly bool _experimentalDrum25;
    private readonly bool _dispak;
    private readonly List<byte> _serialOutput = new();
    private readonly List<byte> _consoleOutput = new();
    private readonly List<string> _printerLines = new();
    private IReadOnlyList<MachineMediaResolution> _mediaResolutions = Array.Empty<MachineMediaResolution>();

    public NativeDubnaBoot(MachineCore machine, bool experimentalDrum25 = false, bool dispak = false)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (machine.Cpu.Profile != ProcessorProfile.Supervisor || machine.MappedMemory is null ||
            machine.SupervisorIo is null)
            throw new ArgumentException("Native OS boot requires the supervisor profile with mapped memory.", nameof(machine));
        _machine = machine;
        _memory = machine.MappedMemory;
        _experimentalDrum25 = experimentalDrum25;
        _dispak = dispak;
        // OS Dubna's dispatcher idle delay loop is recognized and skipped, as
        // reference does with "set cpu idle=2". The guest timer then advances by
        // scheduled events instead of by millions of idle instructions.
        _machine.Simulation.EnableDubnaIdleSkip = true;
        Pult = new Pult(_memory);
        machine.SupervisorIo.SerialOutput += (unit, value) =>
        {
            if (unit == 1) _serialOutput.Add(value);
        };
        machine.SupervisorIo.ConsoleOutput += (unit, value) =>
        {
            if (unit == 0) _consoleOutput.Add(value);
        };
        machine.SupervisorIo.PrinterOutput += (unit, rows) =>
        {
            // card-run.ini attaches both prn0 and prn1; PRINTDR's MB table can
            // go to the second АЦПУ while the job listing uses prn0.
            if (unit is < 0 or > 1) return;
            var text = new StringBuilder();
            foreach (byte[] row in rows)
            {
                foreach (byte value in row)
                    text.Append(value == 255 ? ' ' : CosyCodec.GostToUnicode(value));
                text.AppendLine();
            }
            _printerLines.Add(text.ToString());
        };
    }

    public MachineCore Machine => _machine;
    public Pult Pult { get; }
    /// <summary>Pacing selection used by all Prepare/boot runs on this machine.</summary>
    public ExecutionSpeed Speed { get; set; } = ExecutionSpeed.Max;
    public IReadOnlyList<byte> SerialBytes => _serialOutput;
    public IReadOnlyList<byte> ConsoleBytes => _consoleOutput;
    public IReadOnlyList<string> PrinterLines => _printerLines;
    /// <summary>Configured media and whether each role was actually attached.</summary>
    public IReadOnlyList<MachineMediaResolution> MediaResolutions => _mediaResolutions;
    public bool DrumsAttached => _mediaResolutions.Any(entry =>
        entry.Attached && string.Equals(entry.Kind, "drum", StringComparison.OrdinalIgnoreCase));
    public bool DisksAttached => _mediaResolutions.Any(entry =>
        entry.Attached && string.Equals(entry.Kind, "disk", StringComparison.OrdinalIgnoreCase));

    /// <summary>KOI-7 rendering of the serial console stream.</summary>
    public string SerialText => DecodeKoi7(_serialOutput);

    /// <summary>KOI-7 rendering of the parallel console stream.</summary>
    public string ConsoleText => DecodeKoi7(_consoleOutput);

    public static string DecodeKoi7(IEnumerable<byte> bytes)
    {
        var text = new StringBuilder();
        foreach (byte value in bytes) text.Append(CosyCodec.Koi7ToUnicode((byte)(value & 0x7F)));
        return text.ToString();
    }

    /// <summary>
    /// Discovery helper for the repo-local OS Dubna media directory. An explicit
    /// configuration or <c>BESM6_OSDUBNA_IMAGES</c> override is honored only when
    /// it resolves inside this repository; otherwise the defaults to
    /// <c>media/os-dubna</c>. Role-to-file mapping still comes exclusively from
    /// <see cref="MachineJobConfiguration.Devices"/>.
    /// </summary>
    public static string? FindOsDubnaMediaDirectory(string? configuredDirectory = null)
    {
        string? configured = RepositoryPaths.RestrictToRepositoryDirectory(configuredDirectory);
        if (configured is not null) return configured;
        string? environment = Environment.GetEnvironmentVariable("BESM6_OSDUBNA_IMAGES");
        string? fromEnvironment = RepositoryPaths.RestrictToRepositoryDirectory(environment);
        if (fromEnvironment is not null) return fromEnvironment;
        return RepositoryPaths.RestrictToRepositoryDirectory(RepositoryPaths.OsDubnaMediaDirectory);
    }

    /// <summary>
    /// Discovery helper for the repo-local DISPAK disk images. An explicit
    /// configuration or <c>BESM6_DISPAK_IMAGES</c> override is honored only when
    /// it resolves inside this repository; otherwise defaults to
    /// <c>media/dispak</c>.
    /// </summary>
    public static string? FindDispakMediaDirectory(string? configuredDirectory = null)
    {
        string? configured = RepositoryPaths.RestrictToRepositoryDirectory(configuredDirectory);
        if (configured is not null) return configured;
        string? environment = Environment.GetEnvironmentVariable("BESM6_DISPAK_IMAGES");
        string? fromEnvironment = RepositoryPaths.RestrictToRepositoryDirectory(environment);
        if (fromEnvironment is not null) return fromEnvironment;
        return RepositoryPaths.RestrictToRepositoryDirectory(RepositoryPaths.DispakMediaDirectory);
    }

    /// <summary>
    /// Attach everything explicitly listed in the machine configuration. A
    /// missing/unusable image leaves that device unattached and is reported in
    /// <see cref="MediaResolutions"/>.
    /// </summary>
    public IReadOnlyList<MachineMediaResolution> AttachMedia(MachineJobConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return AttachMedia(configuration.Devices, configuration.AssetDirectory);
    }

    public IReadOnlyList<MachineMediaResolution> AttachMedia(MachineDeviceConfiguration? devices, string directory)
    {
        if (devices is null)
        {
            _mediaResolutions = Array.Empty<MachineMediaResolution>();
            return _mediaResolutions;
        }
        devices.AttachScratch(_machine.SupervisorIo!);
        _mediaResolutions = devices.AttachMedia(_machine.SupervisorIo!, directory);
        return _mediaResolutions;
    }

    /// <summary>Power-on reset: supervisor, БлП/БлЗ/… set by CPU reset, RP/RZ cleared.</summary>
    public bool IsDispak => _dispak;

    public void PowerOn()
    {
        _machine.Reset();
        _memory.ResetAssignmentAndProtection();
        if (_dispak) Pult.ClearSwitches(); else LoadSwitches();
        Pult.SelectProgram(0);
    }

    private void LoadSwitches()
    {
        if (_experimentalDrum25) Pult.LoadDrum25SwitchDefaults(); else Pult.LoadBootSwitchDefaults();
    }

    /// <summary>
    /// Step 1: put the three clear-loop words into ТР1–ТР3, start at physical 1,
    /// and run until STOP. The switch defaults are restored afterwards.
    /// </summary>
    public LoadResult ClearPageZero(long instructionLimit = 200_000)
    {
        Word48[] program = Pult.ClearPageZeroProgram();
        Pult.SelectProgram(0);
        Pult.SetSwitch(1, program[0].Value);
        Pult.SetSwitch(2, program[1].Value);
        Pult.SetSwitch(3, program[2].Value);
        _machine.Cpu.StartAt(1);
        LoadResult result = Run(instructionLimit);
        if (!_dispak)
        {
            LoadSwitches();
            Pult.SelectProgram(0);
        }
        return result;
    }

    /// <summary>Load a textual .b6 memory image (e.g. DISPAK boot_dispak.b6).</summary>
    public B6LoadResult LoadB6Image(string source) => B6ImageLoader.Load(source, _memory);

    public B6LoadResult LoadB6File(string path) => B6ImageLoader.LoadFile(path, _memory);

    /// <summary>
    /// Step 2: select hardwired program 9 and start at physical 1. The canonical
    /// path reads drum controller 2 unit 0, zone 0; the experimental -25 path
    /// reads drum 25 zone 0240.
    /// </summary>
    public LoadResult RunProgram9(long instructionLimit = 2_000_000, ulong? drumKus = null)
    {
        Pult.SetSwitch(7, drumKus ?? (_experimentalDrum25 ? Pult.ExperimentalDrum25Kus : Pult.CanonicalDrum0Kus));
        Pult.SelectProgram(9);
        _machine.Cpu.StartAt(1);
        LoadResult result = Run(instructionLimit);
        Pult.SelectProgram(0);
        return result;
    }

    /// <summary>Step 3: load ТР1–ТР7 from boot_dubna-25.b6 (ТР3 = 0).</summary>
    public void LoadSwitchRegisters()
    {
        LoadSwitches();
        Pult.SetSwitch(3, 0);
        Pult.SelectProgram(0);
        ConfigureMsMapping();
    }

    private void ConfigureMsMapping()
    {
        if (_experimentalDrum25)
        {
            // The -25 boot models MS drums 21/22 directly on drum controller 1
            // (drum0 = data/dubdrum1.bin), which the reference TESTTRAK writes and
            // reads as zones 0..63. Do not redirect them to the system disk.
            _machine.SupervisorIo!.EnableMsDrumsFromDrum(0);
            return;
        }
        const ulong msBits = (1UL << 40) | (1UL << 41);
        // TR2 bits 40/41: drum 21 = 9/MONSYS zones 0..37, drum 22 = 40..77.
        // The MONSYS file starts after the four pre-blocks of the disk image,
        // so its zone Z is physical disk9 zone Z+4. Without the offset the
        // DD's MS write test overwrites the disk9 catalog (zones 0..3).
        if ((Pult.GetSwitch(2) & msBits) != 0) _machine.SupervisorIo!.EnableMsDrumsFromDisk(0, 4);
        else _machine.SupervisorIo!.DisableMsDrumsFromDisk();
    }

    /// <summary>Step 4: disable the DD checksum check (d 2257 7777 7777 7777 7777).</summary>
    public void PatchDiscChecksum()
    {
        _memory.PhysicalMemory.WriteRaw(DiscChecksumWord,
            MemoryWord50.Form(new(Word48.Mask48), false, false));
    }

    /// <summary>Step 5: reset CPU (RP/RZ cleared), restore switches, PC = 1000.</summary>
    public void StartDispatcher()
    {
        _machine.Reset();
        _machine.SupervisorIo!.Reset();
        _memory.ResetAssignmentAndProtection();
        LoadSwitches();
        Pult.SelectProgram(0);
        ConfigureMsMapping();
        _machine.Cpu.StartAt(DispatcherEntry);
    }

    /// <summary>
    /// Attach the operator station. OS Dubna's operator console (reference tty25) is a
    /// parallel Consul on channel 0; channel 1 is the Multitype. Serial line 1 is
    /// the bit-serial terminal line used by the same multiplexer.
    /// </summary>
    public void ConfigureConsole(ulong serialPeriodTicks = 8, ulong timerPeriodTicks = 4_000,
        bool parallelConsole = true)
    {
        var io = _machine.SupervisorIo!;
        io.ConfigureSerialTerminal(1);
        if (parallelConsole) io.ConfigureConsole(0);
        // reference fast_clk raises GRP_TIMER every period and GRP_SLOW_CLK every
        // fourth tick. The OS uses the slow clock to service terminal I/O and
        // the dispatcher/task scheduler samples it. Hardware timing uses the
        // explicit nanosecond periods selected by the machine configuration.
        if (io.UsesHardwareTiming)
        {
            io.StartHardwareSerialClock();
            io.StartHardwareTimer(includeSlowClock: true);
        }
        else
        {
            io.StartSerialClock(serialPeriodTicks);
            io.StartTimer(timerPeriodTicks, includeSlowClock: true);
        }
    }

    /// <summary>Queue a 7-bit console line; the Consul takes one character at a time.</summary>
    public void TypeLine(string text)
    {
        var bytes = new List<byte>(System.Text.Encoding.ASCII.GetBytes(text));
        bytes.Add(0x0D); // Enter
        _machine.SupervisorIo!.ReceiveSerial(1, bytes.ToArray());
    }

    /// <summary>Queue a 7-bit operator line on a parallel Consul (0 = tty25).</summary>
    public void TypeConsoleLine(string text, int channel = 0, ulong charTicks = 100_000)
    {
        if (_dispak) TypeLine(text);
        else _machine.SupervisorIo!.TypeConsoleText(channel, text + "\r", charTicks);
    }

    /// <summary>Attach the АЦПУ that receives job listings (reference prn0).</summary>
    public void ConfigurePrinter(int printer = 0) => _machine.SupervisorIo!.ConfigurePrinter(printer);

    /// <summary>
    /// The planner-phase switch values from boot-run.ini / card-run.ini:
    /// ТР3 = 7777 7777 0000 0000, ТР6 = 7417 7777 4000 0160 (ESPRN=0).
    /// </summary>
    public void SetPlannerSwitches()
    {
        Pult.SetSwitch(3, 0xFFFFFF000000UL);
        Pult.SetSwitch(6, 0xF0FFFF800070UL);
    }

    public void TypeRaw(params byte[] bytes) => _machine.SupervisorIo!.ReceiveSerial(1, bytes);

    public LoadResult Run(long instructionLimit, Action<long>? checkpoint = null) => RunCore(instructionLimit, checkpoint);

    private LoadResult RunCore(long instructionLimit, Action<long>? checkpoint)
    {
        try
        {
            return _machine.RunInstructions(instructionLimit, Speed, collectStatistics: false,
                executionCheckpoint: checkpoint).Outcome;
        }
        catch (ProcessorException error)
        {
            return LoadResult.Failed(error.Message, _machine.Cpu.K, 0);
        }
        catch (SupervisorHaltException error)
        {
            return LoadResult.Failed($"Supervisor stop signal 0{error.Signal:X}", _machine.Cpu.K, 0);
        }
    }
}
