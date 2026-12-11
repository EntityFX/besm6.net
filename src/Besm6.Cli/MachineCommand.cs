using System.Text.Json;
using System.Text.Json.Serialization;
using Besm6.Processor.Cpu;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

namespace Besm6.Cli;

/// <summary>Run one standalone supervisor machine through its selected execution owner.</summary>
public sealed class MachineCommand : ICommand
{
    public string Name => "machine";
    public string Description => "Run a standalone supervisor machine with functional or hardware execution";
    public string Usage => "besm6 machine <machine.json> [--execution functional|hardware] [--speed original|max|virtual] [--limit N (0 = unlimited)] [--stats] [--machine-state] [--dump-mem FILE]";

    public int Execute(string[] args)
    {
        if (args.Length >= 1 && args[0] is "--help" or "-h")
        {
            Console.WriteLine($"Usage: {Usage}");
            return 0;
        }
        if (args.Length == 0) { Console.Error.WriteLine(Usage); return 1; }
        try
        {
            MachineExecutionModel? execution = null; ExecutionSpeed? speed = null; long? limit = null; bool stats = false, detailed = false;
            string? dump = null;
            for (int i = 1; i < args.Length; i++)
            {
                string Value() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing option value.");
                switch (args[i])
                {
                    case "--execution": execution = MachineJobConfiguration.ParseExecutionModel(Value()); break;
                    case "--speed":
                        if (!ExecutionSpeedNames.TryParse(Value(), out var parsed))
                            throw new ArgumentException("--speed requires 'original' or 'max' or 'virtual'.");
                        speed = parsed; break;
                    case "--limit":
                        if (!long.TryParse(Value(), out var count) || count < 0) throw new ArgumentException("--limit requires a non-negative integer (0 disables the limit).");
                        limit = count; break;
                    case "--stats": stats = true; break;
                    case "--machine-state": detailed = true; break;
                    case "--dump-mem": dump = Value(); break;
                    default: throw new ArgumentException($"Unknown machine option: {args[i]}.");
                }
            }
            var configuration = MachineJobConfiguration.Load(args[0]);
            var selectedSpeed = speed ?? configuration.ParseSpeed();
            var machine = configuration.CreateMachine(execution);
            var consoleBytes = new List<object>(); var serialBytes = new List<object>();
            var printerLines = new List<object>();
            machine.SupervisorIo!.ConsoleOutput += (unit, value) => consoleBytes.Add(new { unit, value });
            machine.SupervisorIo.SerialOutput += (unit, value) => serialBytes.Add(new { unit, value });
            machine.SupervisorIo.PrinterOutput += (unit, rows) =>
                printerLines.Add(new { unit, rows = rows.Select(row => row.ToArray()).ToArray() });
            var result = machine.RunInstructions(limit ?? configuration.InstructionLimit, selectedSpeed, stats);
            if (dump is not null) RunOutput.DumpMemory(machine, dump, machine.Memory.Size);
            var state = machine.Cpu;
            var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            json.Converters.Add(new JsonStringEnumConverter());
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                executionModel = machine.ExecutionModel, speed = selectedSpeed,
                result.Outcome.Success, result.Outcome.Stopped, result.Outcome.LimitExceeded,
                result.Outcome.Instructions, result.Outcome.ErrorMessage,
                state = new { k = state.K, a = state.A.Value, y = state.Y.Value, r = state.R,
                    c = state.C, rightHalf = state.RightInstruction, m = Enumerable.Range(0, 16).Select(state.GetM).ToArray() },
                functionalTicks = machine.Clock.Tick,
                modelTicks = machine.ModelTicks,
                modelSecondsAt10Mhz = ModelTime.TicksToSeconds(machine.ModelTicks, ModelTime.DefaultClockMhz),
                deviceLatency = machine.SupervisorIo?.Latency.Snapshot(),
                hardwareNanoseconds = machine.ExecutionModel == MachineExecutionModel.Hardware ? machine.HardwareTimeline.Now.Nanoseconds : (ulong?)null,
                statistics = result.Statistics,
                registers = detailed ? machine.InspectRegisters() : null,
                deviceOutput = new { consoleBytes, serialBytes, printerLines }
            }, json));
            return result.Outcome.Success ? 0 : 1;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException or IOException or OverflowException or NotSupportedException or ProcessorException)
        {
            Console.Error.WriteLine(error.Message); return 1;
        }
    }
}
