using System;
using System.IO;
using System.Text;
using System.Text.Json.Serialization;
using Besm6.Architecture.Machine;
using Besm6.Runtime;
using Besm6.Assembler.Disassembly;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
namespace Besm6.Cli
{
    /// <summary>
    /// Команда `run` — загрузить и выполнить .dub файл.
    /// </summary>
    public sealed class RunCommand : ICommand
    {
        public string Name => "run";
        public string Description => "Load and execute a .dub job script";
        public string Usage => RunOptions.Usage;

        public int Execute(string[] args)
        {
            if (args.Length >= 1 && args[0] is "--help" or "-h")
            {
                Console.WriteLine($"Usage: {Usage}");
                return 0;
            }
            if (args.Length < 1)
            {
                Console.Error.WriteLine($"Usage: {Usage}");
                return 1;
            }
            if (args.Any(argument => argument == "--preset" ||
                    argument.StartsWith("--preset=", StringComparison.Ordinal)))
                return new LaunchCommand().Execute(args, fromRun: true);

            if (!RunOptions.TryParse(args, out var options, out string? error))
            {
                Console.Error.WriteLine(error);
                return 1;
            }
            string jobFile = options.JobFile;
            bool trace = options.Trace;
            string? regsFile = options.RegistersFile;
            string? memDumpFile = options.MemoryDumpFile;
            long memDumpAt = options.MemoryDumpAt;
            int memDumpCount = options.MemoryDumpCount;
            bool profile = options.Profile;
            bool stats = options.Stats;
            bool memDumpDone = false;
            ulong[]? capturedDump = null;

            StreamWriter? regsWriter = null;
            try
            {
                Config cfg = options.LoadConfiguration();
                MachineCore machine;
                DubnaLoader loader;
                if (options.SupervisorHardware)
                {
                    long hardwareLimit = options.Limit ?? cfg.DefaultLimit;
                    bool hostedHardware = DubnaLoader.RequiresHostedSupervisorToolchain(jobFile);
                    machine = hostedHardware
                        ? HardwareSupervisorDefaults.CreateHostedHardwareMachine(cfg.Speed, hardwareLimit)
                        : HardwareSupervisorDefaults.Create(cfg.Speed, hardwareLimit)
                            .CreateMachine(MachineExecutionModel.Hardware);
                    loader = MachineFactory.CreateLoader(cfg, machine,
                        MachineFactory.ValidateRuntimeAssets(cfg));
                    loader.InstructionLimit = hardwareLimit;
                    loader.CollectStatistics = options.Stats;
                }
                else
                {
                    var session = MachineFactory.CreateRunSession(cfg, options.SessionSettings(cfg));
                    machine = session.Machine;
                    loader = session.Loader;
                }
                loader.Verbose = options.Verbose;
                loader.LoopDetect = options.LoopDetect && !options.NoLoopDetect;
                loader.HangDetect = options.HangDetect && !options.NoHangDetect;
                using JitProcessorHook? jitHook = options.Jit
                    ? JitProcessorHook.Attach(machine.Cpu, new JitCacheOptions
                    {
                        CompileThreshold = cfg.Jit.CompileThreshold,
                        MaxBlockInstructions = cfg.Jit.MaxBlockInstructions,
                        Profile = cfg.Jit.Profile,
                    })
                    : null;

                OpcodeProfiler? opcodeProfiler = null;
                if (profile)
                {
                    // Профайлер опкодов: read-only хук, Gate A (семантика инструкций) не затрагивается.
                    opcodeProfiler = new OpcodeProfiler();
                }

                // Count completed instructions without allocating register traces. Detach after one snapshot.
                Action<Besm6.Architecture.Isa.Opcode>? dumpObserver = null;
                if (memDumpFile != null && memDumpAt >= 0)
                {
                    long seen = 0;
                    dumpObserver = rec =>
                    {
                        if (memDumpAt < 0) return;      // снимок уже сделан
                        if (++seen < memDumpAt) return;
                        capturedDump = RunOutput.DumpMemory(machine, memDumpFile, memDumpCount, decode: false);
                        memDumpAt = -1;
                        memDumpDone = true;
                        machine.Cpu.InstructionExecuted -= dumpObserver;
                    };
                    machine.Cpu.InstructionExecuted += dumpObserver;
                }

                if (opcodeProfiler != null)
                    loader.InstructionExecuted = opcode => opcodeProfiler.Observe((uint)opcode);

                if (trace)
                {
                    loader.InstructionTrace = (k, word) =>
                    {
                        string dis = Disassembler.DisasmWord((long)word);
                        Console.WriteLine($"  K=0{k:X5}  {dis}");
                    };
                }

                if (regsFile != null)
                {
                    regsWriter = new StreamWriter(regsFile, false, new UTF8Encoding(false));
                    Action<string> sink = line => regsWriter!.WriteLine(line);
                    loader.InstructionTraceHook = (k, rf, rk, op) =>
                        sink(RunOutput.OctK(k) + " " + (rf ? "R" : "L") + ": " + RunOutput.OctalInstr(rk));
                    loader.RegisterTrace = (name, val) => sink(RunOutput.RegLine(name, val));
                }

                LoadResult result;
                Besm6.Runtime.Execution.ExecutionStatistics? hardwareStatistics = null;
                if (options.SupervisorHardware)
                {
                    loader.LoadScript(jobFile);
                    try
                    {
                        var hardwareRun = machine.RunInstructions(loader.InstructionLimit, cfg.Speed, options.Stats);
                        result = hardwareRun.Outcome;
                        hardwareStatistics = hardwareRun.Statistics;
                    }
                    finally { loader.FinishOutput(); }
                }
                else result = loader.RunScript(jobFile);
                Console.WriteLine(result);
                if (capturedDump is not null) RunOutput.WriteDecodedDump(capturedDump, memDumpFile!);
                if (options.MachineState)
                {
                    var json = new System.Text.Json.JsonSerializerOptions
                        { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
                    json.Converters.Add(new JsonStringEnumConverter());
                    Console.WriteLine("Machine state: " + System.Text.Json.JsonSerializer.Serialize(
                        machine.InspectRegisters(), json));
                }

                if (memDumpFile != null && !memDumpDone)
                    RunOutput.DumpMemory(machine, memDumpFile, memDumpCount);

                if (opcodeProfiler != null)
                    Console.Write(opcodeProfiler.FormatSummary());

                var statistics = hardwareStatistics ?? loader.Statistics;
                if (stats && statistics is { } measured) RunOutput.WriteStatistics(machine, measured);
                if (statistics is { OriginalTempoMet: false })
                    Console.Error.WriteLine("Original speed target not met: host execution is slower than modeled BESM-6 time.");

                if (result.Success) return 0;
                if (result.LimitExceeded)
                {
                    Console.Error.WriteLine("Simulation did not terminate (instruction limit reached).");
                    return 2;
                }
                return 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return 1;
            }
            finally
            {
                regsWriter?.Flush();
                regsWriter?.Dispose();
            }
        }


    }
}
