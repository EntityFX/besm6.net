using System.Text.Json;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Runtime;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Devices;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Cli;

/// <summary>
/// Resolves a launch preset through the shared planner, then runs the selected
/// hosted, standalone or native OS execution path. With <c>--keep-os</c> the same
/// native OS session stays alive and accepts further <c>add FILE</c> commands.
/// </summary>
public sealed class LaunchCommand : ICommand
{
    public string Name => "launch";
    public string Description => "Resolve a launch preset and run its program, machine or OS job queue";
    public string Usage =>
        "besm6 launch [--preset ID] [--machine FILE.json] [--job FILE.dub]... " +
        "[--execution functional|hardware] [--speed original|max|virtual] [--limit N] [--jit] " +
        "[--printer 0|1|2] [--drum25] [--clock-profile book110|toii100] " +
        "[--device-profile transcript|historical] [--keep-os] [--script FILE] " +
        "[--explain] [--json] [--quiet] [--config FILE]";

    private sealed class Options
    {
        public string? Preset;
        public string? Machine;
        public string? Script;
        public string? ConfigPath;
        public readonly List<string> Jobs = [];
        public bool KeepOs;
        public bool Explain;
        public bool Json;
        public bool Quiet;
        public bool Drum25;
        public bool Stats;
        public bool GuestClock;
        public bool Profile;
        public bool Jit;
        public bool Buffered;
        public bool SupervisorHosted;
        public bool SupervisorHardware;
        public MachineExecutionModel? Execution;
        public ExecutionSpeed? Speed;
        public long? Limit;
        public int? Printers;
        public HardwareClockBasis? ClockProfile;
        public NativeOsDeviceTimingPreset? DeviceProfile;
    }

    public int Execute(string[] args) => Execute(args, fromRun: false);

    /// <summary>Shared entry point for <c>besm6 run ... --preset ID</c>.</summary>
    public int Execute(string[] args, bool fromRun)
    {
        if (args.Length > 0 && args[0] is "--help" or "-h")
        {
            Console.WriteLine($"Usage: {Usage}");
            return 0;
        }
        if (args.Length == 0)
        {
            Console.Error.WriteLine($"Usage: {Usage}");
            return 1;
        }
        Options options;
        try { options = Parse(args); }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException
                                           or IndexOutOfRangeException)
        {
            Console.Error.WriteLine(error is IndexOutOfRangeException ? $"Usage: {Usage}" : "Error: " + error.Message);
            return 1;
        }
        try
        {
            return Run(options);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException
                                           or JsonException or InvalidOperationException)
        {
            Console.Error.WriteLine("Error: " + error.Message);
            return 1;
        }
    }

    private static Options Parse(string[] args)
    {
        var options = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string Value()
            {
                if (++i >= args.Length) throw new ArgumentException($"Missing value for {arg}.");
                return args[i];
            }
            if (arg.StartsWith("--preset=", StringComparison.Ordinal))
            {
                options.Preset = arg["--preset=".Length..];
                continue;
            }
            switch (arg)
            {
                case "--preset": options.Preset = Value(); break;
                case "--machine": options.Machine = Value(); break;
                case "--job": options.Jobs.Add(Value()); break;
                case "--script": options.Script = Value(); break;
                case "--config": options.ConfigPath = Value(); break;
                case "--keep-os": options.KeepOs = true; break;
                case "--explain": options.Explain = true; break;
                case "--json": options.Json = true; break;
                case "--quiet": options.Quiet = true; break;
                case "--drum25": options.Drum25 = true; break;
                case "--stats": options.Stats = true; break;
                case "--guest-clock": options.GuestClock = true; break;
                case "--profile": options.Profile = true; break;
                case "--jit": options.Jit = true; break;
                case "--buffered-memory": options.Buffered = true; break;
                case "--supervisor-hosted":
                case "--supervisor-functional": options.SupervisorHosted = true; break;
                case "--supervisor-hardware": options.SupervisorHardware = true; break;
                case "--hardware": options.Execution = MachineExecutionModel.Hardware; break;
                case "--execution":
                    options.Execution = ParseExecution(Value());
                    break;
                case "--speed":
                    if (!ExecutionSpeedNames.TryParse(Value(), out ExecutionSpeed speed))
                        throw new ArgumentException("--speed requires 'original', 'max' or 'virtual'.");
                    options.Speed = speed;
                    break;
                case "--limit":
                    if (!long.TryParse(Value(), out long limit) || limit < 0)
                        throw new ArgumentException("--limit requires a non-negative integer.");
                    options.Limit = limit;
                    break;
                case "--printer":
                    if (!int.TryParse(Value(), out int printers) || printers is < 0 or > 2)
                        throw new ArgumentException("--printer requires 0, 1 or 2.");
                    options.Printers = printers;
                    break;
                case "--clock-profile": options.ClockProfile = HardwareSupervisorDefaults.ParseClockBasis(Value()); break;
                case "--device-profile": options.DeviceProfile = HardwareSupervisorDefaults.ParseDevicePreset(Value()); break;
                case "--verbose":
                case "--trace":
                case "--machine-state":
                case "--no-wall-clock":
                case "--no-loop-detect":
                case "--hang-detect":
                case "--no-hang-detect":
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException($"Unknown launch option {arg}.");
                    if (arg.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && options.Machine is null)
                        options.Machine = arg;
                    else
                        options.Jobs.Add(arg);
                    break;
            }
        }
        return options;
    }

    private static int Run(Options options)
    {
        MachineProfileCatalog catalog = MachineProfileCatalog.Load();
        string presetId = options.Preset ?? "hosted";
        LaunchScenario? scenario = null;
        if (catalog.TryGet(presetId, out MachineProfile? knownProfile))
            scenario = ScenarioOf(knownProfile);

        MachineJobConfiguration? configuration = null;
        MachineFileParameters? machineFile = null;
        string? machinePath = options.Machine;
        if (options.Machine is null && scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak)
        {
            var examples = new ExampleCatalog();
            string example = scenario == LaunchScenario.OsDispak
                ? "machines/native-dispak.json" : "machines/native-dubna-media.json";
            if (!examples.TryGetPath(example, out machinePath))
                throw new FileNotFoundException("Bundled OS machine profile is not available: " + example);
        }
        if (machinePath is not null)
        {
            configuration = MachineJobConfiguration.Load(machinePath);
            machineFile = Describe(configuration);
        }

        var resourceRefs = new List<LaunchResourceReference>();
        var metadata = new Dictionary<string, LaunchResourceMetadata>(StringComparer.Ordinal);
        for (int index = 0; index < options.Jobs.Count; index++)
        {
            string id = "job" + index;
            string full = Path.GetFullPath(options.Jobs[index]);
            bool exists = File.Exists(full);
            long size = exists ? new FileInfo(full).Length : 0;
            bool toolchain = false;
            if (exists && full.EndsWith(".dub", StringComparison.OrdinalIgnoreCase))
            {
                try { toolchain = DubnaLoader.RequiresHostedSupervisorToolchain(full); }
                catch (Exception error) when (error is FormatException or ArgumentException or IOException)
                {
                    // Non-assembler decks (e.g. *FORTRAN batch decks) are validated when executed.
                    toolchain = false;
                }
            }
            metadata[id] = new LaunchResourceMetadata(id, LaunchResourceKind.Job, exists, size,
                LaunchResourceFormat.Dub, RequiresHostedSupervisorToolchain: toolchain);
            resourceRefs.Add(new LaunchResourceReference(id, LaunchResourceKind.Job));
        }
        LaunchContext context = new() { ResourceMetadata = metadata };

        LaunchOverrides overrides = BuildOverrides(options, scenario);
        LaunchRequest request = LegacyLaunchAdapter.FromProfile(catalog, presetId,
            callOverrides: overrides, machineFile: machineFile, resources: resourceRefs,
            keepOsReady: options.KeepOs ? true : null);
        var planner = new LaunchPlanner(catalog);
        LaunchResolution resolution = planner.Resolve(request, context);
        if (options.Explain)
        {
            if (options.Json) Console.WriteLine(planner.ExplainJson(request, context));
            else Console.Write(planner.ExplainText(request, context));
            PrintIssues(resolution);
            return resolution.Succeeded ? 0 : 1;
        }
        if (!resolution.Succeeded || resolution.Plan is null)
        {
            PrintIssues(resolution);
            return 1;
        }
        if (!options.Quiet)
        {
            foreach (LaunchIssue issue in resolution.Warnings)
                Console.Error.WriteLine($"Warning {issue.Code}@{issue.Field}");
        }
        ResolvedLaunchPlan plan = resolution.Plan;
        return plan.Scenario switch
        {
            LaunchScenario.OsDubna or LaunchScenario.OsDispak =>
                RunNativeOs(plan, configuration!, options),
            LaunchScenario.HostedDubna => RunHosted(plan, options),
            LaunchScenario.StandaloneMachine => RunStandalone(plan, machinePath, configuration, options),
            _ => throw new InvalidOperationException("Unsupported launch scenario: " + plan.Scenario),
        };
    }

    private static LaunchScenario ScenarioOf(MachineProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.Scenario) &&
            Enum.TryParse(profile.Scenario, ignoreCase: true, out LaunchScenario parsed) && Enum.IsDefined(parsed))
            return parsed;
        if (profile.MachineModel is "os-boot" or "native-boot")
        {
            bool dispak = string.Equals(profile.Id, "dispak", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(profile.OsFamily, nameof(LaunchOsFamily.Dispak), StringComparison.OrdinalIgnoreCase) ||
                (profile.DefaultExample?.Contains("dispak", StringComparison.OrdinalIgnoreCase) ?? false);
            return dispak ? LaunchScenario.OsDispak : LaunchScenario.OsDubna;
        }
        return profile.MachineModel is "supervisor-hardware" or "native"
            ? LaunchScenario.StandaloneMachine : LaunchScenario.HostedDubna;
    }

    private static LaunchOverrides BuildOverrides(Options options, LaunchScenario? scenario)
    {
        LaunchOverrides overrides = new();
        if (options.Execution is { } execution) overrides = overrides with { ExecutionModel = execution };
        if (options.Speed is { } speed) overrides = overrides with { Tempo = speed };
        if (options.Jit) overrides = overrides with { Jit = true };
        if (options.Limit is { } limit)
        {
            overrides = scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak
                ? overrides with { NativeInstructionBudget = limit }
                : overrides with { HostedInstructionLimit = limit };
        }
        if (options.Stats) overrides = overrides with { Statistics = true };
        if (options.GuestClock) overrides = overrides with { GuestClock = true };
        if (options.Drum25) overrides = overrides with { Drum25 = true };
        if (options.ClockProfile is { } clock) overrides = overrides with { HardwareClockProfile = clock };
        if (options.DeviceProfile is { } device) overrides = overrides with { NativeOsDeviceProfile = device };
        if (options.Buffered) overrides = overrides with { BufferedMemory = true };
        if (options.SupervisorHosted) overrides = overrides with { HostedSupervisorServices = true };
        if (options.SupervisorHardware) overrides = overrides with { ExecutionModel = MachineExecutionModel.Hardware };
        return overrides;
    }

    private static MachineFileParameters Describe(MachineJobConfiguration configuration)
    {
        LaunchOsFamily? family = configuration.NativeOs?.Trim().ToLowerInvariant() switch
        {
            "dubna" or "os" or "os-dubna" => LaunchOsFamily.Dubna,
            "dispak" or "os-dispak" => LaunchOsFamily.Dispak,
            _ => null,
        };
        LaunchMemoryConfiguration memory = configuration.MemoryConfiguration.ToLowerInvariant() switch
        {
            "extended512k" => LaunchMemoryConfiguration.Extended512K,
            "dubna128k" => LaunchMemoryConfiguration.Dubna128K,
            _ => LaunchMemoryConfiguration.Classical32K,
        };
        MachineExecutionModel model = configuration.ParseExecutionModel();
        ExecutionSpeed speed = configuration.ParseSpeed();
        HardwareClockBasis? clock = Enum.TryParse(configuration.HardwareClockProfile, true, out HardwareClockBasis parsedClock)
            ? parsedClock : null;
        NativeOsDeviceTimingPreset? device = Enum.TryParse(configuration.NativeOsDeviceProfile, true,
            out NativeOsDeviceTimingPreset parsedDevice) ? parsedDevice : null;
        return new MachineFileParameters(
            ExecutionModel: model,
            Speed: speed,
            MemoryConfiguration: memory,
            NativeOsFamily: family,
            InstructionLimit: configuration.InstructionLimit > 0 ? configuration.InstructionLimit : null,
            Drum25: configuration.Drum25,
            HasTiming: configuration.Timing is not null,
            HasMedia: configuration.Devices?.Media.Count > 0,
            HasJobs: configuration.Jobs.Count > 0,
            HasBootImage: configuration.BootImage is not null,
            HasReadyMarker: !string.IsNullOrWhiteSpace(configuration.ReadyMarker),
            HardwareClockProfile: clock,
            NativeOsDeviceProfile: device);
    }

    private static int RunHosted(ResolvedLaunchPlan plan, Options options)
    {
        if (options.Jobs.Count != 1)
            throw new ArgumentException("Hosted launch requires exactly one .dub job file.");
        var runArgs = new List<string> { options.Jobs[0] };
        runArgs.Add("--speed");
        runArgs.Add(plan.Tempo.ToString().ToLowerInvariant());
        runArgs.Add("--limit");
        runArgs.Add(plan.Limits.HostedInstructionLimit.EffectiveValue.ToString());
        if (plan.GuestClock) runArgs.Add("--guest-clock");
        if (plan.CollectStatistics) runArgs.Add("--stats");
        if (plan.JitEnabled) runArgs.Add("--jit");
        if (options.Profile) runArgs.Add("--profile");
        if (!string.IsNullOrWhiteSpace(options.ConfigPath))
        {
            runArgs.Add("--config");
            runArgs.Add(options.ConfigPath);
        }
        if (plan.Machine.BufferedMemory) runArgs.Add("--buffered-memory");
        if (plan.Machine.HostedSupervisorServices)
        {
            runArgs.Add(plan.Machine.ExecutionModel == MachineExecutionModel.Hardware
                ? "--supervisor-hardware" : "--supervisor-hosted");
        }
        return new RunCommand().Execute(runArgs.ToArray());
    }

    private static int RunStandalone(ResolvedLaunchPlan plan, string? machinePath,
        MachineJobConfiguration? configuration, Options options)
    {
        if (machinePath is not null && configuration is not null && options.Jobs.Count == 0)
        {
            var args = new List<string> { machinePath };
            args.Add("--execution");
            args.Add(plan.Machine.ExecutionModel == MachineExecutionModel.Hardware ? "hardware" : "functional");
            args.Add("--speed");
            args.Add(plan.Tempo.ToString().ToLowerInvariant());
            args.Add("--limit");
            args.Add(plan.Limits.HostedInstructionLimit.EffectiveValue.ToString());
            if (plan.CollectStatistics) args.Add("--stats");
            return new MachineCommand().Execute(args.ToArray());
        }
        if (options.Jobs.Count == 1)
        {
            var runArgs = new List<string> { options.Jobs[0] };
            runArgs.Add("--speed");
            runArgs.Add(plan.Tempo.ToString().ToLowerInvariant());
            runArgs.Add("--limit");
            runArgs.Add(plan.Limits.HostedInstructionLimit.EffectiveValue.ToString());
            if (plan.GuestClock) runArgs.Add("--guest-clock");
            if (plan.CollectStatistics) runArgs.Add("--stats");
            if (plan.JitEnabled) runArgs.Add("--jit");
            if (plan.Machine.ExecutionModel == MachineExecutionModel.Hardware) runArgs.Add("--supervisor-hardware");
            return new RunCommand().Execute(runArgs.ToArray());
        }
        throw new ArgumentException("Standalone machine launch requires either a machine JSON without jobs " +
            "or exactly one program file.");
    }

    private static JitProcessorHook AttachNativeJit(NativeOsBootSession session, Options options)
    {
        var jit = Config.Load(options.ConfigPath).Jit;
        return JitProcessorHook.Attach(session.Machine.Cpu, new JitCacheOptions
        {
            CompileThreshold = jit.CompileThreshold,
            MaxBlockInstructions = jit.MaxBlockInstructions,
            Profile = jit.Profile,
        });
    }

    private static int RunNativeOs(ResolvedLaunchPlan plan, MachineJobConfiguration configuration,
        Options options)
    {
        bool dispak = plan.OsFamily == LaunchOsFamily.Dispak;
        var inputs = new List<NativeOsJobInput>();
        foreach (string job in options.Jobs)
        {
            string full = Path.GetFullPath(job);
            if (!File.Exists(full)) throw new FileNotFoundException("Job file not found: " + full);
            string text = File.ReadAllText(full).TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("The .dub task is empty: " + job);
            string name = Path.GetFileName(full);
            if (dispak)
            {
                inputs.Add(new NativeOsJobInput("paperTape", DispakJobTape.Encode(text), 0, name));
            }
            else
            {
                string? deckError = NativeCardDeckText.ValidateDeck(text);
                if (deckError is not null)
                    throw new ArgumentException($"The .dub deck cannot be punched for OS Dubna ({job}): {deckError}");
                inputs.Add(new NativeOsJobInput("card", text, 0, name));
            }
        }

        long sessionBudget = plan.Limits.NativeInstructionBudget.EffectiveValue;
        if (sessionBudget <= 0) sessionBudget = NativeOsBootSession.DefaultInstructionBudget;
        var bootOptions = new NativeOsBootOptions
        {
            ExecutionModel = plan.Machine.ExecutionModel,
            Speed = plan.Tempo,
            InstructionBudget = sessionBudget,
            PrinterUnits = options.Printers ?? 1,
            ChunkInstructions = 100_000,
            ClockBasis = plan.Machine.ExecutionModel == MachineExecutionModel.Hardware
                ? plan.Machine.Timing.HardwareClockProfile : null,
            DeviceTimingPreset = plan.Machine.ExecutionModel == MachineExecutionModel.Hardware
                ? plan.Machine.Timing.DeviceTimingProfile : null,
            Drum25 = plan.Machine.Devices.Drum25,
            AdditionalJobs = inputs.Count > 0 ? inputs : null,
        };
        NativeOsBootSession session = NativeOsBootSession.Create(configuration, bootOptions);
        using JitProcessorHook? jitHook = plan.JitEnabled ? AttachNativeJit(session, options) : null;
        Action<NativeOsBootProgress>? progress = options.Quiet ? null : sample =>
        {
            if (sample.State is "planner" or "dispak-ready" or "card-job" or "dispak-job" or "dispak-printed")
                Console.Error.WriteLine($"[launch] {sample.Phase,-11} instr={sample.Instructions,12} {sample.State}");
        };
        session.Prepare(progress);
        long remaining = sessionBudget;
        LoadResult result = RunOperatorStep(session, ref remaining, progress);
        int printerSeen = 0;
        if (!options.Json)
        {
            Console.Write(session.ConsoleText);
            if (!session.ConsoleText.EndsWith('\n')) Console.WriteLine();
            PrintPrinterLines(session, ref printerSeen);
        }

        bool exitedWithError = false;
        if (options.KeepOs || plan.KeepOsReady)
        {
            using StreamReader? script = options.Script is null ? null : new StreamReader(options.Script);
            TextReader reader = script ?? Console.In;
            bool paused = false;
            while (true)
            {
                string? raw = reader.ReadLine();
                if (raw is null) break;
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line is "exit" or "quit") break;
                if (line == "queue")
                {
                    PrintQueue(session, options);
                    continue;
                }
                if (line == "status")
                {
                    if (options.Json)
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            command = "status", phase = session.Phase.ToString(), plannerReached = session.PlannerReached,
                            isLive = session.IsLive, jobs = session.Jobs.Count, instructions = session.Instructions,
                            revision = session.JobsRevision,
                        }));
                    else
                        Console.WriteLine($"state={session.Phase} planner={session.PlannerReached} " +
                            $"live={session.IsLive} jobs={session.Jobs.Count} instructions={session.Instructions}");
                    continue;
                }
                if (line == "pause-queue")
                {
                    paused = true;
                    Console.WriteLine("Queue paused: current job continues, next jobs wait.");
                    continue;
                }
                if (line == "resume-queue")
                {
                    paused = false;
                    Console.WriteLine("Queue resumed.");
                    if (!session.AllJobsCompleted) result = RunPending(session, ref remaining, progress, options, ref printerSeen);
                    continue;
                }
                if (line is "drain" or "run")
                {
                    paused = false;
                    if (!session.AllJobsCompleted) result = RunPending(session, ref remaining, progress, options, ref printerSeen);
                    continue;
                }
                if (line.StartsWith("add ", StringComparison.Ordinal))
                {
                    string path = line[4..].Trim().Trim('"');
                    if (path.Length == 0) { Console.Error.WriteLine("Usage: add <file.dub>"); exitedWithError = true; continue; }
                    string full = Path.GetFullPath(path);
                    if (!File.Exists(full)) { Console.Error.WriteLine("File not found: " + full); exitedWithError = true; continue; }
                    string text = File.ReadAllText(full).TrimStart('\uFEFF');
                    if (string.IsNullOrWhiteSpace(text)) { Console.Error.WriteLine("The .dub task is empty."); exitedWithError = true; continue; }
                    string payload;
                    try { payload = dispak ? DispakJobTape.Encode(text) : ValidateCardText(text); }
                    catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); exitedWithError = true; continue; }
                    int index = session.EnqueueJob(new NativeOsJobInput(dispak ? "paperTape" : "card", payload, 0,
                        Path.GetFileName(full)));
                    if (options.Json)
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            command = "add", accepted = true, index, name = Path.GetFileName(full),
                            revision = session.JobsRevision, paused,
                        }));
                    else
                        Console.WriteLine($"Queued [{index}] {Path.GetFileName(full)}");
                    if (!paused) result = RunPending(session, ref remaining, progress, options, ref printerSeen);
                    continue;
                }
                Console.Error.WriteLine("Unknown command. Use add FILE, queue, pause-queue, resume-queue, status, exit.");
                exitedWithError = true;
            }
        }
        PrintFinal(session, plan, options, printerSeen);
        if (exitedWithError) return 1;
        if (result.ErrorMessage is not null || session.Phase == NativeOsBootPhase.Failed) return 1;
        if (!session.PlannerReached) return 2;
        if (!session.AllJobsCompleted) return 3;
        return 0;
    }

    private static string ValidateCardText(string text)
    {
        string? error = NativeCardDeckText.ValidateDeck(text);
        return error is null ? text : throw new ArgumentException("The .dub deck cannot be punched for OS Dubna: " + error);
    }

    private static LoadResult RunPending(NativeOsBootSession session, ref long remaining,
        Action<NativeOsBootProgress>? progress, Options options, ref int printerSeen)
    {
        int beforeCompleted = session.Jobs.Count(job => job.Completed || job.Failed);
        LoadResult result = RunOperatorStep(session, ref remaining, progress);
        if (!options.Json)
        {
            foreach (NativeOsJobResult job in session.Jobs.Skip(beforeCompleted))
            {
                string status = job.Failed ? "failed" : job.Completed ? "completed" : job.Started ? "running" : "pending";
                Console.WriteLine($"Job [{job.Index}] {job.Name ?? "(unnamed)"}: {status}" +
                    (job.Failed && job.ErrorMessage is { } error ? " — " + error : ""));
            }
            PrintPrinterLines(session, ref printerSeen);
        }
        else
        {
            foreach (NativeOsJobResult job in session.Jobs.Skip(beforeCompleted).Where(job => job.Completed || job.Failed))
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    command = "job", job.Index, job.Name, job.Completed, job.Failed, job.ErrorMessage,
                    job.StartInstruction, job.EndInstruction,
                }));
        }
        return result;
    }

    private static LoadResult RunOperatorStep(NativeOsBootSession session, ref long remaining,
        Action<NativeOsBootProgress>? progress)
    {
        if (remaining <= 0)
            return LoadResult.Failed("Native instruction budget exhausted for this session.", session.Machine.Cpu.K,
                session.Instructions);
        long before = session.Instructions;
        LoadResult result = session.RunOperator(remaining, progress);
        long spent = Math.Max(0, session.Instructions - before);
        remaining = Math.Max(0, remaining - spent);
        return result;
    }

    private static void PrintQueue(NativeOsBootSession session, Options options)
    {
        if (options.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                command = "queue", revision = session.JobsRevision,
                jobs = session.Jobs.Select(job => new
                {
                    job.Index, job.Kind, job.Name, job.Started, job.Completed, job.Failed, job.ErrorMessage,
                }),
            }));
            return;
        }
        if (session.Jobs.Count == 0)
        {
            Console.WriteLine("Queue is empty.");
            return;
        }
        foreach (NativeOsJobResult job in session.Jobs)
        {
            string status = job.Failed ? "failed" : job.Completed ? "done" : job.Started ? "running" : "pending";
            Console.WriteLine($"[{job.Index}] {job.Name ?? "(unnamed)"} — {status}");
        }
    }

    private static void PrintPrinterLines(NativeOsBootSession session, ref int seen)
    {
        IReadOnlyList<string> lines = session.PrinterLines;
        for (int index = seen; index < lines.Count; index++) Console.Write(lines[index]);
        seen = lines.Count;
    }

    private static void PrintFinal(NativeOsBootSession session, ResolvedLaunchPlan plan, Options options, int printerSeen)
    {
        if (options.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                scenario = plan.Scenario.ToString(),
                preset = plan.PresetId,
                environment = plan.Environment.ToString(),
                osFamily = plan.OsFamily.ToString(),
                executionModel = plan.Machine.ExecutionModel.ToString(),
                speed = plan.Tempo.ToString(),
                keepOsReady = plan.KeepOsReady,
                phase = session.Phase.ToString(),
                plannerReached = session.PlannerReached,
                isLive = session.IsLive,
                jobCount = session.Jobs.Count,
                jobs = session.Jobs,
                instructions = session.Instructions,
                console = session.ConsoleText,
                printerLines = session.PrinterLines,
            }, new JsonSerializerOptions { WriteIndented = true }));
            return;
        }
        _ = printerSeen;
        if (!options.Quiet)
            Console.Error.WriteLine($"[launch] {plan.Scenario}/{plan.Environment} " +
                $"model={plan.Machine.ExecutionModel} speed={plan.Tempo} " +
                $"jobs={session.Jobs.Count} completed={session.Jobs.Count(job => job.Completed)} " +
                $"failed={session.Jobs.Count(job => job.Failed)} instructions={session.Instructions}");
    }

    private static void PrintIssues(LaunchResolution resolution)
    {
        foreach (LaunchIssue issue in resolution.Issues)
        {
            string parameters = issue.Parameters is null
                ? "" : " (" + string.Join(", ", issue.Parameters.Select(pair => pair.Key + "=" + pair.Value)) + ")";
            TextWriter writer = issue.Severity == LaunchIssueSeverity.Error ? Console.Error : Console.Out;
            writer.WriteLine($"{issue.Severity} {issue.Code}@{issue.Field}{parameters}");
        }
    }

    private static MachineExecutionModel ParseExecution(string value) => value switch
    {
        "functional" => MachineExecutionModel.Functional,
        "hardware" => MachineExecutionModel.Hardware,
        _ => throw new ArgumentException("execution model must be 'functional' or 'hardware'."),
    };
}
