using System.Text.Json;
using Besm6.Runtime;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;

var configPath = "examples/machines/native-dubna-media.json";
long limit = 2_000_000;
double clockMhz = ModelTime.DefaultClockMhz;
ulong timerPeriod = 4_000, serialPeriod = 8;
string? keys = null; bool trace = false; bool tail = false; bool drum25 = false; bool dumpVjm = false; bool watchOverwrite = false; bool traceCopy = false; bool traceDisk = false;
int dumpStart = 0x2B30, dumpCount = 96; bool dumpEarly = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--config": configPath = args[++i]; break;
        case "--limit": limit = long.Parse(args[++i]); break;
        case "--clock-mhz": clockMhz = double.Parse(args[++i]); break;
        case "--timer": timerPeriod = ulong.Parse(args[++i]); break;
        case "--serial": serialPeriod = ulong.Parse(args[++i]); break;
        case "--keys": keys = args[++i]; break;
        case "--trace": trace = true; break;
        case "--tail": tail = true; break;
        case "--drum25": drum25 = true; break;
        case "--dump-vjm": dumpVjm = true; break;
        case "--watch-overwrite": watchOverwrite = true; break;
        case "--trace-copy": traceCopy = true; break;
        case "--trace-disk": traceDisk = true; break;
        case "--dump-start": dumpStart = Convert.ToInt32(args[++i], 8); break;
        case "--dump-count": dumpCount = int.Parse(args[++i]); break;
        case "--dump-early": dumpEarly = true; break;
        default: throw new ArgumentException($"Unknown option {args[i]}");
    }
}

var configuration = MachineJobConfiguration.Load(configPath);
var machine = MachineCore.CreateNativeDubna128K();
var boot = new NativeDubnaBoot(machine, drum25);
var mediaResolutions = boot.AttachMedia(configuration);
if (traceDisk)
    foreach (int u in new[] { 0, 4 })
    {
        try
        {
            var words = machine.SupervisorIo!.SnapshotDisk(u);
            Console.Error.WriteLine($"[diskimg] unit={u} words={words.Length} z0w0raw=0x{words[0].RawValue:X} z0w0data=0x{words[0].Data.Value:X} z0w1data=0x{words[1].Data.Value:X} z0w8data=0x{words[8].Data.Value:X} z0w9data=0x{words[9].Data.Value:X}");
        }
        catch (InvalidOperationException) { Console.Error.WriteLine($"[diskimg] unit={u} unattached"); }
    }
var ioLog = new Queue<string>();
var seenKus = new HashSet<(uint, int, uint)>();
machine.SupervisorIo!.DrumTransfer += (controller, zone, address, read) =>
{
    ioLog.Enqueue($"drum{controller + 1} {(read ? "read" : "write")} zone=0{zone:X} mem=0{address:X}");
    if (ioLog.Count > 2000) ioLog.Dequeue();
};
machine.SupervisorIo.DrumCommand += (controller, command) =>
{
    int kusZone = (int)((command & 0x3FC) >> 2);
    if (kusZone is 0x19 or 0x1D or 0x25 or 0x29)
        Console.Error.WriteLine($"[kus-hit] K=0{machine.Cpu.K:X4} H={(machine.Cpu.RightInstruction ? 1 : 0)} ctlr={controller} cmd=0{command:X} zone=0{kusZone:X} page=0{(command & 0x1F000) >> 12:X} mem=0{(((command & 0x1F000) >> 2) | ((command & 0x7800000) >> 8)):X}");
    if (machine.Cpu.K < 0x400 && seenKus.Add((machine.Cpu.K, controller, command)))
        Console.Error.WriteLine($"[bootkus] K=0{machine.Cpu.K:X4} H={(machine.Cpu.RightInstruction ? 1 : 0)} ctlr={controller} cmd=0{command:X} zone=0{kusZone:X} mem=0{(((command & 0x1F000) >> 2) | ((command & 0x7800000) >> 8)):X}");
    ioLog.Enqueue($"drumKUS ctlr={controller} cmd=0{command:X} zone=0{kusZone:X} page=0{(command & 0x1F000) >> 12:X} block=0{(command & 0x7800000) >> 24:X}");
    if (ioLog.Count > 2000) ioLog.Dequeue();
};
machine.SupervisorIo.DrumCompleted += (controller, zone, address) =>
{
    if (zone is 0x19 or 0x1D or 0x25 or 0x29)
    {
        uint wordAddress = address + 435;
        var word = machine.MappedMemory!.PhysicalMemory.ReadRaw(wordAddress);
        Console.Error.WriteLine($"[done] ctlr={controller} zone=0{zone:X} mem=0{address:X} word435=0{word.Data.Value:X}");
    }
};
machine.SupervisorIo.DiskTransfer += (controller, zone, address, read) =>
{
    ioLog.Enqueue($"disk{controller + 3} {(read ? "read" : "write")} zone=0{zone:X} mem=0{address:X}");
    if (ioLog.Count > 2000) ioLog.Dequeue();
};
if (traceDisk)
{
    machine.SupervisorIo.DiskCommand += (controller, command) =>
        Console.Error.WriteLine($"[disk] K=0{machine.Cpu.K:X4} ctlr={controller} KUS=0{command:X} sysdata={(command & 0x4000000) != 0} page={(command & 0x40000) != 0} read={(command & 0x20000) != 0} block=0{(command & 0x7800000) >> 24:X}");
    machine.SupervisorIo.DiskUnitSelected += (controller, unit) =>
    {
        string info;
        try { info = "zones=" + machine.SupervisorIo.SnapshotDisk(unit).Length / SupervisorIoController.ZoneWords; }
        catch (InvalidOperationException) { info = "unattached"; }
        Console.Error.WriteLine($"[disk] K=0{machine.Cpu.K:X4} ctlr={controller} unit={unit} {info}");
    };
    machine.SupervisorIo.DiskExchange += (controller, unit, zone, half, page, read) =>
        Console.Error.WriteLine($"[disk] K=0{machine.Cpu.K:X4} ctlr={controller} unit={unit} {(read ? "read" : "write")} zone=0{zone:X} half={half} page={page}");
    machine.SupervisorIo.DiskCompleted += (controller, unit, mem) =>
    {
        var pm = machine.MappedMemory!.PhysicalMemory;
        string svc = string.Join(",", Enumerable.Range(0, 8).Select(i => "0" + pm.ReadRaw((uint)(24 + controller * 8 + i)).Data.Value.ToString("X")));
        string data = string.Join(",", Enumerable.Range(0, 4).Select(i => "0" + pm.ReadRaw(mem + (uint)i).Data.Value.ToString("X")));
        Console.Error.WriteLine($"[diskdone] K=0{machine.Cpu.K:X4} ctlr={controller} unit={unit} mem=0{mem:X} svc=[{svc}] data=[{data}]");
    };
    machine.SupervisorIo.ConsoleOutput += (channel, value) =>
        Console.Error.WriteLine($"[console] K=0{machine.Cpu.K:X4} ch={channel} ch='{(char)(value & 0x7F)}' 0x{value:X2}");
}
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
if (dumpEarly)
    for (int address = dumpStart; address < dumpStart + dumpCount; address++)
    {
        ulong value = machine.MappedMemory!.PhysicalMemory.ReadRaw((uint)address).Data.Value;
        Console.Error.WriteLine($"[early] 0{address:X4} raw=0{machine.MappedMemory.PhysicalMemory.ReadRaw((uint)address).RawValue:X} " +
            Besm6.Assembler.Disassembly.Disassembler.DisasmWord(value));
    }
boot.LoadSwitchRegisters();
boot.PatchDiscChecksum();
boot.StartDispatcher();
boot.ConfigureConsole(serialPeriod, timerPeriod);
if (keys is not null) boot.TypeLine(keys);
if (dumpVjm)
{
    bool dumped = false;
    machine.Cpu.InstructionTrace = r =>
    {
        if (dumped || r.Before.K != 0x2B49) return; // octal 25511
        dumped = true;
        foreach (var (name, page) in new[] { ("page31", 0x7C00), ("page29", 0x7400) })
            for (int offset = 433; offset <= 437; offset++)
            {
                uint address = (uint)(page + offset);
                var word = machine.MappedMemory!.PhysicalMemory.ReadRaw(address);
                Console.Error.WriteLine($"[vjm] {name} 0{address:X} raw=0{word.RawValue:X} data=0{word.Data.Value:X}");
            }
    };
}
if (traceCopy)
{
    bool entered = false;
    bool changed = false;
    uint? lastK = null;
    bool lastH = false;
    machine.Cpu.InstructionTrace = r =>
    {
        var mm = machine.MappedMemory!;
        // A fresh call to the copy routine starts at 0x2B17 left half; loop
        // iterations arrive here from VLM at 0x2B19 left half.
        bool fresh = r.Before.K == 0x2B17 && !r.Before.IsRightHalf &&
                     !(lastK == 0x2B19 && !lastH);
        if (fresh)
        {
            Console.Error.WriteLine($"[copy] call@{r.Sequence} from K=0{lastK:X4} M1=0{r.Before.M[1]:X} M2=0{r.Before.M[2]:X} M3=0{r.Before.M[3]:X} remaining={((0x8000 - (int)(r.Before.M[1] & 0x7FFF)) & 0x7FFF)}");
            if (!entered)
            {
                entered = true;
                for (uint address = 0x2B0A; address <= 0x2B1C; address++)
                {
                    var w = mm.PhysicalMemory.ReadRaw(address);
                    Console.Error.WriteLine($"[copy] 0{address:X4} raw=0{w.RawValue:X} data=0{w.Data.Value:X} {Besm6.Assembler.Disassembly.Disassembler.DisasmWord(w.Data.Value)}");
                }
            }
        }
        lastK = r.Before.K; lastH = r.Before.IsRightHalf;
        if (r.Before.K == 0x2B49 && !r.Before.IsRightHalf)
        {
            uint target = 0x75B3;
            uint phys = mm.Assignment.GetPhysicalPage((target >> 10) & 31) * 1024 + (target & 1023);
            Console.Error.WriteLine($"[copy] vjm rp={string.Join(",", Enumerable.Range(0, 32).Select(p => mm.Assignment.GetPhysicalPage((uint)p)))}");
            Console.Error.WriteLine($"[copy] math 0{target:X} -> phys 0{phys:X} physval=0{mm.PhysicalMemory.ReadRaw(phys).Data.Value:X} phys75B3=0{mm.PhysicalMemory.ReadRaw(0x75B3).Data.Value:X}");
        }
        if (entered && !changed)
        {
            ulong v = mm.PhysicalMemory.ReadRaw(0x75B3).Data.Value;
            if (v != 0xFD71C700007AUL)
            {
                changed = true;
                Console.Error.WriteLine($"[copy] 75B3 now 0{v:X} at K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} op={r.Instruction.Opcode} " +
                    $"addr=0{r.Instruction.Address:X} reg={r.Instruction.Register} ea=0{r.After.EffectiveAddress:X} M=" +
                    string.Join(",", r.Before.M.Select(x => $"0{x:X}")));
            }
        }
    };
}
if (watchOverwrite)
{
    var ring = new Queue<string>();
    bool armed = false;
    machine.Cpu.InstructionTrace = r =>
    {
        ulong value = machine.MappedMemory!.PhysicalMemory.ReadRaw(0x75B3).Data.Value;
        if (!armed && value == 0xFD71C700007AUL) armed = true;
        else if (armed && value != 0xFD71C700007AUL)
        {
            Console.Error.WriteLine($"[overwrite] value=0{value:X}");
            foreach (string line in ring) Console.Error.WriteLine("[before] " + line);
            Console.Error.WriteLine($"[store] K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} " +
                $"op={r.Instruction.Opcode} raw=0{r.RawInstruction:X6} addr=0{r.Instruction.Address:X} reg={r.Instruction.Register} " +
                $"A_before=0{r.Before.A.Value:X} A_after=0{r.After.A.Value:X} ea_before=0{r.Before.EffectiveAddress:X} " +
                $"ea_after=0{r.After.EffectiveAddress:X} c={r.Before.C:X} applyC={r.Before.ApplyC} " +
                $"m=" + string.Join(",", r.Before.M.Select(x => x.ToString("X"))));
            armed = false;
        }
        ring.Enqueue($"K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} op={r.Instruction.Opcode} " +
            $"addr=0{r.Instruction.Address:X} reg={r.Instruction.Register} A=0{r.Before.A.Value:X}");
        if (ring.Count > 24) ring.Dequeue();
    };
}
var tailRing = new Queue<string>();
if (tail)
    machine.Cpu.InstructionTrace = r =>
    {
        tailRing.Enqueue($"K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} " +
            $"op={r.Instruction.Opcode} raw=0{r.RawInstruction:X6} A=0{r.Before.A.Value:X} " +
            $"M4=0{r.Before.M[4]:X} M14=0{r.Before.M[14]:X} afterK=0{r.After.K:X4}");
        if (tailRing.Count > 120) tailRing.Dequeue();
    };

long reported = 0;
var result = boot.Run(limit, count =>
{
    if (count - reported < 100_000) return;
    reported = count;
    Console.Error.WriteLine($"[{count}] K=0{machine.Cpu.K:X4} H={(machine.Cpu.RightInstruction ? 1 : 0)} " +
        $"out={boot.SerialBytes.Count} transfers={machine.SupervisorIo!.CompletedTransfers}+{machine.SupervisorIo.CompletedDrumTransfers} " +
        $"A=0{machine.Cpu.A.Value:X} M4=0{machine.Cpu.GetM(4):X} M14=0{machine.Cpu.GetM(14):X}");
});
if (tail)
{
    foreach (string line in tailRing) Console.Error.WriteLine("[tail] " + line);
    foreach (string line in ioLog) Console.Error.WriteLine("[io] " + line);
}

var latency = machine.SupervisorIo!.Latency.Snapshot().Select(sample => new
{
    device = sample.Name, requests = sample.Requests, totalTicks = sample.TotalTicks,
    minTicks = sample.MinTicks, maxTicks = sample.MaxTicks, lastTicks = sample.LastTicks,
    averageTicks = sample.AverageTicks,
    lastMicrosecondsAtClock = ModelTime.TicksToMicroseconds(sample.LastTicks, clockMhz),
}).ToArray();
object[] DumpWords(int start, int count) => Enumerable.Range(start, count).Select(address => new
{
    address,
    raw50 = machine.MappedMemory!.PhysicalMemory.ReadRaw((uint)address).RawValue,
    data = machine.MappedMemory.PhysicalMemory.ReadRaw((uint)address).Data.Value,
}).ToArray();
string[] DumpDisassembly(int start, int count) => Enumerable.Range(start, count)
    .Select(address => Besm6.Assembler.Disassembly.Disassembler.DisasmWord(
        machine.MappedMemory!.PhysicalMemory.ReadRaw((uint)address).Data.Value)).ToArray();

var report = new
{
    mode = "csharp-native-dubna-cold-boot",
    honesty = "MODELED emulated time in scheduler ticks; not hardware timing, P&R or fmax",
    config = Path.GetFullPath(configPath),
    discoveredMediaDirectory = NativeDubnaBoot.FindOsDubnaMediaDirectory(),
    mediaAttached = boot.DrumsAttached, disksAttached = boot.DisksAttached,
    mediaResolutions,
    msDrumsFromDisk = machine.SupervisorIo!.MsDrumsFromDisk,
    msDiskUnit = machine.SupervisorIo.MsDiskUnit,
    msDiskPreblocks = machine.SupervisorIo.MsDiskPreblocks,
    clear = new { clear.Stopped, clear.Instructions, clear.K, clear.ErrorMessage },
    program9 = new { program9.Stopped, program9.Instructions, program9.K, program9.ErrorMessage,
        drumTransfers = machine.SupervisorIo.CompletedDrumTransfers },
    run = new { result.Stopped, result.LimitExceeded, result.Instructions, result.K, result.ErrorMessage },
    supervisor = new { mode = machine.Cpu.Supervisor?.Mode.ToString(),
        rp = Enumerable.Range(0, 32).Select(page => machine.MappedMemory!.Assignment.GetPhysicalPage((uint)page)).ToArray(),
        rz = machine.MappedMemory!.Assignment.OperandProtectionMask },
    faultWord = machine.MappedMemory is { } mm
        ? new { k = machine.Cpu.K, physical = mm.Assignment.GetPhysicalPage((uint)((machine.Cpu.K >> 10) & 31)) * 1024 + (machine.Cpu.K & 1023),
            raw50 = mm.PhysicalMemory.ReadRaw(mm.Assignment.GetPhysicalPage((uint)((machine.Cpu.K >> 10) & 31)) * 1024 + (machine.Cpu.K & 1023)).RawValue }
        : null,
    directFaultWord = machine.MappedMemory is { } dm
        ? new { address = (uint)((machine.Cpu.K & 0x7FFF) + 0),
            raw50 = dm.PhysicalMemory.ReadRaw((uint)(machine.Cpu.K & 0x7FFF)).RawValue,
            status = machine.Cpu.Supervisor?.Status.EncodedControls }
        : null,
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
    loopWords = DumpWords(0xB0, 0x18),
    dumpWords = DumpWords(dumpStart, dumpCount),
    dumpDisasm = DumpDisassembly(dumpStart, dumpCount),
    loopDisasm = DumpDisassembly(0xB0, 0x18),
    latency,
    allLatency = latency,
};
Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
