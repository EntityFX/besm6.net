using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

namespace Besm6.Cli;

/// <summary>Immutable invocation data, separated from machine creation and execution.</summary>
internal sealed record RunOptions
{
    internal const string Usage = "besm6 run <file.dub> [--supervisor-functional|--supervisor-hosted|--supervisor-hardware] [--execution functional|hardware] [--speed original|max|virtual] [--stats] [--guest-clock] [--machine-state] [--limit N (0 = unlimited)] [--verbose] [--trace] [--dump-mem FILE] [--dump-mem-at N] [--dump-mem-count N] [--no-wall-clock] [--no-loop-detect] [--hang-detect|--no-hang-detect] [--profile] [--jit] [--config path]";
    internal string JobFile { get; init; } = string.Empty;
    internal long? Limit { get; init; }
    internal bool Verbose { get; init; }
    internal bool Trace { get; init; }
    internal string? ConfigPath { get; init; }
    internal string? RegistersFile { get; init; }
    internal string? MemoryDumpFile { get; init; }
    internal long MemoryDumpAt { get; init; }
    internal int MemoryDumpCount { get; init; }
    internal bool LoopDetect { get; init; }
    internal bool NoLoopDetect { get; init; }
    internal bool NoWallClock { get; init; }
    internal bool HangDetect { get; init; }
    internal bool NoHangDetect { get; init; }
    internal bool Profile { get; init; }
    internal bool Jit { get; init; }
    internal bool Stats { get; init; }
    internal bool GuestClock { get; init; }
    internal bool BufferedMemory { get; init; }
    internal bool SupervisorHostedServices { get; init; }
    internal bool SupervisorHardware { get; init; }
    internal bool MachineState { get; init; }
    internal ExecutionSpeed? SpeedOverride { get; init; }

    internal static bool TryParse(string[] args, out RunOptions options, out string? error)
    {
        options = new();
        error = null;
        if (args.Length == 0) { error = "Usage: " + Usage; return false; }
        foreach (string argument in args)
        {
            int equals = argument.IndexOf('=');
            string key = equals < 0 ? argument : argument[..equals];
            if (key is "--passes" or "--mflops" or "--ops" or "--loop-cycles" or
                "--baseline-cycles" or "--baseline-instructions")
            {
                error = $"Error: {key} has been removed. Guest benchmark programs calculate their own rating; use --guest-clock. General --stats and --profile remain available.";
                return false;
            }
        }
        string jobFile = args[0];
        long? limit = null;
        bool verbose = false;
        bool trace = false;
        string? configPath = null;
        string? regsFile = null;
        string? memDumpFile = null;
        long memDumpAt = -1;
        int memDumpCount = 0;
        bool loopDetect = false;
        bool noLoopDetect = false;
        bool noWallClock = false;
        bool hangDetect = false;
        bool noHangDetect = false;
        bool profile = false;
        bool jit = false;
        bool stats = false;
        bool guestClock = false;
        bool bufferedMemory = false, machineState = false, supervisorHostedServices = false, supervisorHardware = false;
        ExecutionSpeed? speedOverride = null;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--buffered-memory": bufferedMemory = true; break;
                case "--supervisor-hosted": supervisorHostedServices = true; break;
                case "--supervisor-functional": supervisorHostedServices = true; break;
                case "--supervisor-hardware": supervisorHardware = true; break;
                case "--execution":
                    if (++i >= args.Length)
                    {
                        error = "Error: --execution requires 'functional' or 'hardware'.";
                        return false;
                    }
                    switch (args[i])
                    {
                        case "functional": supervisorHostedServices = true; supervisorHardware = false; break;
                        case "hardware": supervisorHardware = true; supervisorHostedServices = false; break;
                        default:
                            error = "Error: --execution requires 'functional' or 'hardware'.";
                            return false;
                    }
                    break;
                case "--machine-state": machineState = true; break;
                case "--speed":
                    if (++i >= args.Length || !ExecutionSpeedNames.TryParse(args[i], out var parsedSpeed))
                    {
                        error = "Error: --speed requires 'original' or 'max' or 'virtual'.";
                        return false;
                    }
                    speedOverride = parsedSpeed;
                    break;
                case "--stats":
                    stats = true;
                    break;
                case "--guest-clock":
                    guestClock = true;
                    break;
                case "--limit" when i + 1 < args.Length:
                    if (!long.TryParse(args[++i], out var parsedLimit) || parsedLimit < 0)
                    {
                        error = "Error: --limit requires a non-negative integer (0 disables the limit).";
                        return false;
                    }
                    limit = parsedLimit;
                    break;
                case "--limit":
                    error = "Error: --limit requires a non-negative integer (0 disables the limit).";
                    return false;
                case "--verbose":
                    verbose = true;
                    break;
                case "--trace":
                    trace = true;
                    break;
                case "--dump-mem" when i + 1 < args.Length:
                    // Дамп памяти после прогона в стандартном формате (6 байт на слово) —
                    // для дизассемблирования образа ОС, реально исполнявшейся на БЭСМ-6.
                    memDumpFile = args[++i];
                    break;
                case "--dump-mem-at" when i + 1 < args.Length:
                    // Снимок памяти после N инструкций (нужно для дизассемблирования
                    // ОС: после завершения задания монитор затирает свой образ).
                    long.TryParse(args[++i], out memDumpAt);
                    break;
                case "--dump-mem-count" when i + 1 < args.Length:
                    int.TryParse(args[++i], out memDumpCount);
                    break;
                case "--trace-regs" when i + 1 < args.Length:
                    // регистров после каждого шага (см. трассировка print_instruction/
                    regsFile = args[++i];
                    break;
                case "--config" when i + 1 < args.Length:
                    configPath = args[++i];
                    break;
                case "--no-wall-clock":
                    // workload-и (CERNLIB a400/z005, MONSYS-задачи) используют значение
                    // DATE* в потоке управления, и реальные часы ломают воспроизводимость.
                    noWallClock = true;
                    break;
                case "--loop-detect":
                    // Включить эвристику spin-loop (отладка реальных зависаний).
                    loopDetect = true;
                    break;
                case "--no-loop-detect":
                    // Отключить эвристику spin-loop (по умолчанию и так выключена).
                    loopDetect = false;
                    noLoopDetect = true;
                    break;
                case "--hang-detect":
                    // Включить эвристику зависания явно.
                    hangDetect = true;
                    noHangDetect = false;
                    break;
                case "--no-hang-detect":
                    // Отключить эвристику зависания (500+ экстракодов без вывода) —
                    hangDetect = false;
                    noHangDetect = true;
                    break;
                case "--profile":
                    // Гистограмма опкодов + модельное время по таблице тактов БЭСМ-6.
                    profile = true;
                    break;
                case "--jit":
                    jit = true;
                    break;
                                    }
        }

        options = new RunOptions
        {
            JobFile = jobFile,
            Limit = limit,
            Verbose = verbose,
            Trace = trace,
            ConfigPath = configPath,
            RegistersFile = regsFile,
            MemoryDumpFile = memDumpFile,
            MemoryDumpAt = memDumpAt,
            MemoryDumpCount = memDumpCount,
            LoopDetect = loopDetect,
            NoLoopDetect = noLoopDetect,
            NoWallClock = noWallClock,
            HangDetect = hangDetect,
            NoHangDetect = noHangDetect,
            Profile = profile,
            Jit = jit,
            Stats = stats,
            GuestClock = guestClock,
            BufferedMemory = bufferedMemory,
            SupervisorHostedServices = supervisorHostedServices,
            SupervisorHardware = supervisorHardware,
            MachineState = machineState,
            SpeedOverride = speedOverride,
        };
        return true;
    }

    internal Config LoadConfiguration()
    {
        var config = Config.Load(ConfigPath);
        if (SpeedOverride is ExecutionSpeed speed) config.Speed = speed;
        if (GuestClock) config.GuestClock = true;
        if (BufferedMemory) config.BufferedMemory = true;
        if (SupervisorHostedServices) config.SupervisorHostedServices = true;
        return config;
    }

    internal RunSessionSettings SessionSettings(Config config) => new(
        config.Speed,
        Limit ?? config.DefaultLimit,
        config.GuestClock,
        config.BufferedMemory,
        config.SupervisorHostedServices,
        CollectStatistics: Stats,
        UseWallClock: NoWallClock ? false : null);

}
