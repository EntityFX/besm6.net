using Besm6.Architecture.Isa;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Hosting;
using Besm6.Session.Protocol;
using Besm6.Session.Sessions;
using Besm6.Assembler.Disassembly;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Runtime;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Runtime.Profiling;
using System.Diagnostics;
using System.Threading.Channels;

namespace Besm6.Session.Worker;

public sealed partial class WorkerSession : IDisposable
{
    private readonly string _directory;
    private readonly Func<WorkerEvent, Task> _send;
    private readonly WorkerOutputBuffer _output;
    private readonly Channel<WorkerEvent> _events = Channel.CreateBounded<WorkerEvent>(new BoundedChannelOptions(1024)
    { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Task _dispatch;
    private readonly SemaphoreSlim _snapshotLock = new(1, 1);
    private readonly ManualResetEventSlim _resume = new(true);
    private readonly Dictionary<string, int> _plotterPositions = new();
    private CancellationTokenSource? _runCancellation;
    private Task? _runTask;
    private TaskCompletionSource? _pauseReached;
    private MachineCore? _machine;
    private JitProcessorHook? _jitHook;
    private DubnaLoader? _loader;
    private string? _jobPath;
    private bool _debug;
    private long _instructions;
    private int _stepBudget = -1;
    private Action<Opcode>? _stepObserver;
    private int _snapshotRequested;
    private long _lastMachineSnapshotAt;
    private long _lastForcedSnapshotAt;
    private int _memoryAddress = -1;
    private int _memoryCount = 32;
    private long _punchPosition;
    private volatile bool _terminal;

    public WorkerSession(string directory, Func<WorkerEvent, Task> send)
    {
        _directory = Path.GetFullPath(directory);
        _send = send;
        _coordinator = new SessionCoordinator(Guid.NewGuid().ToString("N"),
            new StagedFileJobContentSource(_directory),
            new SessionCoordinatorOptions { ContentValidator = ValidateJobContent });
        _nativeJobSubmitter = new NativeOsJobSubmitter(this);
        _dispatch = DispatchAsync();
        _output = new WorkerOutputBuffer(SendOutputChunksAsync);
    }

    /// <summary>Stable identifier of the current session coordinator.</summary>
    public string SessionId => _coordinator.SessionId;

    private Task SendAsync(string type, object? data) => _events.Writer.WriteAsync(new WorkerEvent(type, data)).AsTask();

    private async Task DispatchAsync()
    {
        try
        {
            await foreach (var value in _events.Reader.ReadAllAsync()) await _send(value);
        }
        catch (Exception ex) { _events.Writer.TryComplete(ex); }
    }

    public Task SendStateAsync(string status) => SendAsync("state", new StateData(status));

    public async Task SendErrorAsync(Exception ex)
    {
        await _output.FlushAsync();
        await SendAsync("error", new ErrorData(ex.Message, ex.ToString()));
        await SendStateAsync("Failed");
    }

    public async Task HandleAsync(WorkerCommand command)
    {
        switch (command.Type)
        {
            case "input": await DeviceCommandAsync(() => AcceptInputAsync(command)); break;
            case "mount":
            case "unmount":
            case "readMedia":
            case "mediaToMemory": await DeviceCommandAsync(() => HandleMediaAsync(command)); break;
            case "start": await StartAsync(command); break;
            case "enqueueJobs": await EnqueueJobsAsync(command); break;
            case "submitJob": await SubmitNativeOsJobAsync(command); break;
            case "pauseQueue": await PauseQueueAsync(); break;
            case "resumeQueue": await ResumeQueueAsync(); break;
            case "removePending": await RemovePendingAsync(command); break;
            case "sessionSnapshot":
                await SendAsync("sessionSnapshot", _coordinator.GetSnapshot());
                break;
            case "reset": await ResetAsync(); break;
            case "pause":
                if (_terminal || _machine is null) return;
                if (_waitingForInput)
                {
                    await SendAsync("commandError", new ErrorData("The guest is waiting for terminal input. Send a line, Stop or Reset.", null));
                    return;
                }
                _pauseReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _resume.Reset();
                if (_runTask is { IsCompleted: false })
                    await _pauseReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (!_terminal)
                {
                    await SendSnapshotAsync();
                    bool waiting = _waitingForInput;
                    await SendStateAsync(waiting ? "WaitingInput" : "Paused");
                    if (waiting) _resume.Set();
                }
                break;
            case "resume":
                if (_waitingForInput) { await SendAsync("commandError", new ErrorData("Send terminal input to continue.", null)); return; }
                EnsureLoaded();
                _stepBudget = -1;
                if (_machine!.UsesHostedSupervisorServices) _loader!.InstructionExecuted = null;
                else if (_stepObserver is not null) _machine.Cpu.InstructionExecuted -= _stepObserver;
                await SendStateAsync("Running");
                _resume.Set();
                StartExecution();
                break;
            case "step":
                if (_waitingForInput) { await SendAsync("commandError", new ErrorData("Send terminal input to continue.", null)); return; }
                EnsureLoaded();
                if (!_debug) throw new InvalidOperationException("Load a debug job first.");
                if (_resume.IsSet && _runTask is { IsCompleted: false })
                    throw new InvalidOperationException("Pause execution before stepping.");
                if (_hardwareDub) { await StepHardwareAsync(); break; }
                _stepBudget = 1;
                if (_machine!.UsesHostedSupervisorServices) _loader!.InstructionExecuted = _stepObserver;
                else
                {
                    _machine.Cpu.InstructionExecuted -= _stepObserver;
                    _machine.Cpu.InstructionExecuted += _stepObserver;
                }
                await SendStateAsync("Stepping");
                _resume.Set();
                StartExecution();
                break;
            case "stop":
                _terminal = true;
                if (_nativeOsBoot is not null) _coordinator.BeginClose("Session stopped.");
                if (_runCancellation is not null) _ = _runCancellation.CancelAsync();
                _resume.Set();
                if (_runTask is not null) await _runTask.WaitAsync(TimeSpan.FromSeconds(5));
                if (_nativeOsBoot is not null)
                {
                    _coordinator.CompleteClose();
                    await SendQueueStateAsync();
                    await SendAsync("sessionSnapshot", _coordinator.GetSnapshot());
                }
                await SendSnapshotAsync();
                if (_loader?.CollectStatistics == true) await SendAsync("statistics", _loader.Statistics);
                await SendStateAsync("Halted");
                break;
            case "snapshot":
            case "devices":
                _decodeMemory = command.DecodeMemory;
                _memoryAddress = command.MemoryAddress;
                _memoryCount = Math.Clamp(command.MemoryCount, 1, 128);
                if (!_terminal && _resume.IsSet && _runTask is { IsCompleted: false })
                    Interlocked.Or(ref _snapshotRequested,
                        (command.Type == "snapshot" ? 1 : 2) | (command.ForceSnapshot ? 4 : 0));
                else
                    await SendSnapshotAsync(command.Type == "snapshot", command.ForceSnapshot);
                break;
            default: throw new InvalidDataException($"Unknown command: {command.Type}");
        }
    }

    private void EnsureLoaded()
    {
        if (_terminal || (_loader is null && !_standalone)) throw new InvalidOperationException("Load a new job first.");
    }

    private async Task ResetAsync()
    {
        _terminal = true;
        if (_runCancellation is not null) await _runCancellation.CancelAsync();
        _resume.Set();
        if (_runTask is not null) await _runTask.WaitAsync(TimeSpan.FromSeconds(5));
        ReleaseJitHook();
        await _output.FlushAsync();
        _machine?.Puncher.Finish();
        foreach (string name in new[] { "punch.out", "stdarray.out", "cosy.out" }) File.Delete(Path.Combine(_directory, name));
        _machine = new MachineCore(puncherOutputDir: _directory);
        _loader = null;
        _jobPath = null;
        _runTask = null;
        _stepObserver = null;
        _pauseReached = null;
        _runCancellation?.Dispose();
        _runCancellation = null;
        _standalone = false; _machineCommand = null; _standaloneStatistics = null;
        _nativeOsBoot = null;
        _keepOsReady = false;
        _keepOsReadyIdle = false;
        _nativeBootDone = false;
        SessionSnapshot queueSnapshot = _coordinator.Reset();
        await SendAsync("nativeOsJobs", Array.Empty<NativeJobData>());
        _standaloneConfiguration = null;
        _standaloneMounts = [];
        ClearInput();
        _instructions = 0;
        _stepBudget = -1;
        _snapshotRequested = 0;
        _memoryAddress = -1;
        _punchPosition = 0;
        _plotterPositions.Clear();
        EnsureMediaLoader();
        await SendAsync("reset", null);
        await SendAsync("queueState", queueSnapshot);
        await SendAsync("sessionSnapshot", _coordinator.GetSnapshot());
        await SendSnapshotAsync();
        await SendStateAsync("Idle");
    }

    private async Task StartAsync(WorkerCommand command)
    {
        if (_runTask is { IsCompleted: false } previous)
        {
            if (!_terminal) throw new InvalidOperationException("A job is already running.");
            await previous.WaitAsync(TimeSpan.FromSeconds(5));
        }
        if (command.JobPath is null || !string.Equals(Path.GetFullPath(command.JobPath),
                Path.Combine(_directory, "job.dub"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Job must be the uploaded session file.");
        if (command.Mode is not ("debug" or "full")) throw new InvalidDataException("Invalid mode.");
        if (command.MachineModel is not ("dubna" or "buffered" or "supervisor-functional" or "supervisor-hardware" or "hosted" or "native" or "os-boot" or "native-boot")) throw new InvalidDataException("Invalid machine model.");
        if (!ExecutionSpeedNames.TryParse(command.Speed ?? "max", out var speed))
            throw new InvalidDataException("Invalid speed.");
        if (command.InstructionLimit is < 0 or > 1_000_000_000 || command.WallClockLimitMs is < 0 or > 3_600_000)
            throw new InvalidDataException("Invalid execution limit.");
        if (command.Jit && command.Mode != "full")
            throw new InvalidDataException("JIT is available only for Full runs.");

        ReleaseJitHook();
        _machine?.Puncher.Finish();
        foreach (string name in new[] { "punch.out", "stdarray.out", "cosy.out" })
            File.Delete(Path.Combine(_directory, name));
        _runCancellation?.Dispose();
        _runCancellation = new CancellationTokenSource();
        _runTask = null;
        _pauseReached = null;
        _terminal = false;
        _stepObserver = null;
        _debug = command.Mode == "debug";
        _standalone = false;
        _hardwareDub = false;
        _hostedDubDevices = true;
        _nativeOsBoot = null;
        _keepOsReady = command.KeepOsReady;
        _keepOsReadyIdle = false;
        _nativeBootDone = false;
        JobSnapshot[] preStartPending = _coordinator.GetSnapshot().Jobs
            .Where(job => job.Status == JobStatus.Pending)
            .OrderBy(job => job.Order)
            .ToArray();
        if (preStartPending.Length > 0 && !await IsNativeOsStartAsync(command))
            throw new InvalidDataException("Queued jobs require a native OS session.");
        // Host policy can tighten queue/staging quotas, but FromHostPolicy clamps to design defaults.
        SessionCoordinatorOptions coordinatorOptions = SessionCoordinatorOptions.FromHostPolicy(
            command.Quotas ?? new HostQuotaPolicy(), ValidateJobContent);
        _coordinator = new SessionCoordinator(_coordinator.SessionId,
            new StagedFileJobContentSource(_directory, coordinatorOptions.MaxJobBytes), coordinatorOptions);
        SessionSnapshot queueSnapshot = _coordinator.Reset();
        if (preStartPending.Length > 0)
        {
            JobRequestItem[] restoredItems = preStartPending
                .Select(job => new JobRequestItem(job.ClientJobId, job.DisplayName, job.ContentId))
                .ToArray();
            EnqueueJobsResult restored = _coordinator.EnqueueJobs(new EnqueueJobsRequest(
                _coordinator.SessionId, "prestart-" + Guid.NewGuid().ToString("N"), restoredItems));
            if (!restored.Succeeded)
                throw new InvalidDataException("Cannot restore the pre-start queue: " +
                    string.Join("; ", restored.Issues.Select(issue => issue.Message)));
            queueSnapshot = _coordinator.GetSnapshot();
        }
        _standaloneConfiguration = null;
        _standaloneMounts = [];
        _decodeMemory = command.DecodeMemory;
        _jobPath = command.JobPath;
        _instructions = 0;
        _stepBudget = -1;
        _snapshotRequested = 0;
        _punchPosition = 0;
        _plotterPositions.Clear();
        _resume.Set();
        await SendStateAsync("Loading");
        await SendAsync("queueState", queueSnapshot);
        try
        {
            if (command.MachineModel.StartsWith("supervisor-", StringComparison.Ordinal) ||
                command.MachineModel is "os-boot" or "native-boot" or "native")
            {
                bool json = (await File.ReadAllTextAsync(command.JobPath)).TrimStart('\uFEFF', ' ', '\r', '\n', '\t').StartsWith('{');
                if (!json && command.MachineModel is "os-boot" or "native-boot")
                {
                    string machinePath = Path.Combine(_directory, "machine.json");
                    if (!File.Exists(machinePath))
                    {
                        var catalog = new ExampleCatalog();
                        if (!catalog.TryGetPath("machines/native-dubna-card.json", out string fallback))
                            throw new InvalidDataException("Native OS Dubna profile is not available in the bundled examples.");
                        var webConfig = Config.Load(Path.Combine(AppContext.BaseDirectory, "besm6.json"));
                        string? dispak = ConfiguredMediaDirectory(webConfig, webConfig.DispakImages);
                        byte[] fallbackContent = await WebExampleAssets.StageAsync(
                            await File.ReadAllBytesAsync(fallback), fallback, catalog.Root, _directory, dispak);
                        await File.WriteAllBytesAsync(machinePath, fallbackContent);
                    }
                    try
                    {
                        byte[] machineContent = await File.ReadAllBytesAsync(machinePath);
                        byte[] jobContent = await File.ReadAllBytesAsync(command.JobPath);
                        byte[] merged = WebExampleAssets.IsDispakConfiguration(machineContent)
                            ? await WebExampleAssets.AttachDispakJobAsync(machineContent, jobContent, _directory)
                            : await WebExampleAssets.AttachCardDeckAsync(machineContent, jobContent, _directory);
                        await File.WriteAllBytesAsync(machinePath, merged);
                        await File.WriteAllBytesAsync(command.JobPath, merged);
                        json = true;
                    }
                    catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
                }
                if (json) { await StartStandaloneAsync(command); return; }
                if (command.MachineModel is "os-boot" or "native-boot")
                    throw new InvalidDataException("Native OS Dubna cold boot requires a machine .json configuration with media.");
            }
            if (command.MachineModel is "supervisor-hardware" or "native")
            {
                bool hostedHardware = DubnaLoader.RequiresHostedSupervisorToolchain(command.JobPath!);
                _hostedDubDevices = hostedHardware;
                var hardware = CreateHardwareSupervisorSession(command, speed, hostedHardware);
                _machine = hardware.Machine;
                _loader = hardware.Loader;
                _hardwareDub = true;
                if (command.Jit) AttachJitHook(command);
                _loader.LoadScript(command.JobPath);
            }
            else
            {
                var cfg = Config.Load(Path.Combine(AppContext.BaseDirectory, "besm6.json"));
                if (command.Jit) cfg.MemoryWatchpointBatching = true;
                var session = MachineFactory.CreateRunSession(cfg, new RunSessionSettings(
                    speed, command.InstructionLimit, command.GuestClock,
                    BufferedMemory: command.MachineModel == "buffered",
                    SupervisorHostedServices: command.MachineModel == "supervisor-functional",
                    WallClockLimitMs: command.WallClockLimitMs,
                    CollectStatistics: command.Statistics,
                    TapesDirectory: Path.Combine(AppContext.BaseDirectory, "tapes"),
                    DiskPath: Path.Combine(_directory, "disk.bin"),
                    DrumPath: Path.Combine(_directory, "drum.bin"),
                    HostFileDirectory: _directory));
                _machine = session.Machine;
                _loader = session.Loader;
                if (command.Jit) AttachJitHook(command, cfg);
            }
            _loader.Output = text => _output.Append("print", text);
            _loader.TerminalOutput = WriteTerminalOutput;
            _loader.Input = ReadTerminalInput;
            AttachDeviceSinks();
            foreach (var attachment in _attachments.Values) ApplyAttachment(attachment);
            await SendPeripheralProfileAsync(BuildHostedProfile(command.MachineModel, _hostedDubDevices));
            var token = _runCancellation.Token;
            _stepObserver = opcode => InstructionBoundary(opcode, token);
            _loader.ExecutionCheckpoint = count =>
            {
                Interlocked.Exchange(ref _instructions, count);
                ExecutionBoundary(token);
            };
            if (_debug)
            {
                if (!_hardwareDub) _loader.LoadScript(command.JobPath);
                _resume.Reset();
                await SendSnapshotAsync();
                await SendStateAsync("Paused");
            }
            else
            {
                await SendStateAsync("Running");
                StartExecution();
            }
        }
        catch (Exception ex)
        {
            _terminal = true;
            ReleaseJitHook();
            await SendErrorAsync(ex);
        }
    }

    private void AttachJitHook(WorkerCommand command, Config? config = null)
    {
        if (!command.Jit || _machine is null) return;
        config ??= Config.Load(Path.Combine(AppContext.BaseDirectory, "besm6.json"));
        var jit = config.Jit;
        _jitHook = JitProcessorHook.Attach(_machine.Cpu, new JitCacheOptions
        {
            CompileThreshold = jit.CompileThreshold,
            MaxBlockInstructions = jit.MaxBlockInstructions,
            Profile = jit.Profile,
        });
    }

    private void ReleaseJitHook()
    {
        _jitHook?.Dispose();
        _jitHook = null;
    }

    private void StartExecution()
    {
        if (_runTask is not null) return;
        // A CPU-bound guest must not occupy the pool needed by pipe continuations.
        _runTask = Task.Factory.StartNew(async () =>
        {
            try
            {
                if (_nativeOsBoot is not null)
                {
                    await RunNativeOsQueueAsync();
                    return;
                }
                var result = _hardwareDub ? RunHardwareLoaded()
                    : _standalone ? RunStandalone()
                    : _debug ? _loader!.RunLoaded() : _loader!.RunScript(_jobPath!);
                _instructions = result.Instructions;
                await CompleteAsync(result);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _terminal = true;
                if (_nativeOsBoot is not null)
                {
                    string error = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
                    _coordinator.FailActiveJobs(error);
                    _coordinator.BeginClose(error);
                    _coordinator.CompleteClose();
                    await SendQueueStateAsync();
                    await SendAsync("sessionSnapshot", _coordinator.GetSnapshot());
                }
                await SendErrorAsync(ex);
            }
            finally { _pauseReached?.TrySetResult(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    private void InstructionBoundary(Opcode opcode, CancellationToken token)
    {
        Interlocked.Exchange(ref _instructions, _loader!.InstructionsExecuted + (_machine!.UsesHostedSupervisorServices ? 0 : 1));
        token.ThrowIfCancellationRequested();
        if (_debug && _stepBudget > 0 && Interlocked.Decrement(ref _stepBudget) == 0 && opcode != Opcode.Stop)
        {
            _resume.Reset();
            SendSnapshotAsync().GetAwaiter().GetResult();
            SendStateAsync("Paused").GetAwaiter().GetResult();
        }
        ExecutionBoundary(token);
    }

    private void ExecutionBoundary(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _snapshotRequested) != 0)
        {
            int requested = Interlocked.Exchange(ref _snapshotRequested, 0);
            SendSnapshotAsync((requested & 1) != 0, (requested & 4) != 0).GetAwaiter().GetResult();
        }
        if (!_resume.IsSet)
        {
            _pauseReached?.TrySetResult();
            _resume.Wait(token);
        }
        token.ThrowIfCancellationRequested();
    }

    private async Task CompleteAsync(LoadResult result)
    {
        if (_terminal) return;
        _terminal = true;
        Interlocked.Exchange(ref _snapshotRequested, 0);
        await SendSnapshotAsync();
        await SendNativeOsJobsAsync();
        if (_standalone && _machineCommand!.Statistics) await SendAsync("statistics", _standaloneStatistics);
        else if (_loader?.CollectStatistics == true)
            await SendAsync("statistics", _standaloneStatistics ?? _loader.Statistics);
        await SendAsync("completed", new CompletionData(result.Success, result.Stopped,
            result.LimitExceeded, result.K, _instructions, result.ErrorMessage
                ?? (result.LimitExceeded ? "Instruction or wall clock limit reached." : null)));
        await SendStateAsync(result.Success ? "Completed" : "Failed");
    }

    /// <summary>Complete the current queue but keep the SAME guest machine alive for more jobs.</summary>
    private async Task KeepNativeOsAsync()
    {
        if (_terminal) return;
        _keepOsReadyIdle = true;
        Interlocked.Exchange(ref _snapshotRequested, 0);
        await SendSnapshotAsync();
        await SendNativeOsJobsAsync();
        if (_standalone && _machineCommand!.Statistics) await SendAsync("statistics", _standaloneStatistics);
        await SendAsync("completed", new CompletionData(true, true, false, _machine!.Cpu.K, _instructions, null));
        await SendStateAsync("Completed");
    }

    private async Task SendSnapshotAsync(bool includeMachineState = true, bool force = false)
    {
        if (_machine is null) return;
        await _snapshotLock.WaitAsync();
        try
        {
            // Limit before disassembly, memory reads, register inspection and
            // serialization. A fast/misbehaving client cannot slow RUN by
            // requesting more diagnostic snapshots. Pause/step/stop are immediate.
            // Explicit user snapshots may override a recent background refresh, but
            // keep their own one-per-second budget so the run cannot be flooded.
            bool running = !_terminal && !_waitingForInput && _resume.IsSet
                && _stepBudget < 0 && _runTask is { IsCompleted: false };
            bool forcedAllowed = force && (_lastForcedSnapshotAt == 0
                || Stopwatch.GetElapsedTime(_lastForcedSnapshotAt) >= TimeSpan.FromSeconds(1));
            if (includeMachineState && running && _lastMachineSnapshotAt != 0
                && Stopwatch.GetElapsedTime(_lastMachineSnapshotAt) < TimeSpan.FromSeconds(1)
                && !forcedAllowed)
                includeMachineState = false;
            await _output.FlushAsync();
            if (includeMachineState)
            {
                var cpu = _machine.Cpu;
                string disassembly = cpu.K < _machine.Memory.Size
                    ? Disassembler.DisasmWord(_machine.Memory.Read(cpu.K).Value) : "";
                var machineState = _machine.InspectRegisters();
                long instructions = Interlocked.Read(ref _instructions);
                // Model cycles: functional instruction ticks (or counted instructions when the
                // functional clock did not advance, e.g. a single debug step), or hardware
                // timeline cycles of 100 ns each.
                ulong ticks = machineState.HardwareNanoseconds is { } hardwareNanoseconds
                    ? hardwareNanoseconds / Besm6Timing.NanosecondsPerCycle
                    : Math.Max(_machine.ModelTicks, (ulong)Math.Max(0, instructions));
                await SendAsync("registers", new RegisterData(
                    Convert.ToString(cpu.K, 8), cpu.RightInstruction,
                    cpu.A.Value.ToString("X12"), cpu.Y.Value.ToString("X12"),
                    Convert.ToString(cpu.R, 8), Convert.ToString(cpu.C, 8),
                    cpu.M.ToArray().Select(x => Convert.ToString(x, 8)).ToArray(),
                    instructions, disassembly, ticks));
                int address = _memoryAddress < 0 ? Math.Max(0, (int)cpu.K - 8) : _memoryAddress;
                address = Math.Clamp(address, 0, _machine.Memory.Size - 1);
                var words = Enumerable.Range(address, Math.Min(_memoryCount, _machine.Memory.Size - address))
                    .Select(x => { ulong word = _machine.Memory.Read((uint)x).Value; return new MemoryWord(Convert.ToString(x, 8), word.ToString("X12"), _decodeMemory ? Disassembler.DisasmWord(word) : null); })
                    .ToArray();
                await SendAsync("memory", new MemoryData(words));
                await SendAsync("machineRegisters", machineState);
                _lastMachineSnapshotAt = Stopwatch.GetTimestamp();
                if (force && forcedAllowed) _lastForcedSnapshotAt = _lastMachineSnapshotAt;
            }
            await SendDeviceOutputAsync();
        }
        finally { _snapshotLock.Release(); }
    }

    private async Task SendDeviceOutputAsync()
    {
        _machine!.Puncher.Flush();
        string path = Path.Combine(_directory, "punch.out");
        if (File.Exists(path))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < _punchPosition) _punchPosition = 0;
            stream.Position = _punchPosition;
            using var reader = new StreamReader(stream);
            string chunk = await reader.ReadToEndAsync();
            _punchPosition = stream.Position;
            if (chunk.Length > 0) await SendOutputChunksAsync("punch", chunk);
        }
        var plotter = _machine.Plotter;
        foreach (var (channel, length, read) in new (string, int, Func<int, string>)[]
        {
            ("watanabe", plotter.WatanabeLength, plotter.ReadWatanabe),
            ("calcomp", plotter.CalcompLength, plotter.ReadCalcomp),
            ("tektronix", plotter.TektronixLength, plotter.ReadTektronix)
        })
        {
            int position = _plotterPositions.GetValueOrDefault(channel);
            if (position < length) await SendOutputChunksAsync(channel, read(position));
            _plotterPositions[channel] = length;
        }
        await SendAsync("plotter", new PlotterData(plotter.PageNumber, plotter.WatanabeLength, plotter.CalcompLength, plotter.TektronixLength));
        if (_standalone)
        {
            if (IsExecutionSafelyStopped()) _standaloneMounts = BuildStandaloneStorage().Mounts;
            await SendAsync("storage", new StorageData(_standaloneMounts, SessionFiles()));
        }
        else if (_loader is not null)
        {
            var mounts = _loader.StorageMounts.Select(x => new StorageDeviceData(x.Kind, Convert.ToString(x.Unit, 8),
                x.VolumeId.ToString("X12"), x.ReadOnly, x.Words)).ToArray();
            await SendAsync("storage", new StorageData(mounts, SessionFiles()));
        }
        else await SendAsync("storage", new StorageData([], []));
    }

    private async Task SendOutputChunksAsync(string channel, string text)
    {
        const int chunkSize = 16_384;
        for (int i = 0; i < text.Length; i += chunkSize)
            await SendAsync("output", new OutputData(channel, text.Substring(i, Math.Min(chunkSize, text.Length - i))));
    }

    public void Dispose()
    {
        if (_runCancellation is not null) _ = _runCancellation.CancelAsync();
        _resume.Set();
        try { _runTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        ReleaseJitHook();
        _machine?.Puncher.Finish();
        _output.Dispose();
        _terminalInput.Writer.TryComplete();
        _inputAvailable.Dispose();
        _runCancellation?.Dispose();
        _resume.Dispose();
        _events.Writer.TryComplete();
        try { _dispatch.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _snapshotLock.Dispose();
    }
}
