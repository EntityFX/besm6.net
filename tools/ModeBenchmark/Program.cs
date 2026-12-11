using System.Diagnostics;
using System.Text.Json;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Assembler.Detection;
using Besm6.Runtime;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

string mode = "hosted";
string speedName = "max";
long instructions = 10_000_000;
double clockMhz = 10.0;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--mode": mode = args[++i]; break;
        case "--speed": speedName = args[++i]; break;
        case "--instructions": instructions = long.Parse(args[++i]); break;
        case "--clock-mhz": clockMhz = double.Parse(args[++i]); break;
        default: throw new ArgumentException($"Unknown option {args[i]}");
    }
}
if (!ExecutionSpeedNames.TryParse(speedName, out var speed)) throw new ArgumentException("speed must be original, max or virtual.");
if (instructions <= 0) throw new ArgumentException("--instructions must be positive.");

static Word48 Asm(string text) => new((ulong)new AutoDetectingAssembler().AssembleWord(text));
static void WriteWord(MachineCore machine, uint address, Word48 word) =>
    machine.MappedMemory!.PhysicalMemory.WriteRaw(address, MemoryWord50.Form(word, false, false));

MachineCore machine;
if (string.Equals(mode, "hosted", StringComparison.OrdinalIgnoreCase))
{
    machine = new MachineCore();
    machine.LoadProgram([Asm("xta 1010, uj 1000"), Asm("uj 1000, uj 1000")], 512);
    machine.Memory.Write(520, Word48.FromDouble(1));
}
else if (string.Equals(mode, "native", StringComparison.OrdinalIgnoreCase))
{
    machine = MachineCore.CreateNativeDubna128K();
    machine.Cpu.Supervisor!.Status = new(ControlUnitFlags.AssignmentBlocked |
        ControlUnitFlags.ProtectionBlocked | ControlUnitFlags.ExternalInterruptsBlocked);
    WriteWord(machine, 512, Asm("xta 1010, uj 1000"));
    WriteWord(machine, 513, Asm("uj 1000, uj 1000"));
    machine.MappedMemory!.PhysicalMemory.WriteRaw(520, MemoryWord50.Form(Word48.FromDouble(1), true, true));
    machine.Cpu.StartAt(512);
}
else if (string.Equals(mode, "hardware", StringComparison.OrdinalIgnoreCase))
{
    var configuration = HardwareSupervisorDefaults.Create(speed, instructions, "dubna128k");
    machine = configuration.CreateMachine(MachineExecutionModel.Hardware);
    machine.Cpu.Supervisor!.Status = new(ControlUnitFlags.AssignmentBlocked |
        ControlUnitFlags.ProtectionBlocked | ControlUnitFlags.ExternalInterruptsBlocked);
    WriteWord(machine, 512, Asm("xta 1010, uj 1000"));
    WriteWord(machine, 513, Asm("uj 1000, uj 1000"));
    machine.MappedMemory!.PhysicalMemory.WriteRaw(520, MemoryWord50.Form(Word48.FromDouble(1), true, true));
    machine.Cpu.StartAt(512);
}
else throw new ArgumentException("--mode must be hosted, native or hardware.");

var watch = Stopwatch.StartNew();
var result = machine.RunInstructions(instructions, speed, collectStatistics: true);
watch.Stop();
long completed = result.Statistics?.CompletedInstructions ?? result.Outcome.Instructions;
double seconds = watch.Elapsed.TotalSeconds;
double mips = completed / seconds / 1_000_000.0;
double modelSeconds = result.Statistics?.ModelSeconds ??
    completed / (clockMhz * 1_000_000.0);
double realtimeFactor = seconds > 0 ? modelSeconds / seconds : 0;
var report = new
{
    mode, speed = speedName, requestedInstructions = instructions,
    completedInstructions = completed, wallSeconds = seconds,
    mips = Math.Round(mips, 3), modelMhz = clockMhz,
    modelCycles = result.Statistics?.ModelCycles,
    modelSeconds = Math.Round(modelSeconds, 6),
    realtimeFactor = Math.Round(realtimeFactor, 3),
    originalTempoMet = result.Statistics?.OriginalTempoMet,
    hardwareNanoseconds = machine.ExecutionModel == MachineExecutionModel.Hardware
        ? machine.HardwareTimeline.Now.Nanoseconds : (ulong?)null,
    outcome = result.Outcome.ToString(),
    modelTicks = machine.ModelTicks,
    honesty = "MODELED; wall throughput is host-dependent and is not P&R/fmax",
};
Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
