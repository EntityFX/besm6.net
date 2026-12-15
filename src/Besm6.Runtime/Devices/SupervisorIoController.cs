using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Processor.Cpu;
using Besm6.Processor.Memory;
using Besm6.Runtime.Devices;
using Besm6.Runtime.Execution;
using System.Buffers.Binary;
using System.Numerics;

namespace Besm6.Runtime;

/// <summary>
/// Selected DISPAK configuration: two drums, two KMD channels, sixteen disks and two byte
/// consoles. Register/port layouts follow pinned reference BESM6 (9e318d16), not its
/// host-time scheduling. CompletionDelayTicks is a functional delay, not hardware time.
/// DMA bypasses RP/RZ and both CPU buffers, as an external physical memory request.
/// </summary>
public sealed partial class SupervisorIoController : IHardwareSupervisorIo
{
    public SupervisorIoController HardwareController => this;
    public const int ZoneWords = 1032;
    public const int FormattedDiskZones = 1015; // DISK_TOTBLK 01767 in pinned reference.
    public const ulong Channel3Free = 1UL << 28;
    public const ulong Channel4Free = 1UL << 27;
    public const ulong PanelRequestInterrupt = 1UL << 31;
    public const ulong TimerInterrupt = 1UL << 39;
    public const ulong SlowClockInterrupt = 1UL << 9;
    public const ulong PeripheralInterrupt = 1UL << 36;
    public const ulong Drum1Free = 1UL << 45;
    public const ulong Drum2Free = 1UL << 44;
    public const ulong SerialInterrupt = 1UL << 18;
    public const ulong SerialInputStart = 1UL << 30;
    private const ulong WiredInterrupts = (3UL << 44) | (15UL << 32) | (31UL << 24);
    private const uint WiredPeripheral = (3U << 20) | (15U << 14);
    private const uint PageMode = 1U << 18;
    private const uint ReadOperation = 1U << 17;
    private const uint SystemDataOnly = 1U << 20;
    private const uint GoodStatus = 0x300100;
    private readonly MappedMemoryBackend _memory;
    private readonly IEventScheduler _scheduler;
    private readonly Action _interruptChanged;
    private ulong _interrupts;
    private uint _peripheral;
    private uint _peripheralMask;
    private uint _panelTableau; // 033 0177 write / 04177 read (reference tableau)
    private uint _ready = 3U << 18; // Negative printer readiness: one means disconnected.

    public ulong ExternalInterrupts => _interrupts;
    public ulong ExternalInterruptMask { get; private set; }
    public ulong PendingExternalInterrupts => _interrupts & ExternalInterruptMask;
    /// <summary>PRP request pending against the 033 034 mask. It is an external
    /// interrupt source like GRP, but it is not a bit of the main interrupt
    /// register returned by REG 037 (Mod 0237).</summary>
    public bool PendingPeripheralInterrupt => (_peripheral & _peripheralMask) != 0;
    public uint PeripheralInterrupts => _peripheral;
    public uint PeripheralInterruptMask => _peripheralMask;
    private ulong _completionDelayTicks = 20;
    public ulong CompletionDelayTicks
    {
        get => _completionDelayTicks;
        set { if (value == 0) throw new ArgumentOutOfRangeException(nameof(value)); _completionDelayTicks = value; }
    }
    private ulong? _printerPulseTicks, _printerZeroTicks;
    /// <summary>Functional character/zero-event periods, independent of DMA.
    /// Defaults retain CompletionDelayTicks; these are not physical hardware times.</summary>
    public ulong PrinterPulseTicks
    {
        get => _printerPulseTicks ?? CompletionDelayTicks;
        set { if (value == 0) throw new ArgumentOutOfRangeException(nameof(value)); _printerPulseTicks = value; }
    }
    public ulong PrinterZeroTicks
    {
        get => _printerZeroTicks ?? CompletionDelayTicks;
        set { if (value == 0) throw new ArgumentOutOfRangeException(nameof(value)); _printerZeroTicks = value; }
    }
    public int CompletedTransfers { get; private set; }
    public int CompletedHeaderReads { get; private set; }
    public int CompletedDrumTransfers { get; private set; }
    public event Action<int, byte>? ConsoleOutput;
    public event Action<int, byte>? SerialOutput;
    /// <summary>Host observation of a drum exchange: controller, zone, memory address, read.</summary>
    public event Action<int, int, uint, bool>? DrumTransfer;
    /// <summary>Raw KUS command before decoding.</summary>
    public event Action<int, uint>? DrumCommand;
    /// <summary>Completed drum transfer: controller, zone, data memory address.</summary>
    public event Action<int, int, uint>? DrumCompleted;
    /// <summary>Host observation of a disk exchange: controller, zone, memory address, read.</summary>
    public event Action<int, int, uint, bool>? DiskTransfer;
    /// <summary>Card reader control word (033 0150/0151): reader, command.</summary>
    public event Action<int, uint>? CardControl;
    /// <summary>Console input byte injected by the host: channel, seven-bit code.</summary>
    public event Action<int, byte>? ConsoleInputInjected;
    /// <summary>Console input byte read by the guest: channel, code.</summary>
    public event Action<int, byte>? ConsoleInputRead;
    /// <summary>READY2 (04102) polled by the guest: value.</summary>
    public event Action<uint>? Ready2Read;
    /// <summary>Card reader column event: reader, column (-1 = card start), register.</summary>
    public event Action<int, int, uint>? CardColumn;
    /// <summary>Guest read of the VU data register 04150/04154: reader, register.</summary>
    public event Action<int, uint>? CardDataRead;
    /// <summary>Guest write/read of the panel tableau 0177/04177.</summary>
    public event Action<bool, uint>? PanelTableau;
    /// <summary>Card deck attached: reader, number of cards.</summary>
    public event Action<int, int>? CardDeckAttached;
    /// <summary>Raw disk exchange command (033 3/4): controller, KUS word.</summary>
    public event Action<int, uint>? DiskCommand;
    /// <summary>Disk unit selected by 033 023/024: controller, unit.</summary>
    public event Action<int, int>? DiskUnitSelected;
    /// <summary>Started disk exchange: controller, unit, zone, half/track, page mode, read.</summary>
    public event Action<int, int, int, int, bool, bool>? DiskExchange;
    /// <summary>Completed disk exchange: controller, unit, data memory address.</summary>
    public event Action<int, int, uint>? DiskCompleted;
    /// <summary>Host observation of framing/queued input; does not change guest interrupts.</summary>
    public bool IsSerialIdle
    {
        get
        {
            for (int index = 0; index < _serialLines.Length; index++)
            {
                var line = _serialLines[index];
                if (line.Connected && (line.OutputStage != 0 || line.InputStage != 0 ||
                    line.Input.Count != 0 || (_serialOut & (1U << (23 - index))) != 0)) return false;
            }
            return true;
        }
    }
    public event Action<int>? SerialFramingError;
    /// <summary>One printed line, with up to ten overprints; bytes are GOST codes, 255 denotes blank.</summary>
    public event Action<int, byte[][]>? PrinterOutput;
    /// <summary>АЦПУ ЕС-7032/7033 text stream: decoded ДКОИ text, with CR for
    /// overprint and LF/FF for the commanded skip.</summary>
    public event Action<int, string>? EsPrinterOutput;

    public SupervisorIoController(MappedMemoryBackend memory, IEventScheduler scheduler,
        Action externalInterruptChanged)
    {
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _interruptChanged = externalInterruptChanged ?? throw new ArgumentNullException(nameof(externalInterruptChanged));
    }

    /// <summary>
    /// reference cpu_reset clears GRP and MGRP; the attach-time drum-free bit is
    /// therefore dropped before the dispatcher starts and the OS re-asserts it
    /// through the drum exchange. PRP/MPRP are device-driven and are not
    /// cleared here, exactly as in cpu_reset.
    /// </summary>
    public void Reset()
    {
        _interrupts = 0;
        ExternalInterruptMask = 0;
    }

    public Word48 ReadRegister(uint register) => register is 31 or 159
        ? new(_interrupts) : throw Unsupported("register read", register);

    public void WriteRegister(uint register, Word48 value)
    {
        switch (register)
        {
            case 29: PlotterWrite(value.Value); break; // REG 035: CalComp output (no-op when absent)
            case 30: ExternalInterruptMask = value.Value; break; // REG 036
            case 31: _interrupts &= value.Value | WiredInterrupts; break; // REG 037
            default: throw Unsupported("register write", register);
        }
        NotifyInterrupts();
    }

    /// <summary>
    /// Selected reference <c>check_initial_setup</c>: answer the OS operator-panel
    /// setup request. The OS exposes the setup cells TAKEN 0442 (bit 46
    /// enabled, bit 6 all done), MGRP_COPY 01455 and YEAR 0221; while the
    /// dispatcher's panel-request mask bit (GRP bit 32) is enabled, install the
    /// documented operator shift (ТР4/5/6) and raise GRP bit 32. The date/time
    /// branch is deliberately left to the guest's own 040489D/T commands so the
    /// calibrated guest clock remains the authority.
    /// </summary>
    public void CheckInitialSetup()
    {
        var pm = _memory.PhysicalMemory;
        ulong taken = pm.ReadRaw(0x122).Data.Value; // 0442
        if ((taken & (1UL << 46)) == 0 || (taken & (1UL << 6)) != 0) return;
        if ((ExternalInterruptMask & PanelRequestInterrupt) == 0) return;
        ulong mgrpCopy = pm.ReadRaw(0x32D).Data.Value; // 01455
        if (((mgrpCopy >> 21) & 3) == 0)
        {
            // Operator shift number: ТР6=010, ТР4=1, ТР5 bit 21.
            _memory.SetPanel(6, MemoryWord50.Form(new(8), false, false));
            _memory.SetPanel(4, MemoryWord50.Form(new(1), false, false));
            _memory.SetPanel(5, MemoryWord50.Form(new(1UL << 21), false, false));
        }
        else
        {
            // Operator display date/time: ТР6=016, ТР4=0, ТР5=HHMM;
            // YEAR 0221 receives the packed date with its low three bits.
            var now = DateTime.Now;
            ulong low = pm.ReadRaw(0x91).Data.Value & 7; // 0221
            ulong date = (ulong)(now.Day / 10) << 33 |
                (ulong)(now.Day % 10) << 29 |
                (ulong)(now.Month / 10) << 28 |
                (ulong)(now.Month % 10) << 24 |
                (ulong)(now.Year % 10) << 20 |
                (ulong)((now.Year / 10) % 10) << 16 | low;
            pm.WriteRaw(0x91, MemoryWord50.Form(new(date), false, false));
            _memory.SetPanel(6, MemoryWord50.Form(new(14), false, false)); // 016
            _memory.SetPanel(4, MemoryWord50.Form(new(0), false, false));
            ulong time = ((ulong)(uint)(now.Hour / 10) << 12) |
                ((ulong)(uint)(now.Hour % 10) << 8) |
                ((ulong)(uint)(now.Minute / 10) << 4) |
                (ulong)(uint)(now.Minute % 10);
            _memory.SetPanel(5, MemoryWord50.Form(new(time), false, false));
        }
        RaiseInterrupts(PanelRequestInterrupt); // GRP_PANEL_REQ
    }

    public void RaiseInterrupts(ulong bits)
    {
        _interrupts |= bits & Word48.Mask48;
        NotifyInterrupts();
    }

    public Word48 ReadDevice(uint address)
    {
        uint port = address & 0x8FF; // Aex & 04377
        return port switch
        {
            2048 => new(0), // 04000: ОС Дубна poll after ДРМ write, reference ACC=0
            2051 or 2052 => new(_channels[port - 2051].Status), // 04003/04004
            2058 => new((ulong)(uint)EsCountRegister()), // 04012: ES-5017 words read by last exchange
            2060 or 2061 => new(_paperReaders[port - 2060].Register), // 04014/04015 FS byte
            2072 => new(_peripheral & 0xFFF000), // 04030
            2073 => new(_ready), // 04031: mixed positive FS/negative printer readiness
            2076 => new((_peripheral & 0xFFF) | 0x1F), // 04034: reference forced low bits 0..4
            2077 => new(_diskErrors | _drumErrors | _mgFail), // 04035
            2071 => new(ReadEsDrp()), // 04027: ДРП of both АЦПУ ЕС
            2104 or 2105 => new(ReadEsPrinter((int)(port - 2104))), // 04070/04071: АЦПУ ЕС state byte
            2112 => new(_serialIn), // 04100: multiplexed serial input bits
            2114 => ReadReady2(), // 04102: card reader / punch READY2
            2115 or 2116 or 2117 or 2118 => new(MgState((int)(port - 2115))), // 04103..04106: mg_state
            2119 => new(0), // 04107: ML write-control status, reference ACC=0
            2125 => new((ulong)(uint)EsStatusRegister()), // 04115: es_status, ES-5017 not attached
            2127 => new((ulong)(uint)EsErrorsRegister()), // 04117: es_errors
            2147 => new(0), // 04143: mux_read, no mux syllable pending
            2152 => ReadVuRegister(0), // 04150: card reader 1 data
            2155 => new(ReadPlotterStatus()), // 04153: clc_status
            2156 => ReadVuRegister(1), // 04154: card reader 2 data
            >= 2160 and <= 2167 => new(CardPunchRead((int)(port - 2160))), // 04160..04167 pi_read
            2168 or 2169 or 2170 or 2171 => new(0), // 04170..04173 paper-tape check code, no gate -> 0
            >= 2176 and <= 2207 => new(OsaRead((int)(port - 2176))), // 04200..04237: OSA read
            2172 or 2173 => ReadConsoleInput((int)(port - 2172)), // 04174/04175
            2175 => ReadPanelTableau(), // 04177: display panel tableau
            2054 or 2055 => throw UnimplementedDevice(address), // 04006/04007: reference STOP_UNIMPLEMENTED
            >= 2144 and <= 2159 => throw UnimplementedDevice(address), // 04140..04157: reference STOP_UNIMPLEMENTED (unhandled cases above)
            _ => throw Unsupported("device read", address)
        };
    }

    public void WriteDevice(uint address, Word48 value)
    {
        uint port = address & 0x8FF; // Aex & 04377
        uint command = (uint)value.Value;
        switch (port)
        {
            case 0: break; // Momentary printer solenoid release: completed strikes are retained, as in pinned reference.
            case 1: case 2: TransferDrum((int)port - 1, command); break;
            case 3: case 4: SetupDisk((int)port - 3, command); break;
            case 5: case 6: MgIo((int)port - 3, command); break; // 005/006: mg_io (low 32 bits)
            case 8: case 9: ControlPaperReader((int)port - 8, command & 7); break;
            case 12: case 13: ControlPrinter((int)port - 12, command & 15); break;
            case 104: case 105: ControlCardReader((int)port - 104, command & 0x1F); break; // 0150/0151
            case 19: case 20: ControlDisk((int)port - 19, command); break; // 023/024
            case 22: SetEsDrmMask(command & 0xFFFFFF); break; // 026: ДРМ mask of АЦПУ ЕС
            case 24: _peripheral &= (command & 0xFFFFFF) | WiredPeripheral; NotifyInterrupts(); break; // 030
            case 25: RaiseInterrupts((ulong)(command & 0xFFFFFF) << 24); break; // 031
            case 28:
            {
                // reference 033 034: clc_unmasked fires when the plotter bit is newly unmasked.
                uint previousMask = _peripheralMask;
                bool plotterNewlyUnmasked = ((command & ~previousMask) & PlotterPrpBit) != 0;
                _peripheralMask = command & 0xFFFFFF;
                if (plotterNewlyUnmasked) PlotterUnmasked();
                NotifyInterrupts();
                break; // 034: MPRP
            }
            case 56: case 57: ControlEsPrinter((int)port - 56, command & 0x1FFF); break; // 070/071: АЦПУ ЕС КУС
            case 96: _serialOut = command & 0xFFFFFF; break; // 0140 serial output bits
            case 98: _peripheral |= command & 0xFFFFFF; NotifyInterrupts(); break; // 0142 software set of PRP bits
            case 103: break; // 0147 power supply control has no simulated observable effect
            case 106: PlotterMove(value.Value); break; // 0152: CalComp direct pen move (full 48-bit ACC)
            case 107: ClearMuxInterface(); break; // 0153: гашение аппаратуры сопряжения (reference mux_clear)
            case 124: case 125: PrintConsole((int)port - 124, (byte)command); break;
            case 127:
                _panelTableau = command & 0xFFFFFF;
                PanelTableau?.Invoke(true, _panelTableau);
                break; // 0177 display panel tableau
            case 97: MgFormat(command); break; // 0141: mg_format
            case 99: break; // 0143: mux_send, no mux line attached (nothing observable to schedule)
            case 108: case 109: ControlCardPunch((int)port - 108, command & 0xFFFFFF); break; // 0154/0155: pi_control
            case >= 112 and <= 119: CardPunchWrite((int)port - 112, command & 0xFFFFF); break; // 0160..0167: pi_write
            case 120: case 121: ControlPaperTapePunch((int)port - 120, command & 0xFF); break; // 0170/0171: pl_control
            case 122: case 123: break; // 0172/0173: potential plotter output, debug only in reference
            case 126: break; // 0176: tmgu_input_ack, no TMGU byte pending
            default:
                if (port is >= 32 and <= 47) { StrikePrinter(port >= 40 ? 1 : 0, (int)(port & 7), command & 65535); break; }
                if (port is >= 64 and <= 95) { MgCtl((int)(port - 64), command); break; } // 0100..0137: mg_ctl (low 32 bits)
                if (port is >= 128 and <= 159) { OsaWrite((int)(port - 128), value.Value); break; } // 0200..0237: OSA write (full 48-bit ACC)
                if (port is >= 2176 and <= 2207) break; // 04200..04237: OSA register write is not reachable via EXT read path
                throw Unsupported("device write", address);
        }
    }

    private static ProcessorException UnimplementedDevice(uint address) =>
        new($"Unimplemented supervisor device address: octal {Convert.ToString(address, 8)}.");

    private Word48 ReadPanelTableau()
    {
        PanelTableau?.Invoke(false, _panelTableau);
        return new(_panelTableau);
    }

    private Word48 ReadVuRegister(int reader)
    {
        uint value = _vuReaders[reader].Register;
        CardDataRead?.Invoke(reader, value);
        return new(value);
    }

    private Word48 ReadReady2()
    {
        Ready2Read?.Invoke(_ready2);
        return new(_ready2);
    }

    private Word48 ReadConsoleInput(int channel)
    {
        ConsoleInputRead?.Invoke(channel, _consoleInput[channel]);
        return new(_consoleInput[channel]);
    }

    /// <summary>Host console injection; guest acknowledgement is through PRP, not a read.</summary>
    private void NotifyInterrupts()
    {
        // PRP pending is an external-interrupt source, but it is not a live
        // bit of GRP. reference op_int_2 latches GRP_SLAVE only when the CPU
        // actually accepts the external interrupt; a normal REG 037 read sees
        // only GRP.
        _interruptChanged();
    }

    /// <summary>reference op_int_2: a pending PRP request latches GRP_SLAVE on
    /// external-interrupt entry so the handler can identify the cause.</summary>
    public void LatchPeripheralInterrupt()
    {
        if ((_peripheral & _peripheralMask) != 0) _interrupts |= PeripheralInterrupt;
    }
    private static ulong ReadyMask(int index) => index == 0 ? Channel3Free : Channel4Free;
    private static uint FailureMask(int index) => index == 0 ? 16U : 8U;
    private static void ValidateDrum(int controller)
    {
        if (controller is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(controller));
    }

    private static NotSupportedException Unsupported(string operation, uint address)
        => new($"Unsupported supervisor {operation}: octal {Convert.ToString(address, 8)}.");
}
