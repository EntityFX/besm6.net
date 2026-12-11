using System.Text.Json;
using Besm6.Runtime;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;

var configPath = "examples/machines/native-dubna-media.json";
long limit = 2_000_000;
double clockMhz = ModelTime.DefaultClockMhz;
// Native OS guest fast-clock calibration: 32,000 functional ticks per
// CLK_TPS=250 tick at the functional CPU's effective speed, so the DD
// operator/status timestamp reaches .03 like the SIMH reference.
ulong timerPeriod = 32_000, serialPeriod = 8;
string? keys = null; bool trace = false; bool tail = false; bool drum25 = false; bool dumpVjm = false; bool watchOverwrite = false; bool traceCopy = false; bool traceDisk = false; bool runCardJob = false; bool traceChecksum = false; bool tracePanel = false; bool traceCard = false; bool traceStop = false; bool trace207 = false; bool trace30 = false; bool traceTumbler = false; bool traceA = false; bool traceM13 = false; bool traceLockstep = false;
uint lockstepStart = 0; uint lockstepStop = 0x2AC; long lockstepMax = 5000;
int dumpStart = 0x2B30, dumpCount = 96; bool dumpEarly = false;
long cardBudget = 600_000_000; uint? startPc = null;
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
        case "--run-card-job": runCardJob = true; break;
        case "--trace-checksum": traceChecksum = true; break;
        case "--trace-panel": tracePanel = true; break;
        case "--trace-card": traceCard = true; break;
        case "--trace-stop": traceStop = true; break;
        case "--trace-w207": trace207 = true; break;
        case "--trace-w30": trace30 = true; break;
        case "--trace-tumbler": traceTumbler = true; break;
        case "--trace-a": traceA = true; break;
        case "--trace-m13": traceM13 = true; break;
        case "--trace-lockstep": traceLockstep = true; break;
        case "--lockstep-start": lockstepStart = Convert.ToUInt32(args[++i], 16); break;
        case "--lockstep-stop": lockstepStop = Convert.ToUInt32(args[++i], 16); break;
        case "--lockstep-max": lockstepMax = long.Parse(args[++i]); break;
        case "--card-budget": cardBudget = long.Parse(args[++i]); break;
        case "--start-pc": startPc = Convert.ToUInt32(args[++i], 8); break;
        case "--dump-start": dumpStart = Convert.ToInt32(args[++i], 8); break;
        case "--dump-count": dumpCount = int.Parse(args[++i]); break;
        case "--dump-early": dumpEarly = true; break;
        default: throw new ArgumentException($"Unknown option {args[i]}");
    }
}

var configuration = MachineJobConfiguration.Load(configPath);
var machine = MachineCore.CreateNativeDubna128K();
var boot = new NativeDubnaBoot(machine, drum25);
bool plannerMemDumped = false;
void DumpPlannerMem(string phase)
{
    if (plannerMemDumped) return;
    plannerMemDumped = true;
    foreach (uint address in new uint[]
        { 1044, 1045, 1046, 1094, 1096, 1097, 1098, 1099, 1100, 1101 })
        Console.Error.WriteLine($"[planner-mem:{phase}] 0{Convert.ToString((long)address, 8)} " +
            $"v=0o{Convert.ToString((long)machine.MappedMemory!.Read(address).Value, 8)} " +
            $"p=0o{Convert.ToString((long)machine.MappedMemory.PhysicalMemory.ReadRaw(address).Data.Value, 8)}");
    // Drum/overlay source page 0o76000 (octal 76000 = physical 31744..31759).
    for (uint address = 31744; address < 31760; address++)
        Console.Error.WriteLine($"[planner-mem:{phase}] 0{Convert.ToString((long)address, 8)} " +
            $"p=0o{Convert.ToString((long)machine.MappedMemory!.PhysicalMemory.ReadRaw(address).Data.Value, 8)}");
    // Bootstrap code around 0o350 (the K=0xE8 command builder / zone-160 page).
    for (uint address = 224; address < 248; address++)
        Console.Error.WriteLine($"[planner-mem:{phase}] 0{Convert.ToString((long)address, 8)} " +
            $"p=0o{Convert.ToString((long)machine.MappedMemory!.PhysicalMemory.ReadRaw(address).Data.Value, 8)}");
}
machine.SupervisorIo!.ConsoleOutput += (unit, value) =>
{
    if (plannerMemDumped || unit != 0) return;
    if (boot.ConsoleText.Contains("ПЛАНИРОВЩИК")) DumpPlannerMem("planner-first");
};
machine.SupervisorIo.DrumCommand += (controller, command) =>
    Console.Error.WriteLine($"[drumcmd] ctl={controller} cmd=0o{Convert.ToString((long)command, 8)}");
machine.SupervisorIo.DrumTransfer += (controller, zone, address, read) =>
    Console.Error.WriteLine($"[drum] ctl={controller} zone=0{Convert.ToString(zone, 8)} " +
        $"addr=0{Convert.ToString((long)address, 8)} {(read ? "read" : "write")}");
machine.SupervisorIo.DiskTransfer += (unit, zone, address, read) =>
    Console.Error.WriteLine($"[disk] unit={unit} zone=0{Convert.ToString(zone, 8)} " +
        $"addr=0{Convert.ToString((long)address, 8)} {(read ? "read" : "write")}");
if (traceDisk)
    machine.SupervisorIo!.CardDeckAttached += (reader, cards) =>
        Console.Error.WriteLine($"[vu] reader={reader} deckCards={cards}");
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
if (traceDisk && machine.Cpu.Supervisor is Besm6.Processor.Supervisor.SupervisorControl supervisor)
    supervisor.InternalInterruptAccepted += (signal, returnWord, flags) =>
        Console.Error.WriteLine($"[fault] K=0{machine.Cpu.K:X4} H={(machine.Cpu.RightInstruction ? 1 : 0)} signal=0{signal:X} return=0{returnWord:X} flags=0{flags:X}");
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
    machine.SupervisorIo.CardDeckAttached += (reader, cards) =>
        Console.Error.WriteLine($"[vu] reader={reader} deckCards={cards}");
    machine.SupervisorIo.CardControl += (reader, command) =>
        Console.Error.WriteLine($"[vu] K=0{machine.Cpu.K:X4} reader={reader} control=0{command:X} ready2=0{machine.SupervisorIo.ReadDevice(2114).Value:X}");
    machine.SupervisorIo.CardColumn += (reader, column, register) =>
        Console.Error.WriteLine($"[vu] K=0{machine.Cpu.K:X4} reader={reader} column={column} reg=0{register:X}");
    machine.SupervisorIo.ConsoleInputInjected += (channel, code) =>
        Console.Error.WriteLine($"[conin] K=0{machine.Cpu.K:X4} ch={channel} code=0x{code:X2} '{(char)(code & 0x7F)}'");
    machine.SupervisorIo.ConsoleInputRead += (channel, code) =>
        Console.Error.WriteLine($"[conrd] K=0{machine.Cpu.K:X4} ch={channel} code=0x{code:X2}");
    machine.SupervisorIo.Ready2Read += value =>
        Console.Error.WriteLine($"[ready2] K=0{machine.Cpu.K:X4} value=0{value:X}");
    machine.SupervisorIo.ConsoleOutput += (channel, value) =>
        Console.Error.WriteLine($"[console] K=0{machine.Cpu.K:X4} ch={channel} ch='{(char)(value & 0x7F)}' 0x{value:X2}");
}
if (trace207)
{
    ulong last207 = machine.MappedMemory!.PhysicalMemory.ReadRaw(0x87).Data.Value;
    machine.Cpu.InstructionTrace = r =>
    {
        ulong now = machine.MappedMemory.PhysicalMemory.ReadRaw(0x87).Data.Value;
        if (now == last207) return;
        Console.Error.WriteLine($"[w207] K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} op={r.Instruction.Opcode} " +
            $"addr=0{r.Instruction.Address:X} A=0x{r.Before.A.Value:X} old=0o{last207:X} new=0o{now:X}");
        last207 = now;
    };
}
if (trace30)
{
    ulong last30 = machine.MappedMemory!.PhysicalMemory.ReadRaw(0x18).Data.Value;
    machine.Cpu.InstructionTrace = r =>
    {
        ulong now = machine.MappedMemory.PhysicalMemory.ReadRaw(0x18).Data.Value;
        if (now == last30) return;
        Console.Error.WriteLine($"[w30] K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} op={r.Instruction.Opcode} " +
            $"raw=0{r.RawInstruction:X6} addr=0{r.Instruction.Address:X} A=0x{r.Before.A.Value:X} " +
            $"M11=0x{r.Before.M[11]:X} old=0o{last30:X} new=0o{now:X}");
        last30 = now;
    };
}
if (traceM13)
{
    // Decimal M[13] is octal M15, matching SIMH's M[017] stack pointer.
    var lastM15 = machine.Cpu.GetM(13);
    var lastC = machine.Cpu.C;
    bool lastCActive = machine.Cpu.CActive;
    machine.Cpu.InstructionTrace = r =>
    {
        var m15 = r.After.M[13];
        if (m15 == lastM15 && r.After.C == lastC && r.After.CActive == lastCActive) return;
        Console.Error.WriteLine($"[m15] at K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} " +
            $"op={r.Instruction.Opcode} raw=0{r.RawInstruction:X6} addr=0{r.Instruction.Address:X} " +
            $"reg={r.Instruction.Register} A=0x{r.Before.A.Value:X} M15(dec13)=0x{r.Before.M[13]:X} " +
            $"-> M15=0x{m15:X} C(M20)=0x{r.After.C:X} cActive={(r.After.CActive ? 1 : 0)}");
        lastM15 = m15; lastC = r.After.C; lastCActive = r.After.CActive;
    };
}
if (machine.Cpu.Supervisor is Besm6.Processor.Supervisor.SupervisorControl entrySupervisor)
    entrySupervisor.EntryTrace = s => Console.Error.WriteLine("[entry] " + s);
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
if (startPc is uint pc) machine.Cpu.StartAt(pc);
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
                $"ea_after=0{r.After.EffectiveAddress:X} c={r.Before.C:X} cActive={r.Before.CActive} " +
                $"m=" + string.Join(",", r.Before.M.Select(x => x.ToString("X"))));
            armed = false;
        }
        ring.Enqueue($"K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} op={r.Instruction.Opcode} " +
            $"addr=0{r.Instruction.Address:X} reg={r.Instruction.Register} A=0{r.Before.A.Value:X}");
        if (ring.Count > 24) ring.Dequeue();
    };
}
if (traceChecksum)
    machine.Cpu.InstructionTrace = r =>
    {
        if (r.Instruction.Opcode == Besm6.Architecture.Isa.Opcode.Aex && r.Instruction.Address == 0x41 &&
            r.Instruction.Register == 0)
        {
            ulong kc0 = machine.MappedMemory!.PhysicalMemory.ReadRaw(0x41).Data.Value;
            Console.Error.WriteLine($"[chk] K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} A=0x{r.Before.A.Value:X} KC0=0x{kc0:X} xor=0x{r.Before.A.Value ^ kc0:X}");
        }
    };
if (tracePanel)
    machine.Cpu.InstructionTrace = r =>
    {
        if (r.Instruction.Opcode == Besm6.Architecture.Isa.Opcode.Xta && r.Instruction.Register == 0 &&
            r.Instruction.Address is 3 or 6)
            Console.Error.WriteLine($"[panel] K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} TR{r.Instruction.Address}=0x{r.After.A.Value:X}");
    };
bool traceArmed = !traceStop;
bool lockstepArmed = traceLockstep;
bool lockstepStarted = lockstepStart == 0;
bool lockstepStopped = false;
long lockstepCount = 0;
if (traceA)
    machine.Cpu.InstructionTrace = r =>
    {
        if (!traceArmed) return;
        bool ext = r.Instruction.Opcode == Besm6.Architecture.Isa.Opcode.Ext &&
            r.Instruction.Address is 0x34 or 0x35; // *64 / *65
        bool stack = r.Instruction.Opcode is Besm6.Architecture.Isa.Opcode.Sti
            or Besm6.Architecture.Isa.Opcode.Its
            or Besm6.Architecture.Isa.Opcode.Stx;
        bool changed = r.After.A.Value != r.Before.A.Value;
        if (!ext && !stack && !changed) return;
        uint m17 = r.Before.M[15];
        string mem = "";
        try
        {
            uint physical = machine.MappedMemory!.Assignment.GetPhysicalPage((m17 >> 10) & 31) * 1024 +
                (m17 & 1023);
            mem = $" memM17=0o{machine.MappedMemory.PhysicalMemory.ReadRaw(physical).Data.Value:X}";
        }
        catch { }
        Console.Error.WriteLine($"[A] K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} " +
            $"op={r.Instruction.Opcode} raw=0{r.RawInstruction:X6} addr=0{r.Instruction.Address:X} " +
            $"A=0x{r.Before.A.Value:X}->0x{r.After.A.Value:X} M15(dec13)=0x{r.Before.M[13]:X} " +
            $"M17=0x{m17:X}{mem}");
    };
if (traceTumbler)
    machine.Cpu.InstructionTrace = r =>
    {
        bool ext65 = r.Instruction.Opcode == Besm6.Architecture.Isa.Opcode.Ext &&
            r.Instruction.Address == 0x35; // octal 065
        bool tumbler = r.Instruction.Opcode is Besm6.Architecture.Isa.Opcode.Xta
                or Besm6.Architecture.Isa.Opcode.Atx &&
            r.Instruction.Address is >= 0x109 and <= 0x110; // TUMBLER base 0x109
        if (!ext65 && !tumbler) return;
        uint address = r.Instruction.Address;
        string mem = "";
        if (r.Instruction.Opcode == Besm6.Architecture.Isa.Opcode.Xta &&
            address < machine.MappedMemory!.PhysicalMemory.CapacityWords)
        {
            uint physical = machine.MappedMemory.Assignment.GetPhysicalPage((address >> 10) & 31) * 1024 +
                (address & 1023);
            mem = $" mem=0o{machine.MappedMemory.PhysicalMemory.ReadRaw(physical).Data.Value:X}";
        }
        Console.Error.WriteLine($"[tumbler] K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} " +
            $"op={r.Instruction.Opcode} raw=0{r.RawInstruction:X6} addr=0{address:X} A=0x{r.Before.A.Value:X} " +
            $"I=0x{r.Before.M[1]:X}{mem}");
    };
if (traceStop)
    machine.Cpu.InstructionTrace = r =>
    {
        if (!traceArmed) return;
        if (r.Before.K is >= 0x280 and <= 0x2B0 or >= 0xEBE and <= 0xF0C)
            Console.Error.WriteLine($"[stop] K=0{r.Before.K:X4} H={(r.Before.IsRightHalf ? 1 : 0)} " +
                $"op={r.Instruction.Opcode} raw=0{r.RawInstruction:X6} addr=0{r.Instruction.Address:X} reg={r.Instruction.Register} " +
                $"A=0x{r.Before.A.Value:X} M6=0x{r.Before.M[6]:X} M11=0x{r.Before.M[11]:X} M15(dec13)=0x{r.Before.M[13]:X} C(M20)=0x{r.Before.C:X} cActive={(r.Before.CActive ? 1 : 0)} M14=0x{r.Before.M[14]:X} " +
                $"v3566=0x{machine.MappedMemory!.Read(0x776).Value:X} v3570=0x{machine.MappedMemory.Read(0x778).Value:X} " +
                $"status=0x{machine.MappedMemory.PhysicalMemory.ReadRaw((uint)((r.Before.M[11] + 0x18) & 0x7FFF)).Data.Value:X}");
    };
if (traceCard)
{
    ulong lastReady2 = ulong.MaxValue;
    machine.SupervisorIo!.CardControl += (reader, command) =>
        Console.Error.WriteLine($"[card] K=0{machine.Cpu.K:X4} reader={reader} control=0{command:X}");
    machine.SupervisorIo.CardColumn += (reader, column, register) =>
        Console.Error.WriteLine($"[card] K=0{machine.Cpu.K:X4} reader={reader} column={column} reg=0{register:X}");
    machine.SupervisorIo.PanelTableau += (write, value) =>
        Console.Error.WriteLine($"[panel] K=0{machine.Cpu.K:X4} {(write ? "write" : "read")} value=0o{value:X} " +
            $"prp=0{machine.SupervisorIo.PeripheralInterrupts:X} grp=0x{machine.SupervisorIo.ExternalInterrupts:X}");
    machine.SupervisorIo.CardDataRead += (reader, register) =>
        Console.Error.WriteLine($"[vu] K=0{machine.Cpu.K:X4} H={(machine.Cpu.RightInstruction ? 1 : 0)} " +
            $"reader={reader} data=0o{register:X} ready2=0{machine.SupervisorIo.ReadDevice(2114).Value:X} " +
            $"prp=0{machine.SupervisorIo.PeripheralInterrupts:X} grp=0x{machine.SupervisorIo.ExternalInterrupts:X}");
    machine.SupervisorIo.ConsoleInputInjected += (channel, code) =>
        Console.Error.WriteLine($"[conin] K=0{machine.Cpu.K:X4} ch={channel} code=0x{code:X2}");
    machine.SupervisorIo.ConsoleInputRead += (channel, code) =>
        Console.Error.WriteLine($"[conrd] K=0{machine.Cpu.K:X4} ch={channel} code=0x{code:X2}");
    machine.SupervisorIo.Ready2Read += value =>
    {
        if (value == lastReady2) return;
        lastReady2 = value;
        Console.Error.WriteLine($"[ready2] K=0{machine.Cpu.K:X4} value=0{value:X}");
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
if (traceLockstep)
    machine.Cpu.InstructionTrace = r =>
    {
        if (!lockstepArmed || lockstepStopped) return;
        if (!lockstepStarted)
        {
            if (r.Before.K != lockstepStart || r.Before.IsRightHalf) return;
            lockstepStarted = true;
        }
        var supervisor = machine.Cpu.Supervisor;
        uint[] m = r.Before.M.ToArray();
        string regs = string.Join(",", Enumerable.Range(0, 16)
            .Select(i => Convert.ToString((long)m[i], 8)));
        string rp = string.Join(";", Enumerable.Range(0, 8).Select(g =>
            string.Join(".", machine.MappedMemory!.Assignment.GetAssignmentGroup((uint)g)
                .Select(page => Convert.ToString((long)page, 8)))));
        string rz = string.Join(".", Enumerable.Range(0, 4).Select(g =>
            Convert.ToString((long)machine.MappedMemory!.Assignment.GetProtectionGroup((uint)g), 8)));
        Console.Error.WriteLine($"[ls] {lockstepCount} " +
            $"K=0{Convert.ToString((long)r.Before.K, 8)} H={(r.Before.IsRightHalf ? 1 : 0)} " +
            $"raw=0{Convert.ToString((long)r.RawInstruction, 8)} op={r.Instruction.Opcode} " +
            $"addr=0{Convert.ToString(r.Instruction.Address, 8)} reg={r.Instruction.Register} " +
            $"A=0{Convert.ToString((long)r.Before.A.Value, 8)} " +
            $"Y=0{Convert.ToString((long)r.Before.Y.Value, 8)} " +
            $"C=0{Convert.ToString((long)r.Before.C, 8)} CA={(r.Before.CActive ? 1 : 0)} " +
            $"PSW=0{Convert.ToString((long)(supervisor?.Status.EncodedControls ?? 0), 8)} " +
            $"SPSW=0{Convert.ToString((long)(supervisor?.SavedFlags ?? 0), 8)} " +
            $"M={regs} RP={rp} RZ={rz} " +
            $"GRP=0{Convert.ToString((long)(machine.SupervisorIo?.ExternalInterrupts ?? 0), 8)} " +
            $"PRP=0{Convert.ToString((long)(machine.SupervisorIo?.PendingExternalInterrupts ?? 0), 8)}");
        lockstepCount++;
        if (lockstepCount >= lockstepMax)
        {
            lockstepStopped = true;
            Console.Error.WriteLine("[ls] max reached");
        }
        else if (r.Before.K == lockstepStop && !r.Before.IsRightHalf)
        {
            lockstepStopped = true;
            Console.Error.WriteLine("[ls] reached stop PC");
        }
    };

long reported = 0;
LoadResult? cardResult = null;
if (runCardJob)
{
    boot.ConfigurePrinter(0);
    boot.ConfigurePrinter(1); // reference card-run.ini attaches prn0 and prn1
    // Reference printer timing (SIMH besm6_printer.c: 1.4 ms/shift, 1 ms/zero)
    // at the 10 MHz model clock. The defaults (20 ticks) retire a line far too
    // quickly for the DD's hammer/sync loop.
    machine.SupervisorIo!.PrinterPulseTicks = 14_000;
    machine.SupervisorIo.PrinterZeroTicks = 10_000;
    int state = 0;
    long total = 0, sentAt = 0;
    const long chunk = 10_000;
    long budget = cardBudget;
    long nextProgress = 1_000_000;
    int idleChunks = 0;
    while (total < budget)
    {
        var step = boot.Run(chunk);
        total += step.Instructions;
        cardResult = step;
        idleChunks = step.Instructions == 0 ? idleChunks + 1 : 0;
        if (total >= nextProgress)
        {
            Console.Error.WriteLine($"[job] progress at {total}: state={state} console={boot.ConsoleBytes.Count} printer={boot.PrinterLines.Count} K=0{machine.Cpu.K:X4}");
            Console.Error.Flush();
            nextProgress = total + 1_000_000;
        }
        string console = boot.ConsoleText;
        switch (state)
        {
            case 0 when console.Contains("W23"):
                boot.TypeConsoleLine("");
                sentAt = total; state = 1;
                Console.Error.WriteLine($"[job] at {total}: catalog done, sent empty line");
                break;
            case 1 when console.Contains("!!!") || total - sentAt > 2_000_000:
                boot.TypeConsoleLine("040489D");
                sentAt = total; state = 2;
                Console.Error.WriteLine($"[job] at {total}: sent date");
                break;
            case 2 when console.Contains("04/04/89") || total - sentAt > 2_000_000:
                boot.TypeConsoleLine("T");
                sentAt = total; state = 3;
                Console.Error.WriteLine($"[job] at {total}: sent T");
                break;
            case 3 when console.Contains("ПЛАНИРОВЩИК"):
                boot.SetPlannerSwitches();
                boot.TypeConsoleLine("A1P");
                sentAt = total; state = 4;
                Console.Error.WriteLine($"[job] planner at {total}: sent A1P");
                break;
            case 4 when (console.Contains("А1Р") && machine.SupervisorIo!.IsConsoleInputIdle) ||
                total - sentAt > 5_000_000:
                traceArmed = true;
                lockstepArmed = true;
                boot.TypeConsoleLine("01\u0412");
                state = 5;
                Console.Error.WriteLine($"[job] at {total}: sent 01B (echo={(console.Contains("А1Р"))})");
                break;
        }
        if (boot.PrinterLines.Count > 0 && total % 10_000_000 < chunk)
        {
            Console.Error.WriteLine($"[job] printer lines={boot.PrinterLines.Count} last={boot.PrinterLines[^1].Trim()}");
            Console.Error.Flush();
        }
        if (step.ErrorMessage is not null ||
            (state == 5 && boot.PrinterLines.Any(line => line.Contains("HELLO"))) ||
            (state >= 4 && step.Stopped) || idleChunks >= 50) break;
    }
    Console.Error.WriteLine($"[job] state={state} total={total} printerLines={boot.PrinterLines.Count} consoleBytes={boot.ConsoleBytes.Count} stopped={cardResult?.Stopped} idle={idleChunks}");
    Console.Error.Flush();
}
var result = cardResult ?? boot.Run(limit, count =>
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
