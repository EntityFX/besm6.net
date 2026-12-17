using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Runtime;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Jit.Contracts;
using Besm6.Jit.Emit;

Console.OutputEncoding = new UTF8Encoding(false);

string deck = Path.GetFullPath(Path.Combine("examples", "whetstone-longbottom-forex.dub"));
string? outputPath = null;
bool jit = false;
int threshold = 1024;
int maxBlockInstructions = 64;
long limit = 0;
string speedName = "max";
string machineModel = "dubna";
for (int index = 0; index < args.Length; index++)
{
    switch (args[index])
    {
        case "--deck": deck = Path.GetFullPath(args[++index]); break;
        case "--output": outputPath = args[++index]; break;
        case "--jit": jit = true; break;
        case "--threshold": threshold = int.Parse(args[++index]); break;
        case "--max-block": maxBlockInstructions = int.Parse(args[++index]); break;
        case "--limit": limit = long.Parse(args[++index]); break;
        case "--speed": speedName = args[++index]; break;
        case "--buffered": machineModel = "buffered"; break;
        case "--supervisor-functional": machineModel = "supervisor-functional"; break;
        case "--machine-model": machineModel = args[++index]; break;
        default: throw new ArgumentException($"Unknown argument: {args[index]}");
    }
}
if (!ExecutionSpeedNames.TryParse(speedName, out ExecutionSpeed speed))
    throw new ArgumentException($"Invalid speed: {speedName}");

var config = Config.Load();
config.Speed = speed;
config.GuestClock = true;
config.UseWallClock = false;
config.DefaultLimit = limit;
config.MemoryWatchpointBatching = jit;
bool buffered = string.Equals(machineModel, "buffered", StringComparison.OrdinalIgnoreCase);
bool supervisor = string.Equals(machineModel, "supervisor-functional", StringComparison.OrdinalIgnoreCase);
bool hardware = string.Equals(machineModel, "hardware", StringComparison.OrdinalIgnoreCase);
bool nativeFunctional = string.Equals(machineModel, "native-functional", StringComparison.OrdinalIgnoreCase);
bool nativeOs = hardware || nativeFunctional;
if (machineModel is not ("dubna" or "buffered" or "supervisor-functional" or "hardware" or "native-functional"))
    throw new ArgumentException($"Unsupported machine model: {machineModel}");
config.BufferedMemory = buffered;
config.SupervisorHostedServices = supervisor;

JitProcessorHook? hook = null;
var guestOutput = new StringBuilder();
var watch = new Stopwatch();
TimeSpan cpuBefore = default, cpuAfter = default;
LoadResult result;
ExecutionStatistics? stats = null;
MachineCore machine;
long completedInstructions;
string? nativePrinterText = null;
string? hardwareTempDirectory = null;
bool? cardJobCompleted = null;
NativeOsBootPhase? nativePhase = null;
try
{
    if (nativeOs)
    {
        string? media = NativeDubnaBoot.FindOsDubnaMediaDirectory()
            ?? throw new InvalidOperationException("os-dubna pristine media are not available; set BESM6_OSDUBNA_IMAGES.");
        hardwareTempDirectory = RepositoryPaths.ArtifactDirectory("probes", "whet-hw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(hardwareTempDirectory);
        foreach (string name in new[] { "disk11.bin", "disk9.bin", "dubdrum1.bin", "dubdrum2.bin" })
            File.Copy(Path.Combine(media, name), Path.Combine(hardwareTempDirectory, name));
        string Media(string name) => Path.Combine(hardwareTempDirectory!, name);
        string cardDeckPath = Path.Combine(hardwareTempDirectory, "whetstone-native.dub");
        string[] source = File.ReadAllLines(deck, Encoding.UTF8);
        var cardDeck = new List<string> { "*NAME WHETS", "*FORTRAN" };
        for (int index = 2; index < source.Length; index++)
        {
            string line = source[index];
            if (line.StartsWith('C') || line.StartsWith('c') || string.IsNullOrWhiteSpace(line))
                continue;
            cardDeck.Add(line);
        }
        File.WriteAllText(cardDeckPath, string.Join('\n', cardDeck) + "\n", new UTF8Encoding(false));
        long budget = limit > 0 ? limit : 400_000_000;
        var job = new MachineJobConfiguration
        {
            ExecutionModel = nativeFunctional ? "functional" : "hardware",
            NativeOs = "dubna",
            Drum25 = true,
            MemoryConfiguration = "dubna128k",
            EntryAddress = 512,
            ControlFlags = 1027,
            InstructionLimit = budget,
            Devices = new MachineDeviceConfiguration
            {
                Media =
                [
                    new() { Role = "dd-drum0", Kind = "drum", Unit = 1, VolumeId = 20,
                        File = Media("dubdrum2.bin"), ReadOnly = false, AllowUnwritten = true },
                    new() { Role = "ms-drums-21-22", Kind = "drum", Unit = 0, VolumeId = 21,
                        File = Media("dubdrum1.bin"), ReadOnly = false, AllowUnwritten = true },
                    new() { Role = "job-drum1", Kind = "drum", Unit = 0, VolumeId = 10,
                        File = Media("dubdrum1.bin"), ReadOnly = false, AllowUnwritten = true },
                    new() { Role = "disk0-ms-and-catalogs", Kind = "disk", Unit = 0, VolumeId = 0,
                        File = Media("disk9.bin"), ReadOnly = false, AllowUnwritten = true },
                    new() { Role = "disk4-libraries", Kind = "disk", Unit = 4, VolumeId = 4,
                        File = Media("disk11.bin"), ReadOnly = false, AllowUnwritten = true },
                    new() { Role = "card-deck-whetstone", Kind = "card", Unit = 0, VolumeId = 0,
                        File = cardDeckPath, ReadOnly = true, AllowUnwritten = true },
                ]
            }
        };
        var boot = NativeOsBootSession.Create(job, new NativeOsBootOptions
        {
            ExecutionModel = nativeFunctional ? MachineExecutionModel.Functional : MachineExecutionModel.Hardware,
            Speed = speed,
            InstructionBudget = budget,
            CardJobTimeoutInstructions = Math.Max(budget, 300_000_000),
            PrinterUnits = 2,
            ChunkInstructions = 10_000,
        });
        machine = boot.Machine;
        if (jit)
            hook = AttachHook(machine, threshold, maxBlockInstructions);
        watch.Start();
        cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        var steps = boot.Prepare();
        if (!steps.All(step => step.Success))
            throw new InvalidOperationException("Native OS prepare failed: " + string.Join("; ", steps));
        result = boot.RunOperator(budget);
        cpuAfter = Process.GetCurrentProcess().TotalProcessorTime;
        watch.Stop();
        completedInstructions = boot.Instructions;
        nativePrinterText = string.Join(Environment.NewLine, boot.PrinterLines);
        guestOutput.Append(nativePrinterText);
        cardJobCompleted = boot.CardJobCompleted;
        nativePhase = boot.Phase;
    }
    else
    {
        var settings = new RunSessionSettings(
            speed,
            limit,
            GuestClock: true,
            BufferedMemory: buffered,
            SupervisorHostedServices: supervisor,
            CollectStatistics: true,
            UseWallClock: false);
        MachineRunSession session = MachineFactory.CreateRunSession(config, settings);
        machine = session.Machine;
        DubnaLoader loader = session.Loader;
        loader.LoopDetect = false;
        loader.HangDetect = false;
        loader.CollectStatistics = true;
        loader.Output = text => guestOutput.Append(text);
        loader.TerminalOutput = text => guestOutput.Append(text);
        if (jit)
        {
            // Hosted FOREX arms a debug memory watch (E67); MemoryWatchpointBatching is
            // set through Config, preserving watch checks while using the unobserved path.
            hook = AttachHook(machine, threshold, maxBlockInstructions);
        }
        watch.Start();
        cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        result = loader.RunScript(deck);
        cpuAfter = Process.GetCurrentProcess().TotalProcessorTime;
        watch.Stop();
        stats = loader.Statistics;
        completedInstructions = stats?.CompletedInstructions ?? result.Instructions;
    }
    if (outputPath is not null)
        File.WriteAllText(outputPath, guestOutput.ToString(), new UTF8Encoding(false));

    string memoryHash = ComputeMemoryHash(machine);
    JsonSerializerOptions jsonOptions = new() { WriteIndented = true };
    double elapsed = stats?.ElapsedSeconds ?? watch.Elapsed.TotalSeconds;
    var report = new
    {
        mode = jit ? "jit" : "interpreter",
        deck,
        machineModel,
        memoryModel = machine.MemoryModel.ToString(),
        speed = speedName,
        timeScale = "guest-clock",
        threshold = jit ? threshold : (int?)null,
        maxBlockInstructions = jit ? maxBlockInstructions : (int?)null,
        success = nativeOs ? result.ErrorMessage is null && (cardJobCompleted ?? true) &&
            nativePhase is not NativeOsBootPhase.Failed : result.Success,
        stopped = result.Stopped,
        limitExceeded = result.LimitExceeded,
        error = result.ErrorMessage,
        instructions = completedInstructions,
        wallSeconds = Math.Round(watch.Elapsed.TotalSeconds, 6),
        cpuSeconds = Math.Round((cpuAfter - cpuBefore).TotalSeconds, 6),
        statsElapsedSeconds = Math.Round(elapsed, 6),
        hostMips = elapsed <= 0
            ? (double?)null
            : Math.Round(completedInstructions / elapsed / 1_000_000.0, 3),
        completedInstructions,
        modelCycles = stats?.ModelCycles,
        hardwareNanoseconds = machine.ExecutionModel == MachineExecutionModel.Hardware
            ? machine.HardwareTimeline.Now.Nanoseconds : (ulong?)null,
        nativePhase = nativePhase?.ToString(),
        cardJobCompleted,
        printerLines = nativePrinterText is null ? (int?)null : nativePrinterText.Split('\n').Length,
        allocatedBytes = stats?.AllocatedBytes,
        gen0Collections = stats?.Gen0Collections,
        finalK = machine.Cpu.K,
        finalA = machine.Cpu.A.Value,
        finalY = machine.Cpu.Y.Value,
        finalR = machine.Cpu.R,
        finalRightHalf = machine.Cpu.RightInstruction,
        finalM = Enumerable.Range(0, 16).Select(machine.Cpu.GetM).ToArray(),
        memorySha256 = memoryHash,
        outputLength = guestOutput.Length,
        jit = hook is null ? null : JitReport(hook, completedInstructions),
    };
    Console.WriteLine(JsonSerializer.Serialize(report, jsonOptions));
}
finally
{
    hook?.Dispose();
    if (hardwareTempDirectory is not null && Directory.Exists(hardwareTempDirectory))
        Directory.Delete(hardwareTempDirectory, recursive: true);
}

static JitProcessorHook AttachHook(MachineCore machine, int threshold, int maxBlockInstructions) =>
    JitProcessorHook.Attach(machine.Cpu, new JitCacheOptions
    {
        CompileThreshold = threshold,
        MaxBlockInstructions = maxBlockInstructions,
        Profile = "dubna-core",
    });

static object JitReport(JitProcessorHook hook, long instructions) => new
{
    hookCalls = hook.Stats.HookCalls,
    jitBlocksExecuted = hook.Stats.JitBlocksExecuted,
    jitInstructionsExecuted = hook.Stats.JitInstructionsExecuted,
    fallbackBlocksExecuted = hook.Stats.FallbackBlocksExecuted,
    fallbackInstructionsExecuted = hook.Stats.FallbackInstructionsExecuted,
    jitInstructionShare = instructions > 0
        ? Math.Round((double)hook.Stats.JitInstructionsExecuted / instructions, 4)
        : 0,
    fallbackAttempts = hook.Stats.FallbackAttempts,
    warmingFallbacks = hook.Stats.WarmingFallbacks,
    unsupportedFallbacks = hook.Stats.UnsupportedFallbacks,
    failedFallbackAttempts = hook.Stats.FailedFallbackAttempts,
    codeModifiedExits = hook.Stats.CodeModifiedExits,
    stopExits = hook.Stats.StopExits,
    watchAborts = hook.Stats.WatchAborts,
    privilegedFallbacks = hook.Stats.PrivilegedFallbacks,
    exceptions = hook.Stats.Exceptions,
    cacheEntries = hook.CacheEntryCount,
    lookups = hook.CacheStats.Lookups,
    hits = hook.CacheStats.Hits,
    misses = hook.CacheStats.Misses,
    observations = hook.CacheStats.Observations,
    compilations = hook.CacheStats.Compilations,
    invalidations = hook.CacheStats.Invalidations,
    unsupported = hook.CacheStats.Unsupported,
    compilationFailures = hook.CacheStats.CompilationFailures,
    compileMilliseconds = Math.Round(hook.CacheStats.CompileMilliseconds, 3),
};

static string ComputeMemoryHash(MachineCore machine)
{
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    if (machine.MappedMemory is { } mapped)
    {
        Span<byte> raw = stackalloc byte[8];
        for (uint address = 0; address < mapped.PhysicalMemory.CapacityWords; address++)
        {
            BitConverter.TryWriteBytes(raw, mapped.PhysicalMemory.ReadRaw(address).RawValue);
            hash.AppendData(raw);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    Span<byte> buffer = stackalloc byte[6];
    for (uint address = 0; address < 32768; address++)
    {
        ulong value = machine.Memory.Read(address).Value & 0xFFFFFFFFFFFFUL;
        buffer[5] = (byte)value;
        buffer[4] = (byte)(value >> 8);
        buffer[3] = (byte)(value >> 16);
        buffer[2] = (byte)(value >> 24);
        buffer[1] = (byte)(value >> 32);
        buffer[0] = (byte)(value >> 40);
        hash.AppendData(buffer);
    }
    return Convert.ToHexString(hash.GetHashAndReset());
}
