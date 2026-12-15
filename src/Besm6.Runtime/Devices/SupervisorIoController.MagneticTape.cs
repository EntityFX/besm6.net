using Besm6.Architecture.Memory;
using Besm6.Processor.Cpu;
using Besm6.Runtime.Storage;
using System.Buffers.Binary;

namespace Besm6.Runtime;

/// <summary>
/// MG3..MG6 magnetic-tape controllers and the MG4 ES-5017 personality
/// (reference model). Units are numbered 0..31 as controller*8 + unit.
/// Native tape records use standard tape format; BESM-6 zones are
/// 8+1024 50-bit words stored in 8-byte little-endian slots, while ES
/// commands can use the 6-byte-per-word packed form. Transport records and
/// status/error/format/timing semantics follow reference; physical gap/erase
/// modelling is limited to record/TMK files.
/// </summary>
public sealed partial class SupervisorIoController
{
    private const uint MgOfflineStatus = 0xFF00;
    private const uint MgClearInterrupt = 0x800000;
    private const uint MgReadCommand = 0x20000;
    private const uint MgReadSysData = 0x100000;
    private const uint MgPage = 0x1F000;
    private const uint MgBlock = 0x1800000;
    private const uint MgReadOnlyBit = 1u << 16;
    private const uint MgOfflineBit = 1u << 8;
    private const int MgZoneBytes = (8 + 1024) * 8;
    private const int EsZoneBytes = (8 + 1024) * 8;

    private const uint EsFwd = 1u << 2;
    private const uint EsBack = 1u << 3;
    private const uint EsGrpFwd = 1u << 4;
    private const uint EsGrpBack = 1u << 5;
    private const uint EsWtm = 1u << 6;
    private const uint EsErase = 1u << 7;
    private const uint EsRewind = 1u << 8;
    private const uint EsUnload = 1u << 9;
    private const uint EsStop = 1u << 12;
    private const uint EsMotion = EsFwd | EsBack | EsGrpFwd | EsGrpBack | EsWtm | EsErase | EsRewind | EsUnload;
    private const uint EsModeEs = 1u << 3;
    private const uint EsLong = 1u << 15;
    private const uint EsBlock = 0x3800000;
    private const uint EsAbzac = 3;
    private const int EsErrTmk = 0x400;
    private const int EsErrLong = 0x800;
    private const int EsErrCrc = 0x1000;

    private readonly MgController[] _mgControllers = [new(0), new(1), new(2), new(3)];
    private readonly MgUnit[] _mgUnits = Enumerable.Range(0, 32).Select(_ => new MgUnit()).ToArray();
    private uint _mgFail;
    private ulong _mgIoDelayTicks = 40_000; // reference MG_IO_DELAY = 40 ms.
    private ulong _mgMoveDelayTicks = 20_000; // reference MG_MOVE_DELAY = 20 ms.
    private ulong _mgGapDelayTicks = 2_000; // reference MG_GAP_DELAY = 2 ms.
    private ulong _mgEraseDelayTicks = 50_000; // reference MG_ERASE_USEC = 50 ms.

    public int MgSelectedUnit => _mgControllers[1].Selected;
    public uint MgErrors => _mgFail;
    public ulong MgIoDelayTicks { get => _mgIoDelayTicks; set => SetPositive(ref _mgIoDelayTicks, value); }
    public ulong MgMoveDelayTicks { get => _mgMoveDelayTicks; set => SetPositive(ref _mgMoveDelayTicks, value); }
    public ulong MgGapDelayTicks { get => _mgGapDelayTicks; set => SetPositive(ref _mgGapDelayTicks, value); }
    public ulong MgEraseDelayTicks { get => _mgEraseDelayTicks; set => SetPositive(ref _mgEraseDelayTicks, value); }

    private static void SetPositive(ref ulong field, ulong value)
    {
        if (value == 0) throw new ArgumentOutOfRangeException(nameof(value));
        field = value;
    }

    /// <summary>Select the MG4 ES-5017 personality (reference set mg4 es).</summary>
    public void ConfigureMgEs(bool es)
    {
        for (int unit = 8; unit < 16; unit++)
            if (_mgUnits[unit].Attached && _mgControllers[1].Es != es)
                throw new InvalidOperationException("Detach MG4 tapes before changing the controller type.");
        _mgControllers[1].Es = es;
    }

    /// <summary>Attach one native/ES tape unit (0..31 = controller*8+unit) from standard tape bytes.</summary>
    public void AttachTapeImage(int unit, ReadOnlySpan<byte> bytes, bool readOnly = false)
    {
        if ((uint)unit >= 32) throw new ArgumentOutOfRangeException(nameof(unit));
        var tape = new TapeRecordImage(bytes, readOnly);
        AttachMagneticTape(unit, tape, readOnly);
    }

    /// <summary>Attach an already parsed standard tape image.</summary>
    public void AttachMagneticTape(int unit, TapeRecordImage tape, bool readOnly = false)
    {
        if ((uint)unit >= 32) throw new ArgumentOutOfRangeException(nameof(unit));
        ArgumentNullException.ThrowIfNull(tape);
        CancelMgPending(unit);
        var state = _mgUnits[unit];
        var controller = _mgControllers[unit >> 3];
        int num = unit & 7;
        state.Attached = true;
        state.ReadOnly = readOnly;
        state.Tape = tape;
        state.Cmd = 0;
        state.InIo = false;
        state.EsOp = 0;
        controller.Status &= ~(MgOfflineBit << num);
        if (readOnly) controller.Status |= MgReadOnlyBit << num;
        else controller.Status &= ~(MgReadOnlyBit << num);
        if (!controller.Es) _interrupts |= controller.MaskFree;
        NotifyInterrupts();
    }

    public void DetachMagneticTape(int unit)
    {
        if ((uint)unit >= 32) return;
        CancelMgPending(unit);
        var state = _mgUnits[unit];
        var controller = _mgControllers[unit >> 3];
        int num = unit & 7;
        state.Attached = false;
        state.InIo = false;
        state.EsOp = 0;
        state.Cmd = 0;
        state.Tape = null;
        controller.Status |= (MgReadOnlyBit << num) | (MgOfflineBit << num);
        controller.Status &= ~(1u << num);
        NotifyInterrupts();
    }

    public byte[] SnapshotMagneticTape(int unit)
    {
        if ((uint)unit >= 32 || _mgUnits[unit].Tape is not { } tape)
            throw new InvalidOperationException("Magnetic tape is not attached.");
        return tape.ToBytes();
    }

    public IReadOnlyList<byte[]?> SnapshotMagneticTapeRecords(int unit)
    {
        if ((uint)unit >= 32 || _mgUnits[unit].Tape is not { } tape)
            throw new InvalidOperationException("Magnetic tape is not attached.");
        var result = new List<byte[]?>();
        // Re-serializing through ToBytes keeps the snapshot independent of the live position.
        var parsed = new TapeRecordImage(tape.ToBytes());
        while (true)
        {
            var status = parsed.ReadForward(out byte[]? record);
            if (status == TapeRecordStatus.Eom) break;
            result.Add(record);
        }
        return result;
    }

    private uint MgState(int controller) => (uint)_mgControllers[controller].Status;

    private void MgIo(int controller, uint op)
    {
        var c = _mgControllers[controller];
        int dev = (int)((op >> 7) & 7);
        int memory = (int)(((op & MgPage) >> 2) | ((op & MgBlock) >> 8));
        int first = (controller & 1) * 2;
        for (int i = first; i <= first + 1; i++)
        {
            var target = _mgControllers[i];
            target.Op = op;
            target.Dev = dev;
            target.Memory = memory;
            target.Armed = true;
        }
        _mgFail &= ~c.MaskFail;
        _interrupts &= ~c.MaskFree;
        NotifyInterrupts();
    }

    private void MgFormat(uint op)
    {
        var c = _mgControllers[3];
        c.Format = (int)(op & 3);
        if (c.LastMoving < 0) return;
        int unit = 24 + c.LastMoving;
        var state = _mgUnits[unit];
        bool moving = (c.Status & (1u << c.LastMoving)) != 0;
        if (c.Format == 2)
        {
            // reference mg_format case 2: erasure runoff after 50 ms; mode 1 only logs.
            if (state.Attached && moving)
                ScheduleMg(unit, _mgEraseDelayTicks, () => MgEvent(unit));
            return;
        }
        if (c.Format != 3 || !state.Attached || !moving) return;
        // reference mg_format case 3: cancel the timed movement, write the pending
        // write exchange zone (or a zero synchrotrack), and self-sustain.
        CancelMgPending(unit);
        state.InIo = false;
        if (c.LastMoving == c.Dev && c.Armed && (c.Op & MgReadCommand) == 0)
        {
            state.Cmd = c.Op;
            c.Armed = false;
            MgWrite(unit);
            _interrupts |= c.MaskFree;
        }
        else if (state.Tape is not null)
        {
            var status = state.Tape.WriteRecord(new byte[MgZoneBytes]);
            if (status != TapeRecordStatus.Ok) _mgFail |= c.MaskFail;
        }
        NotifyInterrupts();
    }

    private void MgCtl(int unit, uint op)
    {
        if ((uint)unit >= 32) return;
        var c = _mgControllers[unit >> 3];
        int num = unit & 7;
        if (c.Es)
        {
            EsCtl(unit, op);
            return;
        }
        if (op == MgClearInterrupt)
        {
            _interrupts &= ~c.MaskDone;
            NotifyInterrupts();
            return;
        }
        if ((op & MgClearInterrupt) != 0)
            throw new ProcessorException("Clearing tape interrupts combined with another operation.");
        var state = _mgUnits[unit];
        if (!state.Attached || state.Tape is null)
        {
            _mgFail |= c.MaskFail;
            NotifyInterrupts();
            return;
        }
        _mgFail &= ~c.MaskFail;
        c.LastMoving = num;
        if (c.Format != 0)
        {
            c.Status |= 1u << num;
            if (c.Format == 2) ScheduleMg(unit, _mgEraseDelayTicks, () => MgEvent(unit));
            NotifyInterrupts();
            return;
        }
        bool move = (op & 1) != 0;
        bool back = (op & 2) != 0;
        if (num == c.Dev && move && !back && c.Armed)
        {
            if ((c.Op & MgReadCommand) == 0 && state.ReadOnly)
            {
                _mgFail |= c.MaskFail;
                NotifyInterrupts();
                return;
            }
            state.Cmd = c.Op;
            state.InIo = true;
            c.Armed = false;
            _mgControllers[(unit >> 3) ^ 1].Armed = false;
            c.Status |= 1u << num;
            ScheduleMg(unit, _mgIoDelayTicks, () => MgEvent(unit));
            NotifyInterrupts();
            return;
        }
        if (move)
        {
            if (back)
            {
                if (state.Tape.AtBot)
                    ScheduleMg(unit, _mgGapDelayTicks, () => MgEvent(unit));
                else
                {
                    state.Tape.SpaceReverse();
                    ScheduleMg(unit, _mgMoveDelayTicks, () => MgEvent(unit));
                }
            }
            else
            {
                var status = state.Tape.ReadForward(out byte[]? record);
                if (status == TapeRecordStatus.Ok && record is not null && record.Length == MgZoneBytes)
                    CopySystemData(unit >> 3, record);
                ScheduleMg(unit, _mgMoveDelayTicks, () => MgEvent(unit));
            }
            c.Status |= 1u << num;
            NotifyInterrupts();
        }
    }

    private void ScheduleMg(int unit, ulong ticks, Action callback)
    {
        var state = _mgUnits[unit];
        CancelMgPending(unit);
        state.Pending = ScheduleIo(IoEventKind.MagneticTape, ticks, callback);
    }

    private void CancelMgPending(int unit)
    {
        var state = _mgUnits[unit];
        if (state.Pending is IoEventToken token) CancelIo(token);
        state.Pending = null;
    }

    private void MgEvent(int unit)
    {
        var state = _mgUnits[unit];
        state.Pending = null;
        int ctlr = unit >> 3;
        int num = unit & 7;
        var c = _mgControllers[ctlr];
        if (c.Es)
        {
            EsEvent(unit);
            return;
        }
        if (state.InIo)
        {
            if ((state.Cmd & MgReadCommand) != 0) MgRead(unit);
            else MgWrite(unit);
            _interrupts |= c.MaskFree;
            state.InIo = false;
            ScheduleMg(unit, _mgGapDelayTicks, () => MgEvent(unit));
            NotifyInterrupts();
            return;
        }
        c.Status &= ~(1u << num);
        c.Status &= ~(MgOfflineBit << num);
        _interrupts |= c.MaskDone;
        NotifyInterrupts();
    }

    private MemoryWord50 ReadPhysicalWord(uint address) =>
        _memory.PhysicalMemory.ReadRaw(address);

    private void WritePhysicalWord(uint address, MemoryWord50 word) =>
        _memory.PhysicalMemory.WriteRaw(address, word);

    private static ulong ReadTapeWord(byte[] data, int index)
    {
        ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(index * 8, 8));
        return raw & MemoryWord50.Mask50;
    }

    private static void WriteTapeWord(byte[] data, int index, ulong raw)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(index * 8, 8), raw & MemoryWord50.Mask50);
    }

    private int MgSysDataAddress(int controller) => controller <= 1 ? 0x28 : 0x30; // 050 / 060 octal.

    private int MgZonePage(uint command) =>
        (int)(((command & MgPage) >> 2) | ((command & MgBlock) >> 8));

    private void CopySystemData(int controller, byte[] record)
    {
        uint baseAddress = (uint)MgSysDataAddress(controller);
        for (int i = 0; i < 8; i++)
            WritePhysicalWord(baseAddress + (uint)i, new MemoryWord50(ReadTapeWord(record, i)));
    }

    private void MgRead(int unit)
    {
        var state = _mgUnits[unit];
        if (state.Tape is null) return;
        var c = _mgControllers[unit >> 3];
        var status = state.Tape.ReadForward(out byte[]? record);
        if (status != TapeRecordStatus.Ok || record is null || record.Length != MgZoneBytes)
        {
            _mgFail |= c.MaskFail;
            NotifyInterrupts();
            return;
        }
        CopySystemData(unit >> 3, record);
        if ((state.Cmd & MgReadSysData) != 0) return;
        int page = MgZonePage(state.Cmd);
        uint capacity = _memory.PhysicalMemory.CapacityWords;
        for (int i = 0; i < 1024; i++)
        {
            uint address = (uint)(page + i);
            if (address >= capacity) break;
            WritePhysicalWord(address, new MemoryWord50(ReadTapeWord(record, 8 + i)));
        }
    }

    private void MgWrite(int unit)
    {
        var state = _mgUnits[unit];
        if (state.Tape is null) return;
        var c = _mgControllers[unit >> 3];
        var record = new byte[MgZoneBytes];
        uint sysBase = (uint)MgSysDataAddress(unit >> 3);
        for (int i = 0; i < 8; i++)
            WriteTapeWord(record, i, ReadPhysicalWord(sysBase + (uint)i).RawValue);
        int page = MgZonePage(state.Cmd);
        uint capacity = _memory.PhysicalMemory.CapacityWords;
        for (int i = 0; i < 1024; i++)
        {
            uint address = (uint)(page + i);
            ulong raw = address < capacity ? ReadPhysicalWord(address).RawValue : 0;
            WriteTapeWord(record, 8 + i, raw);
        }
        var status = state.Tape.WriteRecord(record);
        if (status != TapeRecordStatus.Ok) _mgFail |= c.MaskFail;
        NotifyInterrupts();
    }

    private void EsCtl(int unit, uint op)
    {
        var c = _mgControllers[unit >> 3];
        int num = unit & 7;
        var state = _mgUnits[unit];
        c.Selected = num;
        if ((op & MgClearInterrupt) != 0) _interrupts &= ~c.MaskDone;
        if ((op & EsStop) != 0)
        {
            if ((state.EsOp & (EsRewind | EsUnload)) == 0 && (c.Status & (1u << num)) != 0)
            {
                CancelMgPending(unit);
                state.InIo = false;
                state.EsOp = 0;
                c.Status &= ~(1u << num);
            }
            NotifyInterrupts();
            return;
        }
        uint motion = op & EsMotion;
        if (motion == 0)
        {
            NotifyInterrupts();
            return;
        }
        if (!state.Attached || state.Tape is null)
        {
            _mgFail |= c.MaskFail;
            NotifyInterrupts();
            return;
        }
        if ((c.Status & (1u << num)) != 0) return;
        c.EsError = 0;
        c.EsCount = 0;
        _mgFail &= ~c.MaskFail;
        state.EsOp = motion;
        state.InIo = false;
        if ((motion & EsFwd) != 0 && c.Armed && c.Dev == num)
        {
            c.Armed = false;
            state.Cmd = c.Op;
            if ((state.Cmd & MgReadCommand) == 0 && state.ReadOnly)
            {
                _mgFail |= c.MaskFail;
                state.EsOp = 0;
                NotifyInterrupts();
                return;
            }
            state.InIo = true;
        }
        c.Status |= 1u << num;
        ulong delay = (motion & (EsRewind | EsUnload)) != 0 || state.InIo
            ? _mgIoDelayTicks : _mgMoveDelayTicks;
        ScheduleMg(unit, delay, () => MgEvent(unit));
        NotifyInterrupts();
    }

    private void EsEvent(int unit)
    {
        var state = _mgUnits[unit];
        state.Pending = null;
        var c = _mgControllers[unit >> 3];
        int num = unit & 7;
        if (!state.Attached || state.Tape is null)
        {
            state.EsOp = 0;
            state.InIo = false;
            c.Status &= ~(1u << num);
            NotifyInterrupts();
            return;
        }
        if (state.InIo)
        {
            if ((state.Cmd & MgReadCommand) != 0) EsRead(unit);
            else EsWrite(unit);
            state.InIo = false;
            state.EsOp = 0;
            _interrupts |= c.MaskFree;
            ScheduleMg(unit, _mgGapDelayTicks, () => MgEvent(unit));
            NotifyInterrupts();
            return;
        }
        int op = (int)state.EsOp;
        if ((op & (EsRewind | EsUnload)) != 0)
        {
            state.Tape.Rewind();
            state.EsOp = 0;
            c.Status &= ~(1u << num);
            if ((op & EsUnload) != 0) DetachMagneticTape(unit);
            NotifyInterrupts();
            return;
        }
        TapeRecordStatus status = TapeRecordStatus.Ok;
        if ((op & EsFwd) != 0)
            status = state.Tape.SpaceForward();
        else if ((op & EsBack) != 0)
            status = state.Tape.AtBot ? TapeRecordStatus.Bot : state.Tape.SpaceReverse();
        else if ((op & EsGrpFwd) != 0)
        {
            do status = state.Tape.SpaceForward(); while (status == TapeRecordStatus.Ok);
            if (status == TapeRecordStatus.TapeMark) status = TapeRecordStatus.Ok;
        }
        else if ((op & EsGrpBack) != 0)
        {
            do status = state.Tape.AtBot ? TapeRecordStatus.Bot : state.Tape.SpaceReverse();
            while (status == TapeRecordStatus.Ok);
            if (status == TapeRecordStatus.TapeMark) status = TapeRecordStatus.Ok;
        }
        else if ((op & EsWtm) != 0)
            status = state.ReadOnly ? TapeRecordStatus.WriteProtected : state.Tape.WriteTapeMark();
        if (status == TapeRecordStatus.TapeMark) c.EsError |= EsErrTmk;
        else if (status != TapeRecordStatus.Ok && status != TapeRecordStatus.Bot)
        {
            c.EsError |= EsErrCrc;
            _mgFail |= c.MaskFail;
        }
        state.EsOp = 0;
        c.Status &= ~(1u << num);
        _interrupts |= c.MaskDone;
        NotifyInterrupts();
    }

    private int EsMemory(uint command)
    {
        int address = (int)(((command & MgPage) >> 2) | ((command & EsBlock) >> 8));
        if ((command & EsModeEs) != 0 && (command & EsLong) == 0)
            address += (int)((command & EsAbzac) << 8);
        return address;
    }

    private void EsWrite(int unit)
    {
        var state = _mgUnits[unit];
        if (state.Tape is null) return;
        var c = _mgControllers[unit >> 3];
        uint command = state.Cmd;
        int address = EsMemory(command);
        byte[] record;
        if ((command & EsModeEs) != 0)
        {
            int words = (command & EsLong) != 0 ? 0x800 : 0x100; // 04000 / 01000 octal.
            record = new byte[words * 6];
            for (int i = 0; i < words; i++)
            {
                ulong word = ReadPhysicalWord((uint)(address + i)).Data.Value;
                for (int b = 0; b < 6; b++)
                    record[i * 6 + b] = (byte)(word >> (40 - 8 * b));
            }
            c.EsCount = words;
        }
        else
        {
            record = new byte[MgZoneBytes];
            uint sysBase = (uint)MgSysDataAddress(unit >> 3);
            for (int i = 0; i < 8; i++) WriteTapeWord(record, i, ReadPhysicalWord(sysBase + (uint)i).RawValue);
            uint capacity = _memory.PhysicalMemory.CapacityWords;
            for (int i = 0; i < 1024; i++)
            {
                uint source = (uint)(address + i);
                ulong raw = source < capacity ? ReadPhysicalWord(source).RawValue : 0;
                WriteTapeWord(record, 8 + i, raw);
            }
            c.EsCount = 1024;
        }
        var status = state.Tape.WriteRecord(record);
        if (status != TapeRecordStatus.Ok)
        {
            c.EsError |= EsErrCrc;
            _mgFail |= c.MaskFail;
        }
        NotifyInterrupts();
    }

    private void EsRead(int unit)
    {
        var state = _mgUnits[unit];
        if (state.Tape is null) return;
        var c = _mgControllers[unit >> 3];
        uint command = state.Cmd;
        int address = EsMemory(command);
        var status = state.Tape.ReadForward(out byte[]? record);
        if (status == TapeRecordStatus.TapeMark)
        {
            c.EsError |= EsErrTmk;
            return;
        }
        if (record is null)
        {
            c.EsError |= EsErrCrc;
            _mgFail |= c.MaskFail;
            return;
        }
        if ((command & EsModeEs) != 0)
        {
            int words = (command & EsLong) != 0 ? 0x800 : 0x100;
            int got = record.Length / 6;
            if (got > words)
            {
                c.EsError |= EsErrLong;
                got = words;
            }
            uint capacity = _memory.PhysicalMemory.CapacityWords;
            for (int i = 0; i < got; i++)
            {
                ulong word = 0;
                for (int b = 0; b < 6; b++) word = (word << 8) | record[i * 6 + b];
                uint target = (uint)(address + i);
                if (target >= capacity) break;
                WritePhysicalWord(target, MemoryWord50.Form(new(word), true, true));
            }
            c.EsCount = got;
        }
        else
        {
            if (record.Length != EsZoneBytes)
            {
                if (record.Length > EsZoneBytes) c.EsError |= EsErrLong;
                else c.EsError |= EsErrCrc;
                _mgFail |= c.MaskFail;
                return;
            }
            CopySystemData(unit >> 3, record);
            if ((command & MgReadSysData) == 0)
            {
                uint capacity = _memory.PhysicalMemory.CapacityWords;
                for (int i = 0; i < 1024; i++)
                {
                    uint target = (uint)(address + i);
                    if (target >= capacity) break;
                    WritePhysicalWord(target, new MemoryWord50(ReadTapeWord(record, 8 + i)));
                }
            }
            c.EsCount = 1024;
        }
        NotifyInterrupts();
    }

    private int EsStatusRegister()
    {
        var c = _mgControllers[1];
        int num = c.Selected;
        var state = _mgUnits[8 + num];
        if (!c.Es || !state.Attached || state.Tape is null) return 0;
        int status = 0;
        if ((c.Status & (1u << num)) != 0) status |= 0x1; // ES_ST_MOVING
        if (!state.ReadOnly) status |= 0x10; // ES_ST_WRITE
        status |= 0x80; // ES_ST_READY
        if ((state.EsOp & (EsRewind | EsUnload)) != 0) status |= 0x100; // ES_ST_REWIND
        else if (state.Tape.AtBot) status |= 0x20; // ES_ST_BOT
        return status;
    }

    private int EsErrorsRegister() => _mgControllers[1].Es ? _mgControllers[1].EsError : 0;
    private int EsCountRegister() => _mgControllers[1].Es ? _mgControllers[1].EsCount & 0x3FF : 0;

    private sealed class MgController
    {
        public MgController(int controller)
        {
            MaskDone = 1UL << (35 - controller);
            MaskFree = controller == 3 ? 1UL << 25 : 1UL << 26;
            MaskFail = (uint)(controller == 3 ? 2 : 4);
        }

        public uint Op;
        public int Dev;
        public int Memory;
        public int Format;
        public int LastMoving = -1;
        public uint Status = MgOfflineStatus;
        public ulong MaskDone;
        public ulong MaskFree;
        public uint MaskFail;
        public bool Armed;
        public bool Es;
        public int Selected;
        public int EsError { get; set; }
        public int EsCount { get; set; }
    }

    private sealed class MgUnit
    {
        public bool Attached;
        public bool ReadOnly;
        public TapeRecordImage? Tape;
        public uint Cmd;
        public bool InIo;
        public uint EsOp;
        public IoEventToken? Pending;
    }
}
