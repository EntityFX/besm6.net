using Besm6.Session.Protocol;
using Besm6.Runtime;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Encoding;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

namespace Besm6.Session.Worker;

public sealed partial class WorkerSession
{
    private bool _standalone;
    private bool _hardwareDub;
    private bool _hostedDubDevices = true;
    private NativeOsBootSession? _nativeOsBoot;
    private WorkerCommand? _machineCommand;
    private bool _keepOsReady;
    private bool _jobsClosed;
    private bool _keepOsReadyIdle;
    private ExecutionStatistics? _standaloneStatistics;
    private bool _decodeMemory = true;

    private (MachineCore Machine, DubnaLoader Loader) CreateHardwareSupervisorSession(
        WorkerCommand command, ExecutionSpeed speed, bool hostedServices = false)
    {
        var machine = hostedServices
            ? HardwareSupervisorDefaults.CreateHostedHardwareMachine(speed, command.InstructionLimit)
            : HardwareSupervisorDefaults.Create(speed, command.InstructionLimit).CreateMachine(MachineExecutionModel.Hardware);
        var config = Config.Load(Path.Combine(AppContext.BaseDirectory, "besm6.json"));
        config.Speed = speed;
        config.DefaultLimit = command.InstructionLimit;
        config.GuestClock = command.GuestClock;
        config.SupervisorHostedServices = hostedServices;
        config.Tapes = Path.Combine(AppContext.BaseDirectory, "tapes");
        config.Disk = Path.Combine(_directory, "disk.bin");
        config.Drum = Path.Combine(_directory, "drum.bin");
        var assets = MachineFactory.ValidateRuntimeAssets(config);
        var loader = MachineFactory.CreateLoader(config, machine, assets);
        loader.InstructionLimit = command.InstructionLimit;
        loader.CollectStatistics = command.Statistics;
        loader.WallClockLimitMs = command.WallClockLimitMs;
        loader.HostFileDirectory = _directory;
        return (machine, loader);
    }

    private async Task StartStandaloneAsync(WorkerCommand command)
    {
        string source = await File.ReadAllTextAsync(command.JobPath!);
        if (!source.TrimStart().StartsWith('{'))
            throw new InvalidDataException("Supervisor requires a machine .json configuration, not a .dub job. Select Dubna for .dub, or use Editor > Machine JSON template.");
        var configuration = MachineJobConfiguration.Load(command.JobPath!);
        foreach (string file in (configuration.Devices?.DiskImages.Select(image => image.File) ?? [])
            .Concat(configuration.Devices?.PaperTapes.Select(tape => tape.File) ?? [])
            .Concat(configuration.Jobs.Select(job => job.File)))
        {
            if (!IsSessionMedia(file))
                throw new InvalidDataException("Machine attachments must use uploaded session media-<id>.bin files.");
        }
        bool osBoot = command.MachineModel is "os-boot" or "native-boot" ||
            (configuration.NativeOs is not null && command.MachineModel is "native" or "supervisor-hardware");
        string? osMediaDirectory = null, dispakMediaDirectory = null;
        if (osBoot)
        {
            if (_debug)
                throw new InvalidDataException("Native OS Dubna cold boot runs in full mode; step debugging is not available.");
            var webConfig = Config.Load(Path.Combine(AppContext.BaseDirectory, "besm6.json"));
            osMediaDirectory = ConfiguredMediaDirectory(webConfig, webConfig.OsDubnaImages);
            dispakMediaDirectory = ConfiguredMediaDirectory(webConfig, webConfig.DispakImages);
            foreach (string file in configuration.Devices?.Media.Select(media => media.File) ?? [])
                if (!IsAllowedNativeMedia(file, osMediaDirectory, dispakMediaDirectory))
                    throw new InvalidDataException("Native OS boot media must be uploaded session media-<id>.bin files or images from the configured OS media directory.");
        }
        _standalone = true; _machineCommand = command; _standaloneStatistics = null; _loader = null;
        _standaloneConfiguration = configuration;
        _standaloneMounts = [];
        _nativeOsBoot = null;
        if (osBoot)
        {
            ExecutionSpeedNames.TryParse(command.Speed ?? configuration.Speed, out var speed);
            var executionModel = ResolveNativeOsExecutionModel(command.MachineModel, configuration);
            _nativeOsBoot = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
            {
                Speed = speed,
                ExecutionModel = executionModel,
                OsDubnaMediaDirectory = osMediaDirectory,
                DispakMediaDirectory = dispakMediaDirectory,
                InstructionBudget = command.InstructionLimit > 0
                    ? command.InstructionLimit
                    : NativeOsBootSession.DefaultInstructionBudget,
            });
            _machine = _nativeOsBoot.Machine;
            AttachJitHook(command);
            AttachDeviceSinks();
            await SendPeripheralProfileAsync(CreateStandaloneProfile(command.MachineModel, configuration,
                nativeOs: true, dispak: _nativeOsBoot.IsDispak));
            _nativeOsBoot.Prepare();
            _standaloneMounts = BuildStandaloneStorage().Mounts;
            await SendNativeOsJobsAsync();
            await SendStateAsync("Running");
            StartExecution();
            return;
        }
        _machine = configuration.CreateMachine(command.MachineModel is "supervisor-hardware" or "native" ? MachineExecutionModel.Hardware : MachineExecutionModel.Functional);
        AttachJitHook(command);
        AttachDeviceSinks();
        _standaloneMounts = BuildStandaloneStorage().Mounts;
        await SendPeripheralProfileAsync(CreateStandaloneProfile(command.MachineModel, configuration,
            nativeOs: false, dispak: false));
        if (_debug) { _resume.Reset(); await SendSnapshotAsync(); await SendStateAsync("Paused"); }
        else { await SendStateAsync("Running"); StartExecution(); }
    }

    /// <summary>Resolve the execution owner for a native-OS Web run: explicit
    /// hardware machine models win, otherwise the configuration selects it.</summary>
    public static MachineExecutionModel ResolveNativeOsExecutionModel(string? machineModel,
        MachineJobConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return machineModel is "native" or "supervisor-hardware"
            ? MachineExecutionModel.Hardware
            : configuration.ParseExecutionModel();
    }

    private static bool IsSessionMedia(string file) =>
        file == Path.GetFileName(file) && file.StartsWith("media-", StringComparison.Ordinal)
        && file.EndsWith(".bin", StringComparison.Ordinal)
        && Guid.TryParseExact(file[6..^4], "N", out _);

    /// <summary>Uploaded session media, or a basename that exists in the configured
    /// pristine OS media directory. Arbitrary host paths are rejected.</summary>
    private static string? ConfiguredMediaDirectory(Config config, string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : config.ResolvePath(value);

    private static bool IsAllowedNativeMedia(string file, string? osMediaDirectory, string? dispakMediaDirectory)
    {
        if (IsSessionMedia(file)) return true;
        foreach (string? root in new[]
                 {
                     NativeDubnaBoot.FindOsDubnaMediaDirectory(osMediaDirectory),
                     NativeDubnaBoot.FindDispakMediaDirectory(dispakMediaDirectory),
                 })
        {
            if (root is null) continue;
            string candidate = Path.GetFullPath(Path.Combine(root, Path.GetFileName(file)));
            if (string.Equals(Path.GetDirectoryName(candidate), Path.GetFullPath(root),
                    StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
                return true;
        }
        return false;
    }

    private Task SendNativeOsJobsAsync()
    {
        if (_nativeOsBoot is null) return Task.CompletedTask;
        NativeJobData[] jobs = _nativeOsBoot.Jobs.Select(job => new NativeJobData(
            job.Index, job.Kind, job.Name, job.Started, job.Completed, job.Failed,
            job.StartInstruction, job.EndInstruction, job.ErrorMessage)).ToArray();
        return SendAsync("nativeOsJobs", jobs);
    }

    private async Task SubmitNativeOsJobAsync(WorkerCommand command)
    {
        var session = _nativeOsBoot ?? throw new InvalidOperationException(
            "Boot a native OS profile before submitting a .dub task.");
        if (_jobsClosed)
            throw new InvalidOperationException(
                "The native OS session is closed. Start it with Keep OS ready to submit further tasks.");
        if (session.Phase == NativeOsBootPhase.Failed)
            throw new InvalidOperationException("The native OS session failed and cannot accept jobs.");
        if (command.JobPath is null) throw new InvalidDataException("A live task requires a staged .dub file.");
        string fullPath = Path.GetFullPath(command.JobPath);
        string sessionRoot = Path.GetFullPath(_directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(sessionRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            throw new InvalidDataException("Live task must be an uploaded session file.");
        string text = (await File.ReadAllTextAsync(fullPath)).TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("The .dub task is empty.");
        string name = string.IsNullOrWhiteSpace(command.Text) ? Path.GetFileName(fullPath) : command.Text!;
        string kind;
        string payload;
        if (session.IsDispak)
        {
            try { payload = DispakJobTape.Encode(text); }
            catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
            kind = "paperTape";
        }
        else
        {
            string? deckError = Besm6.Runtime.Devices.NativeCardDeckText.ValidateDeck(text);
            if (deckError is not null)
                throw new InvalidDataException("The .dub deck cannot be punched for OS Dubna: " + deckError);
            payload = text;
            kind = "card";
        }
        session.EnqueueJob(new NativeOsJobInput(kind, payload, 0, name));
        await SendNativeOsJobsAsync();
        if (_runTask is { IsCompleted: false } && !_terminal)
        {
            // While the operator loop is still running it will pick up the new job
            // at its safe boundary; only wait when it is already finalizing the kept-ready state.
            if (!_keepOsReadyIdle) return;
            await _runTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        if (_runTask is not null && !_runTask.IsCompleted)
            await _runTask.WaitAsync(TimeSpan.FromSeconds(5));
        _runTask = null;
        _keepOsReadyIdle = false;
        _pauseReached = null;
        _terminal = false;
        _runCancellation?.Dispose();
        _runCancellation = new CancellationTokenSource();
        _resume.Set();
        await SendStateAsync("Running");
        StartExecution();
    }

    private LoadResult RunNativeOsBoot()
    {
        var session = _nativeOsBoot!;
        var token = _runCancellation!.Token;
        long sentJobsRevision = session.JobsRevision;
        var result = session.RunOperator(_machineCommand!.InstructionLimit, progress =>
        {
            Interlocked.Exchange(ref _instructions, progress.Instructions);
            ExecutionBoundary(token);
            long revision = session.JobsRevision;
            if (revision != sentJobsRevision)
            {
                sentJobsRevision = revision;
                SendNativeOsJobsAsync().GetAwaiter().GetResult();
            }
        });
        if (result.ErrorMessage is not null || session.Phase == NativeOsBootPhase.Failed)
            return result;
        if (session.RunDispakJob && session.PlannerReached && !session.DispakJobCompleted)
            return LoadResult.Failed("DISPAK job did not complete before the limit.", _machine!.Cpu.K, session.Instructions);
        if (session.RunDispakJob && session.DispakJobCompleted && !session.DispakPrinterCompleted)
            return LoadResult.Failed("DISPAK printer output did not finish before the limit.", _machine!.Cpu.K, session.Instructions);
        // RunOperator returns the last bounded chunk result, not the phase
        // outcome. Report host success from the resolved operator phases.
        bool success = session.PlannerReached && session.AllJobsCompleted
            && (!session.RunCardJob || session.CardJobCompleted)
            && (!session.RunDispakJob || session.DispakPrinterCompleted);
        return success ? LoadResult.Halt(_machine!.Cpu.K, session.Instructions) : result;
    }

    private LoadResult RunHardwareLoaded()
    {
        var token = _runCancellation!.Token;
        try
        {
            var result = _machine!.RunInstructions(_loader!.InstructionLimit, _loader.Speed,
                _loader.CollectStatistics, count =>
                {
                    Interlocked.Exchange(ref _instructions, count);
                    ExecutionBoundary(token);
                }, _loader.WallClockLimitMs);
            _standaloneStatistics = result.Statistics;
            return result.Outcome;
        }
        finally { _loader?.FinishOutput(); }
    }

    private async Task StepHardwareAsync()
    {
        _stepBudget = 1;
        bool stopped = _machine!.Step();
        Interlocked.Exchange(ref _instructions, _instructions + 1);
        await SendSnapshotAsync();
        if (stopped) { _terminal = true; await SendStateAsync("Halted"); }
        else await SendStateAsync("Paused");
    }

    private LoadResult RunStandalone()
    {
        var command = _machineCommand!; var token = _runCancellation!.Token; long previous = 0;
        ExecutionSpeedNames.TryParse(command.Speed ?? "max", out var speed);
        var result = _machine!.RunInstructions(command.InstructionLimit, speed, command.Statistics, count =>
        {
            Interlocked.Exchange(ref _instructions, count);
            if (_debug && count > previous && _stepBudget > 0 && Interlocked.Decrement(ref _stepBudget) == 0)
            {
                _resume.Reset(); SendSnapshotAsync().GetAwaiter().GetResult(); SendStateAsync("Paused").GetAwaiter().GetResult();
            }
            previous = count; ExecutionBoundary(token);
        }, command.WallClockLimitMs);
        _standaloneStatistics = result.Statistics;
        return result.Outcome;
    }
}
