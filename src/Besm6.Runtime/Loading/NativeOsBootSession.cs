using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Processor.Cpu;
using Besm6.Processor.Supervisor;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Encoding;
using Besm6.Runtime.Machine;
using System.Security.Cryptography;
using System.Text;

namespace Besm6.Runtime.Loading;

/// <summary>Phase of a native OS Dubna cold boot.</summary>
public enum NativeOsBootPhase
{
    Idle,
    PowerOn,
    ClearPageZero,
    Program9,
    BootImage,
    Dispatcher,
    Operator,
    Planner,
    CardJob,
    Completed,
    Failed,
}

/// <summary>One bounded host/operator step of the cold boot.</summary>
public sealed record NativeOsBootStep(string Name, bool Stopped, bool LimitExceeded, long Instructions,
    long K, string? ErrorMessage)
{
    public bool Success => Stopped && ErrorMessage is null;
}

/// <summary>Progress sample emitted while the operator console runs.</summary>
public sealed record NativeOsBootProgress(NativeOsBootPhase Phase, long Instructions, string State,
    string? Message = null);

/// <summary>Explicit options for a native OS Dubna session. All values are host controls,
/// never guest medium names.</summary>
public sealed class NativeOsBootOptions
{
    /// <summary>Functional ticks per guest fast-clock tick (reference CLK_TPS=250 calibration).</summary>
    public ulong TimerPeriodTicks { get; init; } = NativeOsBootSession.DefaultTimerPeriodTicks;
    public ulong SerialPeriodTicks { get; init; } = NativeOsBootSession.DefaultSerialPeriodTicks;
    /// <summary>Boot from the experimental drum-25 image instead of the canonical drum 0.</summary>
    public bool Drum25 { get; init; }
    /// <summary>Number of АЦПУ units to attach (0 = none, 1 = prn0, 2 = prn0+prn1).</summary>
    public int PrinterUnits { get; init; } = 1;
    /// <summary>Reference printer timing (reference model) at the 10 MHz model clock.</summary>
    public ulong PrinterPulseTicks { get; init; } = 1_400;
    public ulong PrinterZeroTicks { get; init; } = 1_000;
    public ExecutionSpeed Speed { get; init; } = ExecutionSpeed.Max;
    /// <summary>Functional execution remains the default; Hardware selects HardwareProcessorModel.</summary>
    public MachineExecutionModel ExecutionModel { get; init; } = MachineExecutionModel.Functional;
    /// <summary>Optional hardware instruction clock override; null uses configuration/default.</summary>
    public HardwareClockBasis? ClockBasis { get; init; }
    /// <summary>Optional native OS device preset override; null uses configuration/default.</summary>
    public NativeOsDeviceTimingPreset? DeviceTimingPreset { get; init; }
    /// <summary>Configured directory for pristine OS Dubna media (or environment fallback).</summary>
    public string? OsDubnaMediaDirectory { get; init; }
    /// <summary>Configured directory for DISPAK media (or environment fallback).</summary>
    public string? DispakMediaDirectory { get; init; }
    /// <summary>Instruction budget for the operator phase; 0 uses <see cref="DefaultInstructionBudget"/>.</summary>
    public long InstructionBudget { get; init; }
    public long ChunkInstructions { get; init; } = 10_000;
    /// <summary>Maximum instructions to wait for a guest response before advancing the dialog.</summary>
    public long ResponseTimeoutInstructions { get; init; } = 5_000_000;
    /// <summary>The guest can spend tens of millions of instructions between the
    /// "T" command and the planner prompt; this bound only prevents a hang.</summary>
    public long PlannerTimeoutInstructions { get; init; } = 500_000_000;
    /// <summary>After the card order the job runs about 18 guest seconds and the
    /// buffered listing follows; this bound only prevents a hang.</summary>
    public long CardJobTimeoutInstructions { get; init; } = 300_000_000;
    public int IdleChunkLimit { get; init; } = 50;
    /// <summary>Force or suppress the card-job phase; null runs it when a deck is attached.</summary>
    public bool? RunCardJob { get; init; }
    public string DateLine { get; init; } = "040489D";
    public string PrinterReadyLine { get; init; } = "A1P";
    /// <summary>Cyrillic В is part of the operator order and is encoded by the console codec.</summary>
    public string CardJobLine { get; init; } = "01\u0412";
    public string OfflineLine { get; init; } = "T";
    /// <summary>Extra jobs appended to configured native media/jobs (card decks or DISPAK tapes).</summary>
    public IReadOnlyList<NativeOsJobInput>? AdditionalJobs { get; init; }
}

public sealed record NativeOsJobInput(string Kind, string Text, int Unit = 0, string? Name = null);

internal static class NativeOsOperatorState
{
    public const int OperatorIdle = 6;
}

public sealed record NativeOsJobResult(int Index, string Kind, string? Name, bool Started, bool Completed,
    bool Failed, long StartInstruction, long EndInstruction, int PrinterLineStart, int PrinterLineEnd,
    string? ErrorMessage);

internal sealed record NativeJobSeed(string Kind, int Unit, string? Text, bool AlreadyAttached, string? Name);

/// <summary>
/// Drives a complete native OS Dubna cold boot on the native supervisor machine:
/// power-on, page-0 clear, program 9, ТР1–ТР7, DD checksum patch, dispatcher, the
/// operator console dialog and an optional card job.
///
/// The class owns host choreography only. Guest instructions, the DD, the card
/// reader and the printer all execute on the normal native supervisor path, so
/// the model stays config-driven and no hosted extracode service is installed.
/// </summary>
public sealed class NativeOsBootSession
{
    public const ulong DefaultTimerPeriodTicks = 32_000;
    // reference tty_turbo 300 Hz bit clock: 1000*MSEC/300 = 3333 us model time;
    // functional calibration 32,000 ticks / 4 ms = 8 ticks/us -> 26,664 ticks.
    public const ulong DefaultSerialPeriodTicks = 26_664;
    public const long DefaultInstructionBudget = 2_000_000_000;

    private readonly NativeOsBootOptions _options;
    private readonly bool _isDispak;
    private readonly string? _bootImageText;
    private readonly string? _readyMarker;
    private readonly uint _fallbackEntry;
    private readonly List<NativeOsBootStep> _completedSteps = new();
    private readonly IReadOnlyList<(int Reader, string Text)> _paperTapes;
    private readonly MachineDeviceConfiguration? _deviceConfiguration;
    private readonly StringBuilder _consoleBuilder = new();
    private readonly StringBuilder _dispakConsoleBuilder = new();
    private int _decodedConsoleBytes;
    private int _decodedDispakBytes;
    private string _consoleSnapshot = "";
    private string _dispakConsoleSnapshot = "";
    private int _printerLinesSeen;
    private bool _printerJobEnded;
    private int _operatorState;
    private long _totalInstructions;
    private long _preparedInstructions;
    private LoadResult? _lastResult;
    private bool _prepared;
    private readonly List<JobState> _jobStates = new();
    private readonly object _jobsGate = new();
    private long _jobsRevision;
    private int _currentJobIndex = -1;
    private JobState? _currentJob;
    private int _jobConsoleStart;
    private bool _cardJobStarted;
    private bool _cardJobCompleted;
    private bool _dispakJobStarted;
    // Persistent DISPAK operator-dialog state; preserved across RunOperator calls
    // so live command submissions continue the same guest dialog.
    private const int DispakStageWaitingReady = 0;
    private const int DispakStageWaitingJobMarker = 1;
    private const int DispakStageWaitingOnlDelay = 2;
    private const int DispakStageWaitingPrinterOnline = 3;
    private const int DispakStageWaitingHombDelay = 4;
    private const int DispakStageWaitingPrint = 5;
    private const int DispakStageReadyIdle = 6;
    private const long DispakShortPoll = 1_000_000;
    private const long DispakLongPoll = 10_000_000;
    private int _dispakStage;
    private long _dispakActionAt;
    private int _dispakConsolePos;
    private int _dispakReadySearchStart;
    private bool _dispakHetSeen;

    private sealed class JobState
    {
        public int Index;
        public string Kind = "card";
        public int Unit;
        public string? Text;
        public bool AlreadyAttached;
        public string? Name;
        public bool Started;
        public bool Completed;
        public bool Failed;
        public long StartInstruction;
        public long EndInstruction;
        public int PrinterLineStart;
        public int PrinterLineEnd;
        public string? ErrorMessage;
    }

    public NativeOsBootSession(NativeDubnaBoot boot, NativeOsBootOptions? options = null,
        bool hasCardDeck = false, bool dispak = false, string? bootImageText = null,
        string? readyMarker = null, uint fallbackEntry = 8,
        HardwareClockBasis clockBasis = HardwareClockBasis.Book110,
        NativeOsDeviceTimingPreset deviceTimingPreset = NativeOsDeviceTimingPreset.Transcript,
        IReadOnlyList<(int Reader, string Text)>? paperTapes = null,
        MachineDeviceConfiguration? deviceConfiguration = null)
    {
        Boot = boot ?? throw new ArgumentNullException(nameof(boot));
        Machine = boot.Machine;
        _options = options ?? new NativeOsBootOptions();
        _deviceConfiguration = deviceConfiguration;
        ClockBasis = clockBasis;
        DeviceTimingPreset = deviceTimingPreset;
        if (_options.PrinterUnits is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(options), "PrinterUnits must be 0, 1 or 2.");
        _isDispak = dispak || boot.IsDispak;
        _bootImageText = bootImageText;
        _readyMarker = readyMarker;
        _fallbackEntry = fallbackEntry;
        _paperTapes = paperTapes ?? Array.Empty<(int Reader, string Text)>();
        // Compatibility seeds for callers using the constructor directly; Create
        // replaces them with the full configured queue after staging media.
        if (!_isDispak && hasCardDeck)
            _jobStates.Add(new JobState { Index = 0, Kind = "card", AlreadyAttached = true });
        if (_isDispak)
        {
            foreach (var tape in _paperTapes.Where(tape =>
                         tape.Reader == 0 && !string.IsNullOrWhiteSpace(tape.Text)))
                _jobStates.Add(new JobState
                {
                    Index = _jobStates.Count, Kind = "paperTape", Text = tape.Text,
                    AlreadyAttached = _jobStates.Count == 0
                });
        }
    }

    internal void SetJobs(IReadOnlyList<NativeJobSeed> seeds)
    {
        lock (_jobsGate)
        {
            _jobStates.Clear();
            foreach (var seed in seeds)
            {
                string kind = NormalizeJobKind(seed.Kind);
                if (kind == "card" && seed.Unit is < 0 or > 1)
                    throw new ArgumentOutOfRangeException(nameof(seeds), "Card job reader must be 0 or 1.");
                if (kind == "paperTape" && seed.Unit is < 0 or > 1)
                    throw new ArgumentOutOfRangeException(nameof(seeds), "Paper tape job reader must be 0 or 1.");
                _jobStates.Add(new JobState
                {
                    Index = _jobStates.Count,
                    Kind = kind,
                    Unit = seed.Unit,
                    Text = seed.Text,
                    AlreadyAttached = seed.AlreadyAttached,
                    Name = seed.Name
                });
            }
            Interlocked.Increment(ref _jobsRevision);
        }
    }

    /// <summary>Increments whenever the native job queue or a job state changes.</summary>
    public long JobsRevision => Interlocked.Read(ref _jobsRevision);

    /// <summary>Append a job to a live prepared session. Jobs are attached and
    /// started sequentially by the operator loop without rebooting the guest OS.</summary>
    public int EnqueueJob(NativeOsJobInput job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (string.IsNullOrWhiteSpace(job.Text))
            throw new ArgumentException("A native job requires staged input text.", nameof(job));
        string kind = NormalizeJobKind(job.Kind);
        if (_isDispak && kind != "paperTape")
            throw new ArgumentException("DISPAK native jobs must have kind 'paperTape'.", nameof(job));
        if (!_isDispak && kind != "card")
            throw new ArgumentException("OS Dubna native jobs must have kind 'card'.", nameof(job));
        if (job.Unit is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(job), "Native job reader must be 0 or 1.");
        lock (_jobsGate)
        {
            int index = _jobStates.Count;
            _jobStates.Add(new JobState
            {
                Index = index,
                Kind = kind,
                Unit = job.Unit,
                Text = job.Text,
                AlreadyAttached = false,
                Name = job.Name
            });
            if (kind == "card")
                _cardJobCompleted = false;
            Interlocked.Increment(ref _jobsRevision);
            return index;
        }
    }

    internal static string NormalizeJobKind(string? kind) =>
        (kind ?? "").Trim().ToLowerInvariant() switch
        {
            "card" or "vu" => "card",
            "papertape" or "paper-tape" or "tape" or "dispak" => "paperTape",
            _ => throw new ArgumentException("Native job kind must be 'card' or 'paperTape'.")
        };

    private static IReadOnlyList<NativeJobSeed> BuildJobSeeds(MachineJobConfiguration configuration,
        bool dispak, IReadOnlyList<(int Reader, string Text)> paperTapes)
    {
        var seeds = new List<NativeJobSeed>();
        if (!dispak)
        {
            var cardMedia = configuration.Devices?.Media.FirstOrDefault(entry =>
                string.Equals(entry.Kind, "card", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Kind, "vu", StringComparison.OrdinalIgnoreCase));
            if (cardMedia is not null)
                seeds.Add(new("card", cardMedia.Unit is >= 0 and <= 1 ? cardMedia.Unit : 0,
                    null, true, string.IsNullOrWhiteSpace(cardMedia.Role) ? Path.GetFileName(cardMedia.File) : cardMedia.Role));
        }
        else
        {
            foreach (var tape in paperTapes)
            {
                if (tape.Reader != 0 || string.IsNullOrWhiteSpace(tape.Text)) continue;
                seeds.Add(new("paperTape", 0, tape.Text, true, "paper-tape"));
            }
        }

        foreach (var job in configuration.Jobs)
        {
            string kind = NormalizeJobKind(job.Kind);
            if (dispak && kind != "paperTape")
                throw new ArgumentException("DISPAK native jobs must have kind 'paperTape'.");
            if (!dispak && kind != "card")
                throw new ArgumentException("OS Dubna native jobs must have kind 'card'.");
            string text = ReadNativeJobText(configuration.AssetDirectory, job);
            int unit = kind == "card" ? job.Unit : job.Reader;
            string name = string.IsNullOrWhiteSpace(job.Name) ? Path.GetFileName(job.File) : job.Name!;
            seeds.Add(new(kind, unit, text, false, name));
        }
        return seeds;
    }

    private static string ReadNativeJobText(string directory, MachineNativeJob job)
    {
        if (string.IsNullOrWhiteSpace(job.File))
            throw new ArgumentException("A native job requires a file.");
        string path = Path.GetFullPath(job.File, directory);
        if (RepositoryPaths.TryRoot is not null && !RepositoryPaths.IsInsideRepository(path))
            throw new ArgumentException("Native job files must stay inside the repository.");
        byte[] bytes = File.ReadAllBytes(path);
        if (!string.IsNullOrWhiteSpace(job.Sha256))
        {
            if (job.Sha256.Length != 64 || !job.Sha256.All(Uri.IsHexDigit))
                throw new ArgumentException("Native job SHA256 must be a 64-digit hexadecimal string.");
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(job.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Native job SHA256 mismatch.");
        }
        return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
    }

    /// <summary>Create a native session from an explicit machine configuration.</summary>
    public static NativeOsBootSession Create(MachineJobConfiguration configuration,
        NativeOsBootOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        bool dispak = string.Equals(configuration.NativeOs, "dispak", StringComparison.OrdinalIgnoreCase);
        bool drum25 = options?.Drum25 == true || configuration.Drum25;
        var executionModel = options?.ExecutionModel ?? MachineExecutionModel.Functional;
        var clockBasis = options?.ClockBasis ??
            HardwareSupervisorDefaults.ParseClockBasis(configuration.HardwareClockProfile);
        var devicePreset = options?.DeviceTimingPreset ??
            HardwareSupervisorDefaults.ParseDevicePreset(configuration.NativeOsDeviceProfile);
        var memory = configuration.MemoryConfiguration.ToLowerInvariant() switch
        {
            "extended512k" => Processor.Memory.MemoryConfiguration.Extended512K,
            // Native OS Dubna historically defaults to 128K when a job omits
            // memoryConfiguration (the DTO default is classical32k).
            "dubna128k" or "classical32k" => Processor.Memory.MemoryConfiguration.Dubna128K,
            _ => throw new ArgumentException("Native OS requires memoryConfiguration 'dubna128k' or 'extended512k'.")
        };
        var machine = memory == Processor.Memory.MemoryConfiguration.Extended512K
            ? new MachineCore(ProcessorProfile.Supervisor, memory)
            : MachineCore.CreateNativeDubna128K();
        if (dispak) machine.SupervisorIo!.ConfigureMgEs(true); // DISPAK expects ES-5017 on direction 4.
        if (executionModel == MachineExecutionModel.Hardware)
        {
            var speed = options?.Speed ?? configuration.ParseSpeed();
            long limit = options?.InstructionBudget > 0 ? options.InstructionBudget : configuration.InstructionLimit;
            var hardware = HardwareSupervisorDefaults.CreateNativeDubnaOs(speed, limit, clockBasis, devicePreset);
            machine.UseHardwareExecution(hardware.Timing!.Create());
        }
        var boot = new NativeDubnaBoot(machine, drum25, dispak)
        {
            Speed = options?.Speed ?? configuration.ParseSpeed()
        };
        ResolveDiscoveredMedia(configuration, options);
        boot.AttachMedia(configuration);
        IReadOnlyList<(int Reader, string Text)> paperTapes =
            configuration.Devices?.LoadPaperTapeTexts(configuration.AssetDirectory)
            ?? Array.Empty<(int Reader, string Text)>();
        var seeds = BuildJobSeeds(configuration, dispak, paperTapes).ToList();
        foreach (var job in options?.AdditionalJobs ?? Array.Empty<NativeOsJobInput>())
        {
            string kind = NormalizeJobKind(job.Kind);
            if (dispak && kind != "paperTape")
                throw new ArgumentException("DISPAK native jobs must have kind 'paperTape'.");
            if (!dispak && kind != "card")
                throw new ArgumentException("OS Dubna native jobs must have kind 'card'.");
            seeds.Add(new(kind, job.Unit, job.Text, false, job.Name));
        }
        bool card = seeds.Any(seed => seed.Kind == "card");
        NativeOsBootSession session;
        if (!dispak)
            session = new NativeOsBootSession(boot, options, card, clockBasis: clockBasis,
                deviceTimingPreset: devicePreset, paperTapes: paperTapes,
                deviceConfiguration: configuration.Devices);
        else
        {
            if (configuration.BootImage is null)
                throw new ArgumentException("Native OS 'dispak' requires an explicit bootImage (.b6) configuration.");
            if (string.IsNullOrWhiteSpace(configuration.ReadyMarker))
                throw new ArgumentException("Native OS 'dispak' requires an explicit readyMarker console string.");
            string bootText = System.Text.Encoding.UTF8.GetString(ReadBootImage(configuration));
            session = new NativeOsBootSession(boot, options, false, true, bootText,
                configuration.ReadyMarker, configuration.EntryAddress, clockBasis, devicePreset,
                paperTapes, configuration.Devices);
        }
        session.SetJobs(seeds);
        return session;
    }

    private static byte[] ReadBootImage(MachineJobConfiguration configuration)
    {
        var image = configuration.BootImage!;
        if (string.IsNullOrWhiteSpace(image.File))
            throw new ArgumentException("bootImage.file must be specified.");
        string path = Path.GetFullPath(image.File, configuration.AssetDirectory);
        if (RepositoryPaths.TryRoot is not null && !RepositoryPaths.IsInsideRepository(path))
            throw new ArgumentException("bootImage files must stay inside the repository.");
        byte[] bytes = File.ReadAllBytes(path);
        if (!string.IsNullOrWhiteSpace(image.Sha256))
        {
            if (image.Sha256.Length != 64 || !image.Sha256.All(Uri.IsHexDigit))
                throw new ArgumentException("bootImage.sha256 must be a 64-digit hexadecimal SHA256.");
            string actual = Convert.ToHexString(SHA256.HashData(bytes));
            if (!actual.Equals(image.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("bootImage SHA256 mismatch.");
        }
        return bytes;
    }

    public MachineCore Machine { get; }
    public NativeDubnaBoot Boot { get; }
    /// <summary>Effective hardware instruction clock basis selected for this session.</summary>
    public HardwareClockBasis ClockBasis { get; }
    /// <summary>Effective native OS hardware device timing preset selected for this session.</summary>
    public NativeOsDeviceTimingPreset DeviceTimingPreset { get; }
    public IReadOnlyList<MachineMediaResolution> MediaResolutions => Boot.MediaResolutions;
    public bool HasCardDeck
    {
        get { lock (_jobsGate) return !_isDispak && _jobStates.Any(job => job.Kind == "card"); }
    }
    public bool RunCardJob => !_isDispak && (_options.RunCardJob ?? HasCardDeck);
    public bool RunDispakJob
    {
        get
        {
            lock (_jobsGate)
                return _isDispak && HasAnyPaperTapeLocked();
        }
    }
    /// <summary>True after the guest OS reached its planner prompt and has not failed.</summary>
    public bool IsLive => _prepared && PlannerReached && Phase != NativeOsBootPhase.Failed;
    public bool AllJobsCompleted
    {
        get { lock (_jobsGate) return _jobStates.All(job => job.Completed); }
    }
    public IReadOnlyList<NativeOsJobResult> Jobs
    {
        get
        {
            lock (_jobsGate)
                return _jobStates.Select(job =>
                    new NativeOsJobResult(job.Index, job.Kind, job.Name, job.Started, job.Completed, job.Failed,
                        job.StartInstruction, job.EndInstruction, job.PrinterLineStart, job.PrinterLineEnd, job.ErrorMessage)).ToArray();
        }
    }
    public NativeOsBootPhase Phase { get; private set; } = NativeOsBootPhase.Idle;
    public long Instructions => _preparedInstructions + _totalInstructions;
    public LoadResult? LastResult => _lastResult;
    public bool PlannerReached { get; private set; }
    public bool CardJobStarted
    {
        get { lock (_jobsGate) return _cardJobStarted; }
    }
    public bool CardJobCompleted
    {
        get { lock (_jobsGate) return _cardJobCompleted; }
    }
    public bool DispakJobStarted
    {
        get { lock (_jobsGate) return _dispakJobStarted; }
    }
    public bool DispakJobCompleted
    {
        get
        {
            lock (_jobsGate)
                return _isDispak && HasCompletedAllPaperTapesLocked();
        }
    }
    public bool DispakPrinterCompleted
    {
        get
        {
            lock (_jobsGate)
                return _isDispak && HasCompletedAllPaperTapesLocked();
        }
    }

    private bool HasCompletedAllPaperTapesLocked()
    {
        bool any = false;
        foreach (var job in _jobStates)
        {
            if (job.Kind != "paperTape") continue;
            any = true;
            if (!job.Completed) return false;
        }
        return any;
    }

    private bool HasAnyPaperTapeLocked()
    {
        foreach (var job in _jobStates)
            if (job.Kind == "paperTape" && !string.IsNullOrWhiteSpace(job.Text)) return true;
        return false;
    }

    private int CurrentJobIndex
    {
        get { lock (_jobsGate) return _currentJobIndex; }
    }

    /// <summary>KOI-7 rendering of the operator console (parallel Consul for Dubna, serial tty1 for DISPAK).</summary>
    public string ConsoleText => _isDispak ? Boot.SerialText : Boot.ConsoleText;
    public bool IsDispak => _isDispak;
    /// <summary>KOI-7 rendering of the serial terminal stream.</summary>
    public string SerialText => Boot.SerialText;
    /// <summary>Decoded printer listings captured from АЦПУ unit 0.</summary>
    public IReadOnlyList<string> PrinterLines => Boot.PrinterLines;
    public bool DrumsAttached => Boot.DrumsAttached;
    public bool DisksAttached => Boot.DisksAttached;

    /// <summary>Run the deterministic host/operator boot sequence up to the dispatcher.</summary>
    public IReadOnlyList<NativeOsBootStep> Prepare(Action<NativeOsBootProgress>? progress = null)
    {
        if (_prepared) return _completedSteps;
        _completedSteps.Clear();
        if (_isDispak) return PrepareDispak(progress);

        Phase = NativeOsBootPhase.PowerOn;
        progress?.Invoke(new(Phase, 0, "power-on"));
        Boot.PowerOn();
        _completedSteps.Add(new("power-on", true, false, 0, Machine.Cpu.K, null));

        Phase = NativeOsBootPhase.ClearPageZero;
        progress?.Invoke(new(Phase, 0, "clear-page-zero"));
        var clear = Boot.ClearPageZero();
        _preparedInstructions += clear.Instructions;
        _completedSteps.Add(ToStep("clear-page-zero", clear));

        Phase = NativeOsBootPhase.Program9;
        progress?.Invoke(new(Phase, _preparedInstructions, "program-9"));
        var program9 = Boot.RunProgram9();
        _preparedInstructions += program9.Instructions;
        _completedSteps.Add(ToStep("program-9", program9));

        Phase = NativeOsBootPhase.Dispatcher;
        progress?.Invoke(new(Phase, _preparedInstructions, "dispatcher"));
        Boot.LoadSwitchRegisters();
        Boot.PatchDiscChecksum();
        Boot.StartDispatcher();
        Boot.ConfigureConsole(_options.SerialPeriodTicks, _options.TimerPeriodTicks);
        // reference functional instruction-count calibration. Large card decks
        // (for example the Dhrystone OS job) overrun the OS Dubna card driver at
        // the original 2,500-tick cadence with "ОШ ВУ К0"; 5,000 keeps the short
        // hello deck working and lets long decks finish.
        Machine.SupervisorIo!.CompletionDelayTicks = 20;
        Machine.SupervisorIo.CardColumnTicks = 5_000;
        if (_options.PrinterUnits > 0)
        {
            Boot.ConfigurePrinter(0);
            if (_options.PrinterUnits > 1) Boot.ConfigurePrinter(1);
            Machine.SupervisorIo.PrinterPulseTicks = _options.PrinterPulseTicks;
            Machine.SupervisorIo.PrinterZeroTicks = _options.PrinterZeroTicks;
            Machine.SupervisorIo.PrinterSlowStartTicks = 100_000;
            Machine.SupervisorIo.PrinterFastStartTicks = 1_000;
        }
        _deviceConfiguration?.ConfigurePeripherals(Machine.SupervisorIo!, Machine.ExecutionModel,
            includeClocks: false);
        _completedSteps.Add(new("dispatcher", true, false, 0, Machine.Cpu.K, null));
        EnsureFirstJobAttached();

        _prepared = true;
        Phase = NativeOsBootPhase.Operator;
        progress?.Invoke(new(Phase, _preparedInstructions, "operator"));
        return _completedSteps;
    }

    private void EnsureFirstJobAttached()
    {
        bool exists;
        lock (_jobsGate) exists = _jobStates.Count > 0;
        if (exists) EnsureJobAttached(0);
    }

    private void EnsureJobAttached(int index)
    {
        string kind;
        int unit;
        string? text;
        bool alreadyAttached;
        lock (_jobsGate)
        {
            if (index < 0 || index >= _jobStates.Count)
                throw new ArgumentOutOfRangeException(nameof(index), "Native job index is out of range.");
            var job = _jobStates[index];
            alreadyAttached = job.AlreadyAttached;
            kind = job.Kind;
            unit = job.Unit;
            text = job.Text;
        }
        if (alreadyAttached) return;
        if (string.IsNullOrEmpty(text))
            throw new InvalidOperationException("A native job has no staged input text.");
        if (kind == "card")
            Machine.SupervisorIo!.AttachCardDeck(unit, text);
        else
            Machine.SupervisorIo!.AttachPaperTapeText(0, text);
        lock (_jobsGate)
        {
            if (index < _jobStates.Count) _jobStates[index].AlreadyAttached = true;
        }
    }

    private void BeginJob(int index, long instruction, int consoleLength)
    {
        int printerLinesStart = PrinterLines.Count;
        lock (_jobsGate)
        {
            if (index < 0 || index >= _jobStates.Count)
                throw new ArgumentOutOfRangeException(nameof(index), "Native job index is out of range.");
            var job = _jobStates[index];
            _currentJobIndex = index;
            _currentJob = job;
            job.Started = true;
            job.StartInstruction = instruction;
            job.PrinterLineStart = printerLinesStart;
            job.EndInstruction = instruction;
            job.PrinterLineEnd = printerLinesStart;
            if (job.Kind == "card") _cardJobStarted = true;
            else _dispakJobStarted = true;
            Interlocked.Increment(ref _jobsRevision);
        }
        _jobConsoleStart = consoleLength;
        _printerLinesSeen = printerLinesStart;
        _printerJobEnded = false;
    }

    private void CompleteJob(long instruction, bool failed = false, string? error = null)
    {
        lock (_jobsGate)
        {
            var job = _currentJob;
            if (job is null) return;
            job.Completed = !failed;
            job.Failed = failed;
            job.EndInstruction = instruction;
            job.PrinterLineEnd = PrinterLines.Count;
            job.ErrorMessage = error;
            _currentJob = null;
            if (failed)
            {
                if (job.Kind == "card") _cardJobCompleted = false;
                Phase = NativeOsBootPhase.Failed;
            }
            Interlocked.Increment(ref _jobsRevision);
        }
    }

    private int FindNextDispakJobIndex(int currentIndex)
    {
        lock (_jobsGate)
        {
            int nextIndex = currentIndex + 1;
            if (nextIndex < 0 || nextIndex >= _jobStates.Count) return -1;
            var job = _jobStates[nextIndex];
            if (job.Kind == "paperTape" && !job.Started && !string.IsNullOrWhiteSpace(job.Text))
                return nextIndex;
            return -1;
        }
    }

    private void SetCardJobCompleted(bool completed)
    {
        lock (_jobsGate) _cardJobCompleted = completed;
    }

    private void UpdatePrinterJobEnded()
    {
        if (PrinterLines.Count == _printerLinesSeen) return;
        for (int i = _printerLinesSeen; i < PrinterLines.Count; i++)
            _printerJobEnded |= PrinterLines[i].Contains("\u0417A\u0414A\u0427\u0418", StringComparison.Ordinal);
        _printerLinesSeen = PrinterLines.Count;
    }

    private IReadOnlyList<NativeOsBootStep> PrepareDispak(Action<NativeOsBootProgress>? progress)
    {
        Phase = NativeOsBootPhase.PowerOn;
        progress?.Invoke(new(Phase, 0, "power-on"));
        Boot.PowerOn();
        _completedSteps.Add(new("power-on", true, false, 0, Machine.Cpu.K, null));

        Phase = NativeOsBootPhase.ClearPageZero;
        progress?.Invoke(new(Phase, 0, "clear-page-zero"));
        var clear = Boot.ClearPageZero();
        _preparedInstructions += clear.Instructions;
        _completedSteps.Add(ToStep("clear-page-zero", clear));

        Phase = NativeOsBootPhase.BootImage;
        progress?.Invoke(new(Phase, _preparedInstructions, "boot-image"));
        if (_bootImageText is null)
            throw new InvalidOperationException("DISPAK boot image text is not loaded.");
        var loaded = Boot.LoadB6Image(_bootImageText);
        uint entry = loaded.StartAddress ?? _fallbackEntry;
        Machine.Cpu.StartAt(entry);
        _completedSteps.Add(new("boot-image", true, false, 0, entry, null));

        Boot.ConfigureConsole(_options.SerialPeriodTicks, _options.TimerPeriodTicks, parallelConsole: false);
        Machine.SupervisorIo!.CompletionDelayTicks = 20;
        Machine.SupervisorIo.CardColumnTicks = 5_000;
        foreach (var tape in _paperTapes)
            Machine.SupervisorIo.AttachPaperTapeText(tape.Reader, tape.Text);
        EnsureFirstJobAttached();
        if (_options.PrinterUnits > 0)
        {
            Boot.ConfigurePrinter(0);
            if (_options.PrinterUnits > 1) Boot.ConfigurePrinter(1);
            Machine.SupervisorIo.PrinterPulseTicks = _options.PrinterPulseTicks;
            Machine.SupervisorIo.PrinterZeroTicks = _options.PrinterZeroTicks;
            Machine.SupervisorIo.PrinterSlowStartTicks = 100_000;
            Machine.SupervisorIo.PrinterFastStartTicks = 1_000;
        }
        _deviceConfiguration?.ConfigurePeripherals(Machine.SupervisorIo!, Machine.ExecutionModel,
            includeClocks: false);

        _prepared = true;
        Phase = NativeOsBootPhase.Operator;
        progress?.Invoke(new(Phase, _preparedInstructions, "dispак-boot"));
        return _completedSteps;
    }

    /// <summary>
    /// Run the operator dialog. Stops at the planner unless a card job is requested,
    /// in which case it sends the reference <c>A1P</c> / <c>01В</c> orders and waits
    /// for the job end marker or the budget.
    /// </summary>
    public LoadResult RunOperator(long instructionBudget = 0,
        Action<NativeOsBootProgress>? progress = null)
    {
        if (!_prepared) throw new InvalidOperationException("Prepare() must run before the operator phase.");
        if (Phase == NativeOsBootPhase.Failed)
            return LoadResult.Failed(_lastResult?.ErrorMessage ?? "Native OS session has failed.",
                Machine.Cpu.K, Instructions);
        if (_isDispak) return RunDispakOperator(instructionBudget, progress);
        long budget = instructionBudget > 0 ? instructionBudget : _options.InstructionBudget;
        if (budget <= 0) budget = DefaultInstructionBudget;
        long startTotal = _totalInstructions;
        long total = startTotal;
        long sentAt = total;
        int idleChunks = 0;
        LoadResult last = LoadResult.Halt(Machine.Cpu.K, 0);
        Phase = NativeOsBootPhase.Operator;

        while (total - startTotal < budget)
        {
            long chunk = Math.Min(_options.ChunkInstructions, budget - (total - startTotal));
            last = RunChunk(chunk);
            total += last.Instructions;
            _totalInstructions = total;
            _lastResult = last;
            idleChunks = last.Instructions == 0 ? idleChunks + 1 : 0;

            if (last.ErrorMessage is not null)
            {
                CompleteJob(_preparedInstructions + total, failed: true, last.ErrorMessage);
                Phase = NativeOsBootPhase.Failed;
                break;
            }
            if (idleChunks >= _options.IdleChunkLimit)
            {
                Phase = NativeOsBootPhase.Completed;
                break;
            }
            // The card-order path stops at the VU/display handshake. Treat that
            // stop as the end of the attempt, as the reference probe does, instead
            // of spinning through the remaining timeout budget.
            if (_operatorState == 5 && last.Stopped)
            {
                Phase = NativeOsBootPhase.Completed;
                break;
            }
            if (AdvanceOperator(total, ref sentAt, progress))
                break;

            progress?.Invoke(new(Phase, _preparedInstructions + total, StateName()));
        }

        _totalInstructions = total;
        if (Phase != NativeOsBootPhase.Failed && Phase != NativeOsBootPhase.Completed &&
            Phase != NativeOsBootPhase.Planner)
            Phase = total - startTotal >= budget ? NativeOsBootPhase.Completed : Phase;
        progress?.Invoke(new(Phase, Instructions, StateName(),
            PlannerReached ? null : "planner prompt was not reached"));
        return last;
    }

    private LoadResult RunDispakOperator(long instructionBudget,
        Action<NativeOsBootProgress>? progress)
    {
        long budget = instructionBudget > 0 ? instructionBudget : _options.InstructionBudget;
        if (budget <= 0) budget = DefaultInstructionBudget;
        string marker = _readyMarker ?? throw new InvalidOperationException("DISPAK ready marker is not configured.");
        long startTotal = _totalInstructions;
        long total = startTotal;
        int idleChunks = 0;
        LoadResult last = LoadResult.Halt(Machine.Cpu.K, 0);
        Phase = NativeOsBootPhase.Operator;
        var io = Machine.SupervisorIo!;
        while (total - startTotal < budget)
        {
            long now = _preparedInstructions + total;
            if (_dispakStage == DispakStageReadyIdle)
            {
                int pending = FindNextDispakJobIndex(CurrentJobIndex);
                if (pending < 0)
                {
                    Phase = DispakJobCompleted ? NativeOsBootPhase.Completed : NativeOsBootPhase.Planner;
                    break;
                }
                StartDispakJob(pending, now, PeekDispakConsole().Length, progress);
                continue;
            }
            long chunk = Math.Min(_options.ChunkInstructions, budget - (total - startTotal));
            last = RunChunk(chunk);
            total += last.Instructions;
            _totalInstructions = total;
            _lastResult = last;
            idleChunks = last.Instructions == 0 ? idleChunks + 1 : 0;
            now = _preparedInstructions + total;
            if (last.ErrorMessage is not null)
            {
                CompleteJob(now, failed: true, last.ErrorMessage);
                Phase = NativeOsBootPhase.Failed;
                break;
            }
            string console = PeekDispakConsole();
            if (_dispakStage == DispakStageWaitingReady)
            {
                int markerIndex = console.Length > _dispakReadySearchStart
                    ? console.IndexOf(marker, _dispakReadySearchStart, StringComparison.Ordinal) : -1;
                if (markerIndex >= 0 && console.IndexOf('\n', markerIndex) >= 0)
                {
                    if (!PlannerReached)
                    {
                        PlannerReached = true;
                        Phase = NativeOsBootPhase.Planner;
                    }
                    int nextIndex = FindNextDispakJobIndex(CurrentJobIndex);
                    if (nextIndex >= 0)
                    {
                        StartDispakJob(nextIndex, now, console.Length, progress);
                    }
                    else
                    {
                        _dispakReadySearchStart = console.Length;
                        _dispakConsolePos = console.Length;
                        _dispakStage = DispakStageReadyIdle;
                        Phase = DispakJobCompleted ? NativeOsBootPhase.Completed : NativeOsBootPhase.Planner;
                        break;
                    }
                }
            }
            else if (_dispakStage == DispakStageWaitingJobMarker)
            {
                if (ContainsDispakJobMarker(ConsoleSegment(console)))
                {
                    _dispakActionAt = now + DispakLongPoll;
                    _dispakStage = DispakStageWaitingOnlDelay;
                    progress?.Invoke(new(NativeOsBootPhase.Operator, now, "dispak-job-ended"));
                }
                else if (now >= _dispakActionAt && io.IsSerialIdle)
                {
                    io.ReceiveSerial(1, new byte[] { 87, 67, 80, 80, 3 }); // WCPP + ETX
                    _dispakActionAt = now + DispakLongPoll;
                }
            }
            else if (_dispakStage == DispakStageWaitingOnlDelay)
            {
                if (now >= _dispakActionAt)
                {
                    DispakPanelRequest(8, 1); // ONL A0: bring the printer online
                    _dispakConsolePos = console.Length;
                    _dispakStage = DispakStageWaitingPrinterOnline;
                }
            }
            else if (_dispakStage == DispakStageWaitingPrinterOnline)
            {
                if (ContainsDispakResponseLine(console, _dispakConsolePos, "ECT"))
                {
                    _dispakActionAt = now + DispakShortPoll;
                    _dispakStage = DispakStageWaitingHombDelay;
                }
            }
            else if (_dispakStage == DispakStageWaitingHombDelay)
            {
                if (now >= _dispakActionAt && io.IsSerialIdle)
                {
                    io.ReceiveSerial(1, new byte[] { 72, 79, 77, 66, 3 }); // HOMB + ETX
                    _dispakConsolePos = console.Length;
                    _dispakActionAt = now + DispakLongPoll;
                    _dispakStage = DispakStageWaitingPrint;
                }
            }
            else if (_dispakStage == DispakStageWaitingPrint)
            {
                string added = console.Length >= _dispakConsolePos ? console[_dispakConsolePos..] : console;
                if (ContainsStandaloneHet(added)) _dispakHetSeen = true;
                if (_dispakHetSeen && (_options.PrinterUnits == 0 || DispakPrinterJobFinished()))
                {
                    CompleteJob(now);
                    int nextIndex = FindNextDispakJobIndex(CurrentJobIndex);
                    _dispakConsolePos = console.Length;
                    _dispakHetSeen = false;
                    // The guest is back at its ready dialog. Start the next queued
                    // job (or a later live EnqueueJob) on the SAME ready instance
                    // without waiting for another cold-boot ready banner.
                    _dispakStage = DispakStageReadyIdle;
                    if (nextIndex >= 0)
                    {
                        Phase = NativeOsBootPhase.Operator;
                        progress?.Invoke(new(NativeOsBootPhase.Operator, now, "dispak-job-printed"));
                        continue;
                    }
                    Phase = NativeOsBootPhase.Completed;
                    progress?.Invoke(new(Phase, now, "dispak-printed"));
                    break;
                }
                else
                {
                    bool active = added.Contains("A0", StringComparison.Ordinal);
                    if (!_dispakHetSeen && (active || now >= _dispakActionAt) && io.IsSerialIdle)
                    {
                        io.ReceiveSerial(1, new byte[] { 72, 79, 77, 66, 3 }); // HOMB + ETX
                        _dispakConsolePos = console.Length;
                        _dispakActionAt = now + DispakLongPoll;
                    }
                }
            }
            if (idleChunks >= _options.IdleChunkLimit)
            {
                Phase = NativeOsBootPhase.Completed;
                break;
            }
            if (last.Stopped)
            {
                Phase = NativeOsBootPhase.Completed;
                break;
            }
            if (_dispakStage != DispakStageWaitingReady)
                progress?.Invoke(new(NativeOsBootPhase.Operator, now, "dispak-job"));
        }
        _totalInstructions = total;
        if (Phase != NativeOsBootPhase.Failed && Phase != NativeOsBootPhase.Planner &&
            Phase != NativeOsBootPhase.Completed)
            Phase = total - startTotal >= budget ? NativeOsBootPhase.Completed : Phase;
        if (!RunDispakJob && Phase == NativeOsBootPhase.Operator && !PlannerReached)
            Phase = NativeOsBootPhase.Completed;
        progress?.Invoke(new(Phase, Instructions,
            PlannerReached ? "dispak-ready" : "dispak-boot",
            PlannerReached ? null : "DISPAK ready marker was not reached"));
        return last;
    }

    private void StartDispakJob(int index, long now, int consoleLength,
        Action<NativeOsBootProgress>? progress)
    {
        EnsureJobAttached(index);
        BeginJob(index, now, consoleLength);
        _dispakConsolePos = consoleLength;
        _dispakHetSeen = false;
        DispakPanelRequest(1, 8); // FS8: read the prepared job tape
        _dispakActionAt = now + DispakShortPoll;
        _dispakStage = DispakStageWaitingJobMarker;
        Phase = NativeOsBootPhase.Operator;
        progress?.Invoke(new(NativeOsBootPhase.Operator, now, "dispak-job"));
    }

    private string PeekDispakConsole()
    {
        var bytes = Boot.SerialBytes;
        if (_decodedDispakBytes < bytes.Count)
        {
            for (; _decodedDispakBytes < bytes.Count; _decodedDispakBytes++)
                _dispakConsoleBuilder.Append(CosyCodec.Koi7ToUnicode((byte)(bytes[_decodedDispakBytes] & 0x7F)));
            _dispakConsoleSnapshot = _dispakConsoleBuilder.ToString();
        }
        return _dispakConsoleSnapshot;
    }

    private void DispakPanelRequest(ulong selector, ulong parameter, ulong auxiliary = 0)
    {
        var memory = Machine.MappedMemory ?? throw new InvalidOperationException("DISPAK requires mapped memory.");
        memory.SetPanel(6, MemoryWord50.Form(new Word48(selector), true, true));
        memory.SetPanel(5, MemoryWord50.Form(new Word48(parameter), true, true));
        memory.SetPanel(4, MemoryWord50.Form(new Word48(auxiliary), true, true));
        Machine.SupervisorIo!.RaiseInterrupts(SupervisorIoController.PanelRequestInterrupt);
    }

    private static bool ContainsDispakJobMarker(string console) =>
        console.Contains("KЗ(", StringComparison.Ordinal) ||
        console.Contains("КЗ(", StringComparison.Ordinal) ||
        console.Contains("K3(", StringComparison.Ordinal) ||
        console.Contains("К3(", StringComparison.Ordinal);

    private static bool ContainsDispakResponseLine(string console, int start, string token)
    {
        string added = console.Length >= start ? console[start..] : console;
        int index = added.IndexOf(token, StringComparison.Ordinal);
        return index >= 0 && added.IndexOf('\n', index) >= 0;
    }

    private bool DispakPrinterJobFinished()
    {
        UpdatePrinterJobEnded();
        return _printerJobEnded;
    }

    private static bool ContainsStandaloneHet(string console)
    {
        foreach (string raw in console.Split('\n'))
        {
            var builder = new StringBuilder(raw.Length);
            foreach (char value in raw)
                if (value >= ' ' && value != '\x7f') builder.Append(value);
            string line = builder.ToString().Trim();
            if (line is "HET" or "НЕТ") return true;
        }
        return false;
    }

    private bool AdvanceOperator(long total, ref long sentAt, Action<NativeOsBootProgress>? progress)
    {
        string console = PeekConsole();
        if (_operatorState == NativeOsOperatorState.OperatorIdle)
        {
            if (TryStartNextCardJob(total, console, ref sentAt, progress)) return false;
            Phase = CardJobCompleted ? NativeOsBootPhase.Completed : NativeOsBootPhase.Planner;
            return true;
        }
        switch (_operatorState)
        {
            case 0 when console.Contains("W23", StringComparison.Ordinal):
                Boot.TypeConsoleLine("");
                sentAt = total;
                _operatorState = 1;
                progress?.Invoke(new(NativeOsBootPhase.Operator, _preparedInstructions + total, "catalog-done"));
                break;
            case 1 when console.Contains("!!!", StringComparison.Ordinal)
                        || total - sentAt > _options.ResponseTimeoutInstructions:
                Boot.TypeConsoleLine(_options.DateLine);
                sentAt = total;
                _operatorState = 2;
                break;
            case 2 when console.Contains("04/04/89", StringComparison.Ordinal)
                        || total - sentAt > _options.ResponseTimeoutInstructions:
                Boot.TypeConsoleLine(_options.OfflineLine);
                sentAt = total;
                _operatorState = 3;
                break;
            case 3 when console.Contains("ПЛАНИРОВЩИК", StringComparison.Ordinal):
                Boot.SetPlannerSwitches();
                PlannerReached = true;
                progress?.Invoke(new(NativeOsBootPhase.Planner, _preparedInstructions + total, "planner"));
                if (!RunCardJob || !TryStartNextCardJob(total, console, ref sentAt, progress))
                {
                    _operatorState = NativeOsOperatorState.OperatorIdle;
                    if (CardJobCompleted) Phase = NativeOsBootPhase.Completed;
                    else Phase = NativeOsBootPhase.Planner;
                    return true;
                }
                break;
            case 3 when total - sentAt > _options.PlannerTimeoutInstructions:
                // The guest never printed the planner prompt; do not claim it did.
                Phase = NativeOsBootPhase.Failed;
                return true;
            case 4 when (ConsoleSegment(console).Contains("А1Р", StringComparison.Ordinal) &&
                         Boot.Machine.SupervisorIo!.IsConsoleInputIdle)
                        || total - sentAt > _options.ResponseTimeoutInstructions:
                Boot.TypeConsoleLine(_options.CardJobLine);
                sentAt = total;
                _operatorState = 5;
                Phase = NativeOsBootPhase.CardJob;
                progress?.Invoke(new(NativeOsBootPhase.CardJob, _preparedInstructions + total, "card-job"));
                break;
            case 5 when CardJobFinished(console):
                CompleteJob(_preparedInstructions + total);
                if (TryStartNextCardJob(total, console, ref sentAt, progress)) return false;
                SetCardJobCompleted(true);
                _operatorState = NativeOsOperatorState.OperatorIdle;
                Phase = NativeOsBootPhase.Completed;
                return true;
            case 5 when total - sentAt > _options.CardJobTimeoutInstructions:
                CompleteJob(_preparedInstructions + total, failed: true, "Card job timed out.");
                _operatorState = NativeOsOperatorState.OperatorIdle;
                return true;
        }
        return false;
    }

    private bool TryStartNextCardJob(long total, string console, ref long sentAt,
        Action<NativeOsBootProgress>? progress)
    {
        int nextIndex = -1;
        lock (_jobsGate)
        {
            int candidate = _currentJobIndex + 1;
            if (candidate >= 0 && candidate < _jobStates.Count && _jobStates[candidate].Kind == "card" &&
                !_jobStates[candidate].Started)
                nextIndex = candidate;
        }
        if (nextIndex < 0) return false;
        EnsureJobAttached(nextIndex);
        long now = _preparedInstructions + total;
        BeginJob(nextIndex, now, console.Length);
        Boot.TypeConsoleLine(_options.PrinterReadyLine);
        sentAt = total;
        _operatorState = 4;
        Phase = NativeOsBootPhase.CardJob;
        progress?.Invoke(new(NativeOsBootPhase.CardJob, now, "card-job"));
        return true;
    }

    private string ConsoleSegment(string console) =>
        console.Length > _jobConsoleStart ? console[_jobConsoleStart..] : "";

    private bool CardJobFinished(string console)
    {
        UpdatePrinterJobEnded();
        // The task-start console line (0400-КШ01-...) precedes the buffered listing;
        // wait for the guest job-end marker as well, not just task start.
        return _printerJobEnded && ConsoleSegment(console).Contains("КШ01", StringComparison.Ordinal);
    }

    /// <summary>Decode only new console bytes. The operator state machine runs after
    /// every chunk; re-decoding the whole stream each time is quadratic.</summary>
    private string PeekConsole()
    {
        var bytes = Boot.ConsoleBytes;
        if (_decodedConsoleBytes < bytes.Count)
        {
            for (; _decodedConsoleBytes < bytes.Count; _decodedConsoleBytes++)
                _consoleBuilder.Append(CosyCodec.Koi7ToUnicode((byte)(bytes[_decodedConsoleBytes] & 0x7F)));
            _consoleSnapshot = _consoleBuilder.ToString();
        }
        return _consoleSnapshot;
    }

    /// <summary>Resolve a configuration's media relative to its directory first;
    /// if that path is absent, accept the same basename from the configured
    /// pristine OS media root. Filenames still come exclusively from the JSON.</summary>
    private static void ResolveDiscoveredMedia(MachineJobConfiguration configuration,
        NativeOsBootOptions? options = null)
    {
        var media = configuration.Devices?.Media;
        if (media is null) return;
        bool dispak = string.Equals(configuration.NativeOs, "dispak", StringComparison.OrdinalIgnoreCase);
        string? root = dispak
            ? NativeDubnaBoot.FindDispakMediaDirectory(options?.DispakMediaDirectory)
            : NativeDubnaBoot.FindOsDubnaMediaDirectory(options?.OsDubnaMediaDirectory);
        if (root is null) return;
        foreach (var entry in media)
        {
            if (string.IsNullOrWhiteSpace(entry.File)) continue;
            string resolved = Path.GetFullPath(entry.File, configuration.AssetDirectory);
            if (File.Exists(resolved)) continue;
            string candidate = Path.GetFullPath(Path.Combine(root, Path.GetFileName(entry.File)));
            if (File.Exists(candidate)) entry.File = candidate;
        }
    }

    private LoadResult RunChunk(long instructionLimit)
    {
        try
        {
            return Machine.RunInstructions(instructionLimit, _options.Speed, collectStatistics: false)
                .Outcome;
        }
        catch (ProcessorException error)
        {
            return LoadResult.Failed(error.Message, Machine.Cpu.K, 0);
        }
        catch (SupervisorHaltException error)
        {
            return LoadResult.Failed($"Supervisor stop signal 0{error.Signal:X}", Machine.Cpu.K, 0);
        }
    }

    private string StateName() => _operatorState switch
    {
        0 => "catalog",
        1 => "banner",
        2 => "date",
        3 => "planner",
        4 => "printer-ready",
        5 => "card-job",
        _ => "operator",
    };

    private static NativeOsBootStep ToStep(string name, LoadResult result) =>
        new(name, result.Stopped, result.LimitExceeded, result.Instructions, result.K, result.ErrorMessage);
}
