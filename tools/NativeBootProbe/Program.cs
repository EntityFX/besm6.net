using System.Text;
using System.Text.Json;
using Besm6.Runtime;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;

var media = Environment.GetEnvironmentVariable("BESM6_OSDUBNA_IMAGES");
long limit = 2_000_000;
double clockMhz = ModelTime.DefaultClockMhz;
ulong timerPeriod = 4_000, serialPeriod = 8;
string? keys = null; bool trace = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--media": media = args[++i]; break;
        case "--limit": limit = long.Parse(args[++i]); break;
        case "--clock-mhz": clockMhz = double.Parse(args[++i]); break;
        case "--timer": timerPeriod = ulong.Parse(args[++i]); break;
        case "--serial": serialPeriod = ulong.Parse(args[++i]); break;
        case "--keys": keys = args[++i]; break;
        case "--trace": trace = true; break;
        default: throw new ArgumentException($"Unknown option {args[i]}");
    }
}

var machine = MachineCore.CreateNativeDubna128K();
var boot = new NativeDubnaBoot(machine);
if (media is not null) boot.AttachMedia(media);
boot.PowerOn();
int traced = 0;
Action<Besm6.Architecture.Machine.InstructionTraceRecord>? traceSink = null;
if (trace) traceSink = r =>
{
    if (traced++ < 160)
        Console.Error.WriteLine($"seq={traced} K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} " +
            $"op={r.Instruction.Opcode} A=0{r.Before.A.Value:X} -> K=0{r.After.K:X4} H={(r.After.IsRightHalf ? 1 : 0)}");
};
var clear = boot.ClearPageZero();
if (trace) { traced = 0; machine.Cpu.InstructionTrace = traceSink; }
var program9 = boot.RunProgram9();
boot.LoadSwitchRegisters();
boot.PatchDiscChecksum();
boot.StartDispatcher();
boot.ConfigureConsole(serialPeriod, timerPeriod);
if (keys is not null) boot.TypeLine(keys);

long reported = 0;
var result = boot.Run(limit, count =>
{
    if (count - reported < 100_000) return;
    reported = count;
    Console.Error.WriteLine($"[{count}] K=0{machine.Cpu.K:X4} H={(machine.Cpu.RightInstruction ? 1 : 0)} " +
        $"out={boot.SerialBytes.Count} transfers={machine.SupervisorIo!.CompletedTransfers}+{machine.SupervisorIo.CompletedDrumTransfers} " +
        $"A=0{machine.Cpu.A.Value:X} M4=0{machine.Cpu.GetM(4):X} M14=0{machine.Cpu.GetM(14):X}");
});

var latency = machine.SupervisorIo!.Latency.Snapshot().Select(sample => new
{
    device = sample.Name, requests = sample.Requests, totalTicks = sample.TotalTicks,
    minTicks = sample.MinTicks, maxTicks = sample.MaxTicks, lastTicks = sample.LastTicks,
    averageTicks = sample.AverageTicks,
    lastMicrosecondsAtClock = ModelTime.TicksToMicroseconds(sample.LastTicks, clockMhz),
}).ToArray();

var report = new
{
    mode = "csharp-native-dubna-cold-boot",
    honesty = "MODELED emulated time in scheduler ticks; not hardware timing, P&R or fmax",
    mediaAttached = boot.DrumsAttached, disk9Attached = boot.Disk9Attached,
    clear = new { clear.Stopped, clear.Instructions, clear.K, clear.ErrorMessage },
    program9 = new { program9.Stopped, program9.Instructions, program9.K, program9.ErrorMessage,
        drumTransfers = machine.SupervisorIo.CompletedDrumTransfers },
    run = new { result.Stopped, result.LimitExceeded, result.Instructions, result.K, result.ErrorMessage },
    cpu = new { k = machine.Cpu.K, rightHalf = machine.Cpu.RightInstruction,
        a = machine.Cpu.A.Value, y = machine.Cpu.Y.Value },
    modelTicks = machine.ModelTicks,
    modelSecondsAtClock = ModelTime.TicksToSeconds(machine.ModelTicks, clockMhz),
    clockMhz,
    timerPeriodTicks = timerPeriod,
    serialPeriodTicks = serialPeriod,
    serialOutputBytes = boot.SerialBytes.Count,
    serialOutputText = boot.SerialText,
    serialOutputHex = Convert.ToHexString(boot.SerialBytes.ToArray()),
    consoleOutputText = boot.ConsoleText,
    printerLines = boot.PrinterLines,
    loopWords = Enumerable.Range(0xB0, 0x18).Select(address => new { address,
        raw50 = machine.MappedMemory!.PhysicalMemory.ReadRaw((uint)address).RawValue,
        data = machine.MappedMemory.PhysicalMemory.ReadRaw((uint)address).Data.Value }).ToArray(),
    loopDisasm = Enumerable.Range(0xB0, 0x18).Select(address =>
        Besm6.Assembler.Disassembly.Disassembler.DisasmWord(
            machine.MappedMemory!.PhysicalMemory.ReadRaw((uint)address).Data.Value)).ToArray(),
    latency,
    allLatency = latency,
};
Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
