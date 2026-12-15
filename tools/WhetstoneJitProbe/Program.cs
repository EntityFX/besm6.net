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

Console.OutputEncoding = new UTF8Encoding(false);

string deck = Path.GetFullPath(Path.Combine("examples", "whetstone-longbottom-forex.dub"));
string? outputPath = null;
bool jit = false;
int threshold = 8192;
int maxBlockInstructions = 64;
long limit = 0;
string speedName = "max";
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

var settings = new RunSessionSettings(
    speed,
    limit,
    GuestClock: true,
    CollectStatistics: true,
    UseWallClock: false);
MachineRunSession session = MachineFactory.CreateRunSession(config, settings);
MachineCore machine = session.Machine;
DubnaLoader loader = session.Loader;
loader.LoopDetect = false;
loader.HangDetect = false;
loader.CollectStatistics = true;

var guestOutput = new StringBuilder();
loader.Output = text => guestOutput.Append(text);
loader.TerminalOutput = text => guestOutput.Append(text);

JitProcessorHook? hook = null;
if (jit)
{
    // Hosted FOREX arms a debug memory watch (E67); MemoryWatchpointBatching is
    // set through Config, preserving watch checks while using the unobserved path.
    hook = JitProcessorHook.Attach(machine.Cpu, new JitCacheOptions
    {
        CompileThreshold = threshold,
        MaxBlockInstructions = maxBlockInstructions,
        Profile = "dubna-core",
    });
}

var watch = Stopwatch.StartNew();
TimeSpan cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
LoadResult result = loader.RunScript(deck);
TimeSpan cpuAfter = Process.GetCurrentProcess().TotalProcessorTime;
watch.Stop();
ExecutionStatistics? stats = loader.Statistics;
if (outputPath is not null)
    File.WriteAllText(outputPath, guestOutput.ToString(), new UTF8Encoding(false));

string memoryHash = ComputeMemoryHash(machine);
JsonSerializerOptions jsonOptions = new() { WriteIndented = true };
var report = new
{
    mode = jit ? "jit" : "interpreter",
    deck,
    speed = speedName,
    timeScale = "guest-clock",
    threshold = jit ? threshold : (int?)null,
    maxBlockInstructions = jit ? maxBlockInstructions : (int?)null,
    success = result.Success,
    stopped = result.Stopped,
    limitExceeded = result.LimitExceeded,
    error = result.ErrorMessage,
    instructions = result.Instructions,
    wallSeconds = Math.Round(watch.Elapsed.TotalSeconds, 6),
    cpuSeconds = Math.Round((cpuAfter - cpuBefore).TotalSeconds, 6),
    statsElapsedSeconds = stats is null ? (double?)null : Math.Round(stats.ElapsedSeconds, 6),
    hostMips = stats is null || stats.ElapsedSeconds <= 0
        ? (double?)null
        : Math.Round(stats.CompletedInstructions / stats.ElapsedSeconds / 1_000_000.0, 3),
    completedInstructions = stats?.CompletedInstructions,
    modelCycles = stats?.ModelCycles,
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
    jit = hook is null ? null : new
    {
        hookCalls = hook.Stats.HookCalls,
        jitBlocksExecuted = hook.Stats.JitBlocksExecuted,
        jitInstructionsExecuted = hook.Stats.JitInstructionsExecuted,
        fallbackBlocksExecuted = hook.Stats.FallbackBlocksExecuted,
        fallbackInstructionsExecuted = hook.Stats.FallbackInstructionsExecuted,
        jitInstructionShare = result.Instructions > 0
            ? Math.Round((double)hook.Stats.JitInstructionsExecuted / result.Instructions, 4)
            : 0,
        fallbackAttempts = hook.Stats.FallbackAttempts,
        warmingFallbacks = hook.Stats.WarmingFallbacks,
        unsupportedFallbacks = hook.Stats.UnsupportedFallbacks,
        failedFallbackAttempts = hook.Stats.FailedFallbackAttempts,
        codeModifiedExits = hook.Stats.CodeModifiedExits,
        stopExits = hook.Stats.StopExits,
        watchAborts = hook.Stats.WatchAborts,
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
    },
};

hook?.Dispose();
Console.WriteLine(JsonSerializer.Serialize(report, jsonOptions));

static string ComputeMemoryHash(MachineCore machine)
{
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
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


