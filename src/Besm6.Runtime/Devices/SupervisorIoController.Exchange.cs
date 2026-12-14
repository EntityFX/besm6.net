using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using System.Buffers.Binary;
using System.Numerics;

namespace Besm6.Runtime;

public sealed partial class SupervisorIoController
{
    private readonly DiskImage?[] _disks = new DiskImage?[64];
    private readonly DiskImage?[] _drums = new DiskImage?[2];
    private readonly IoEventToken?[] _drumPending = new IoEventToken?[2];
    private readonly IoEventToken?[] _diskReleasePending = new IoEventToken?[2];
    private readonly Channel[] _channels = [new() { Unit = 0 }, new() { Unit = 32 }];
    private uint _diskErrors;
    private uint _drumErrors;
    private readonly Execution.ModelLatencyTracker _latency = new();
    private bool _msDrumsFromDisk;
    private int _msDiskUnit = 3;
    private int _msDiskPreblocks = 4;
    private MemoryWord50[]? _msDrumImage;

    /// <summary>Model MS drums 21/22 from a disk image (canonical boot_dubna TR2 bits 41/40).</summary>
    public void EnableMsDrumsFromDisk(int diskUnit, int diskPreblocks = 4)
    {
        ValidateUnit(diskUnit);
        if (diskPreblocks < 0) throw new ArgumentOutOfRangeException(nameof(diskPreblocks));
        _msDiskUnit = diskUnit;
        _msDiskPreblocks = diskPreblocks;
        _msDrumsFromDisk = true;
    }

    public bool MsDrumsFromDisk => _msDrumsFromDisk;
    public int MsDiskUnit => _msDiskUnit;
    public int MsDiskPreblocks => _msDiskPreblocks;

    public void DisableMsDrumsFromDisk() { _msDrumsFromDisk = false; _msDrumImage = null; }

    /// <summary>Model MS drums 21/22 from another attached drum controller/image.</summary>
    public void EnableMsDrumsFromDrum(int sourceController)
    {
        ValidateDrum(sourceController);
        _msDrumImage = (_drums[sourceController] ?? throw new InvalidOperationException("MS source drum is not attached.")).Words;
        _msDrumsFromDisk = true;
    }

    /// <summary>Modeled latency of completed controller transactions (ticks, not host time).</summary>
    public Execution.ModelLatencyTracker Latency => _latency;

    /// <summary>Attach actual raw 50-bit words. The image is copied, never shared.</summary>
    public void AttachDisk(int unit, ReadOnlySpan<MemoryWord50> words, bool readOnly = true)
    {
        ValidateUnit(unit);
        if (_channels[unit / 32].Pending is not null) throw new InvalidOperationException("Cannot replace a disk during an exchange.");
        if (words.Length == 0 || words.Length % ZoneWords != 0)
            throw new ArgumentException("A disk image consists of zones of eight service words and 1024 data words.", nameof(words));
        _disks[unit] = new(words.ToArray(), readOnly);
    }

    /// <summary>
    /// SIMH images use little-endian 64-bit slots with semantic tags 1 (command)
    /// and 2 (number), not physical parity. Compute real control bits per payload.
    /// Untagged/invalid slots are rejected rather than guessed to be command words.
    /// </summary>
    public void AttachSimhDiskImage(int unit, ReadOnlySpan<byte> bytes, bool readOnly = true,
        bool allowZeroParityClass = false)
    {
        if (bytes.Length == 0 || bytes.Length % (ZoneWords * 8) != 0)
            throw new ArgumentException("Invalid SIMH disk image length.", nameof(bytes));
        var words = new MemoryWord50[bytes.Length / 8];
        for (int i = 0; i < words.Length; i++)
        {
            ulong value = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(i * 8, 8));
            ulong tag = value >> 48;
            if (tag is not (1 or 2) && !(allowZeroParityClass && tag == 0))
                throw new ArgumentException($"Unsupported SIMH parity class at word {i}.", nameof(bytes));
            // SIMH semantic parity classes: only class 1 is an instruction word
            // (IS_INSN); SIMH runs with NOCHECK by default, so class 0/2 words
            // remain readable operands while failing instruction control.
            bool commandClass = tag == 1;
            words[i] = MemoryWord50.Form(new(value), !commandClass, !commandClass);
        }
        AttachDisk(unit, words, readOnly);
    }

    public MemoryWord50[] SnapshotDisk(int unit)
    {
        ValidateUnit(unit);
        return (_disks[unit] ?? throw new InvalidOperationException("Disk is not attached.")).Words.ToArray();
    }

    /// <summary>
    /// Explicit host formatter matching SIMH besm6_disk.c disk_attach(-n), revision
    /// 9e318d16: 1015 zones; two four-word track headers, volume/key mark and numeric
    /// zero data. Control bits are recomputed from the final payload rather than
    /// copying SIMH's semantic parity class. This does not implement guest FORMAT.
    /// </summary>
    public void CreateScratchDisk(int unit, int volume = 2052)
    {
        ValidateUnit(unit);
        if (volume is < 2048 or > 4095) throw new ArgumentOutOfRangeException(nameof(volume));
        var words = new MemoryWord50[FormattedDiskZones * ZoneWords];
        Array.Fill(words, MemoryWord50.Form(Word48.Zero, true, true));
        var key = MemoryWord50.Form(new((0x5F1C7UL << 24) | ((ulong)(uint)volume << 12)), true, true);
        for (int zone = 0; zone < FormattedDiskZones; zone++)
        {
            int offset = zone * ZoneWords;
            words[offset] = MemoryWord50.Form(new((ulong)(uint)(2 * zone) << 36), true, true);
            words[offset + 4] = MemoryWord50.Form(new((ulong)(uint)(2 * zone + 1) << 36), true, true);
            words[offset + 1] = words[offset + 5] = key;
        }
        AttachDisk(unit, words, readOnly: false);
    }

    public void AttachDrum(int controller, ReadOnlySpan<MemoryWord50> words, bool readOnly = false)
    {
        ValidateDrum(controller);
        if (_drumPending[controller] is not null) throw new InvalidOperationException("Cannot replace a drum during an exchange.");
        if (words.Length != 256 * ZoneWords)
            throw new ArgumentException("The selected drum controller addresses 256 zones.", nameof(words));
        _drums[controller] = new(words.ToArray(), readOnly);
        RaiseInterrupts(controller == 0 ? Drum1Free : Drum2Free);
    }

    /// <summary>
    /// Attach a raw SIMH drum image (256 zones, eight service words plus 1024
    /// data words per zone, little-endian 64-bit slots with parity class 1/2).
    /// </summary>
    public void AttachSimhDrumImage(int controller, ReadOnlySpan<byte> bytes, bool readOnly = false,
        bool allowZeroParityClass = false)
    {
        ValidateDrum(controller);
        if (bytes.Length == 0 || bytes.Length != 256 * ZoneWords * 8)
            throw new ArgumentException("A drum image must contain exactly 256 SIMH zones.", nameof(bytes));
        var words = new MemoryWord50[bytes.Length / 8];
        for (int i = 0; i < words.Length; i++)
        {
            ulong value = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(i * 8, 8));
            ulong tag = value >> 48;
            if (tag is not (1 or 2) && !(allowZeroParityClass && tag == 0))
                throw new ArgumentException($"Unsupported SIMH parity class at word {i}.", nameof(bytes));
            // SIMH semantic parity classes: only class 1 is an instruction word
            // (IS_INSN); SIMH runs with NOCHECK by default, so class 0/2 words
            // remain readable operands while failing instruction control.
            bool commandClass = tag == 1;
            words[i] = MemoryWord50.Form(new(value), !commandClass, !commandClass);
        }
        AttachDrum(controller, words, readOnly);
    }

    /// <summary>Explicit host software initialization of a writable, zero-filled drum.</summary>
    public void CreateScratchDrum(int controller)
    {
        var words = new MemoryWord50[256 * ZoneWords];
        Array.Fill(words, MemoryWord50.Form(Word48.Zero, true, true));
        AttachDrum(controller, words);
    }

    public MemoryWord50[] SnapshotDrum(int controller)
    {
        ValidateDrum(controller);
        return (_drums[controller] ?? throw new InvalidOperationException("Drum is not attached.")).Words.ToArray();
    }

    private void SetupDisk(int index, uint command)
    {
        var channel = _channels[index];
        if (channel.Pending is not null) throw new InvalidOperationException("Disk channel already has a pending exchange.");
        uint block = (command & 0x7800000) >> 8;
        uint page = (command & ((command & PageMode) != 0 ? 0x1F000U : 0x1F800U)) >> 2;
        uint address = block | page;
        uint length = (command & PageMode) != 0 ? 1024U : 512U;
        if (address + length > _memory.PhysicalMemory.CapacityWords)
            throw new ArgumentOutOfRangeException(nameof(command), "The selected memory configuration cannot address this DMA range.");
        channel.Command = command;
        channel.Memory = address;
        channel.Format = false; // SIMH disk_io clears the format flag on every KUS word.
        _diskErrors &= ~FailureMask(index);
        _interrupts &= ~ReadyMask(index);
        DiskCommand?.Invoke(index, command);
        NotifyInterrupts();
    }

    private void ControlDisk(int index, uint command)
    {
        var channel = _channels[index];
        if (channel.Pending is not null) throw new InvalidOperationException("Disk channel already has a pending exchange.");
        if ((command & 0x800) != 0)
        {
            BeginTransfer(index, (int)((command >> 1) & 1023), (int)(command & 1));
        }
        else if ((command & 0x400) != 0)
        {
            uint mask = command & 255;
            if (mask == 0)
            {
                // Pinned disk_ctl: an empty KMD unit mask sets dev=-1 and returns
                // without changing ready/error signals. Subsequent access has no
                // attached device; preserve this state without C's invalid array index.
                channel.Unit = -1;
                return;
            }
            // SIMH unit numbering is controller*32 + group*8 + selected bit.
            channel.Unit = index * 32 + channel.Group * 8 + BitOperations.Log2(mask);
            DiskUnitSelected?.Invoke(index, channel.Unit);
            if (SelectedDisk(channel) is null) _diskErrors |= FailureMask(index);
            RaiseInterrupts(ReadyMask(index));
        }
        else if ((command & 0x100) != 0)
        {
            // SIMH BBIT(9) group selection: 0o1400..0o1403 also latches the
            // group and deselects the current unit; any value raises GRP.
            if ((command & 0x3FC) == 0x300)
            {
                channel.Group = (int)(command & 3);
                channel.Unit = -1;
            }
            RaiseInterrupts(ReadyMask(index));
        }
        else if (command == 0x1228)
        {
            // SIMH disk_ctl 0o11050 releases the selected group, deselects the
            // unit, clears GRP and schedules the 20-usec disk_event that re-raises it.
            channel.Group = 0;
            channel.Unit = -1;
            _interrupts &= ~ReadyMask(index);
            if (_diskReleasePending[index] is IoEventToken previous) CancelIo(previous);
            _diskReleasePending[index] = ScheduleIo(IoEventKind.Exchange, CompletionDelayTicks, () =>
            {
                _diskReleasePending[index] = null;
                RaiseInterrupts(ReadyMask(index));
            });
            NotifyInterrupts();
        }
        else
        {
            switch (command & 63)
            {
                case 6:
                    // Selected pinned SIMH disk_ctl case006: compare-codes strobe
                    // has no observable effect. This does not implement a physical comparator.
                    break;
                case 0: case 1: case 2: case 3: case 4: case 35: case 36: case 40:
                    break; // Initialization, positioning and read/write direction strobes; actual transfer on address strobe.
                case 5: channel.Format = true; break; // SIMH case 005: format strobe for the next write.
                case 8: channel.Status = 0; break;
                case 9:
                    channel.Status = channel.Unit < 0 ? ~0u :
                        SelectedDisk(channel) is null ? 0 : GoodStatus & 4095;
                    break;
                case 25:
                    if (channel.Unit < 0) break; // SIMH leaves status unchanged without a selection.
                    channel.Status = SelectedDisk(channel) is { } disk ?
                        (GoodStatus >> 12) | (disk.ReadOnly ? 0x80u : 0u) : 0x200u;
                    break;
                case 7: case 39: ReadTrackHeader(index); break;
                default: throw Unsupported("disk control", command);
            }
        }
    }

    private DiskImage? SelectedDisk(Channel channel) => channel.Unit < 0 ? null : _disks[channel.Unit];

    private void BeginTransfer(int index, int zone, int half)
    {
        var channel = _channels[index];
        var image = SelectedDisk(channel);
        if (image is null || zone >= image.Words.Length / ZoneWords || ((channel.Command & ReadOperation) == 0 && image.ReadOnly))
        {
            _diskErrors |= FailureMask(index);
            NotifyInterrupts();
            return;
        }
        uint command = channel.Command;
        channel.Zone = zone;
        channel.Half = half;
        uint address = channel.Memory;
        bool page = (command & PageMode) != 0;
        bool read = (command & ReadOperation) != 0;
        DiskExchange?.Invoke(index, channel.Unit, zone, half, page, read);
        DiskTransfer?.Invoke(index, zone, address, read);
        bool serviceOnly = (command & SystemDataOnly) != 0;
        int count = page ? 1024 : 512;
        int serviceCount = page ? 8 : 4;
        int serviceOffset = zone * ZoneWords + (page ? 0 : half * 4);
        int dataOffset = zone * ZoneWords + 8 + (page ? 0 : half * 512);
        uint serviceAddress = (uint)(index == 0 ? 24 : 32) + (uint)(page ? 0 : half * 4);
        _interrupts &= ~ReadyMask(index);
        ulong start = _scheduler.Now;
        bool transferDone = false, delayDone = false, finished = false;
        void Finish()
        {
            if (finished) return;
            finished = true;
            channel.Pending = null;
            CompletedTransfers++;
            _latency.Record("disk", _scheduler.Now - start);
            DiskCompleted?.Invoke(index, channel.Unit, address);
            RaiseInterrupts(ReadyMask(index));
        }
        void Abort()
        {
            if (finished) return;
            finished = true;
            channel.Pending = null;
        }
        // SIMH disk_read/disk_write transfer media<->MRAM at the command; only
        // the ready/GRP completion is delayed by sim_activate(20usec). The
        // format strobe (disk_format without debug) performs no media/memory transfer.
        if (!read && channel.Format)
        {
            transferDone = true;
        }
        else
        {
            TransferMedia(read, image.Words, serviceOffset, serviceCount, serviceAddress,
                dataOffset, read && serviceOnly ? 0 : count, address, () =>
                {
                    transferDone = true;
                    if (delayDone) Finish();
                }, Abort);
        }
        if (!finished)
            channel.Pending = ScheduleIo(IoEventKind.Exchange, CompletionDelayTicks, () =>
            {
                delayDone = true;
                if (transferDone) Finish();
            });
        NotifyInterrupts();
    }

    // Track-address comb encoding from pinned besm6_disk.c disk_read_header/collect.
    // This is the selected KMD format, not a claim about every BESM disk controller.
    private void ReadTrackHeader(int index)
    {
        var channel = _channels[index];
        if (SelectedDisk(channel) is null)
        {
            _diskErrors |= FailureMask(index);
            NotifyInterrupts();
            return;
        }
        int absoluteHead = channel.Zone * 2 + channel.Half;
        uint addressCode = (uint)((absoluteHead / 10 << 20) | (absoluteHead % 10 << 16));
        if (channel.Zone >= 1000) addressCode |= 1U << 29;
        uint a = addressCode >> 12, b = addressCode >> 24;
        while (b != 0) { uint carry = a & b; a ^= b; b = carry >> 1; }
        addressCode |= ~a & 4095;
        ulong[] header = [0xF04000000000UL | (ulong)addressCode << 8, 0x7E0,
            0x100000003FFFUL | (ulong)addressCode << 14, Word48.Mask48];
        var words = new MemoryWord50[4];
        for (int i = 0; i < 4; i++)
        {
            ulong comb = 0;
            for (int column = 0; column < 5; column++)
                for (int row = 0; row < 9; row++)
                    comb |= ((header[i] >> (column * 9 + row)) & 1) << (column + row * 5);
            words[i] = MemoryWord50.Form(new(comb), true, true);
        }
        uint serviceAddress = (uint)(index == 0 ? 24 : 32) + (uint)(channel.Half * 4);
        _diskErrors &= ~FailureMask(index);
        _interrupts &= ~ReadyMask(index);
        ulong headerStart = _scheduler.Now;
        bool transferDone = false, delayDone = false, finished = false;
        void Finish()
        {
            if (finished) return;
            finished = true;
            channel.Pending = null;
            CompletedHeaderReads++;
            _latency.Record("disk-header", _scheduler.Now - headerStart);
            RaiseInterrupts(ReadyMask(index));
        }
        void Abort()
        {
            if (finished) return;
            finished = true;
            channel.Pending = null;
        }
        TransferMedia(true, words, 0, 4, serviceAddress, 0, 0, 0, () =>
        {
            transferDone = true;
            if (delayDone) Finish();
        }, Abort);
        if (!finished)
            channel.Pending = ScheduleIo(IoEventKind.Exchange, CompletionDelayTicks, () =>
            {
                delayDone = true;
                if (transferDone) Finish();
            });
        NotifyInterrupts();
    }

    private void TransferDrum(int controller, uint command)
    {
        if (_drumPending[controller] is not null) throw new InvalidOperationException("Drum channel already has a pending exchange.");
        if ((command & 0x400000) != 0 || ((command & ReadOperation) == 0 && (command & 0x200000) != 0))
            throw Unsupported("drum overlay or malformed-parity write", command); // Also unimplemented in pinned SIMH.
        DrumCommand?.Invoke(controller, command);
        bool page = (command & PageMode) != 0;
        bool read = (command & ReadOperation) != 0;
        bool serviceOnly = (command & SystemDataOnly) != 0;
        uint address = (command & (page ? 0x1F000U : 0x1FC00U)) >> 2 | (command & 0x7800000) >> 8;
        uint count = page ? 1024U : 256U;
        if (address + count > _memory.PhysicalMemory.CapacityWords)
            throw new ArgumentOutOfRangeException(nameof(command), "The selected memory configuration cannot address this DMA range.");
        int zone = (int)((command & 0x3FC) >> 2);
        int sector = page ? 0 : (int)(command & 3);
        int serviceCount = page ? 8 : 2;
        MemoryWord50[]? image;
        int serviceOffset, dataOffset;
        DiskImage? disk = null;
        if (_msDrumImage is not null && controller == 0 && zone <= 0x7F)
        {
            // The -25 boot models MS drums 21/22 on drum 0 itself (dubdrum1);
            // the DD's TESTTRAK writes and reads those zones before use.
            image = _msDrumImage;
            serviceOffset = zone * ZoneWords + sector * 2;
            dataOffset = zone * ZoneWords + 8 + sector * 256;
        }
        else if (_msDrumsFromDisk && controller == 0 && zone <= 0x7F)
        {
            disk = _disks[_msDiskUnit];
            if (disk is null)
            {
                _drumErrors |= controller == 0 ? 64U : 32U;
                NotifyInterrupts();
                return;
            }
            image = disk.Words;
            // 9/MONSYS MS layout: drum 21/22 accesses carry the relative
            // 9/MONSYS zone; serve it directly from disk9 zone Z.
            int diskZone = _msDiskPreblocks + zone;
            serviceOffset = diskZone * ZoneWords + sector * 2;
            dataOffset = diskZone * ZoneWords + 8 + sector * 256;
        }
        else
        {
            image = _drums[controller]?.Words;
            serviceOffset = zone * ZoneWords + sector * 2;
            dataOffset = zone * ZoneWords + 8 + sector * 256;
        }
        uint serviceAddress = (uint)(controller == 0 ? 8 : 16) + (uint)(sector * 2);
        uint failure = controller == 0 ? 64U : 32U;
        DrumTransfer?.Invoke(controller, zone, address, read);
        var source = _drums[controller];
        if (image is null || source is null && disk is null || (!read && (disk?.ReadOnly ?? source!.ReadOnly)))
        {
            _drumErrors |= failure;
            NotifyInterrupts();
            return;
        }
        ulong ready = controller == 0 ? Drum1Free : Drum2Free;
        _drumErrors &= ~failure;
        _interrupts &= ~ready;
        ulong start = _scheduler.Now;
        bool transferDone = false, delayDone = false, finished = false;
        void Finish()
        {
            if (finished) return;
            finished = true;
            _drumPending[controller] = null;
            CompletedDrumTransfers++;
            _latency.Record(controller == 0 ? "drum1" : "drum2", _scheduler.Now - start);
            DrumCompleted?.Invoke(controller, zone, address);
            RaiseInterrupts(ready);
        }
        void Abort()
        {
            if (finished) return;
            finished = true;
            _drumPending[controller] = null;
        }
        TransferMedia(read, image, serviceOffset, serviceCount, serviceAddress,
            dataOffset, read && serviceOnly ? 0 : checked((int)count), address, () =>
            {
                transferDone = true;
                if (delayDone) Finish();
            }, Abort);
        if (!finished)
            _drumPending[controller] = ScheduleIo(IoEventKind.Exchange, CompletionDelayTicks, () =>
            {
                delayDone = true;
                if (transferDone) Finish();
            });
        NotifyInterrupts();
    }
    private static void ValidateUnit(int unit)
    {
        if (unit is < 0 or > 63) throw new ArgumentOutOfRangeException(nameof(unit));
    }
    private sealed record DiskImage(MemoryWord50[] Words, bool ReadOnly);
    private sealed class Channel
    {
        public uint Command;
        public uint Memory;
        public int Unit;
        public int Group;
        public bool Format;
        public int Zone;
        public int Half;
        public uint Status;
        public IoEventToken? Pending;
    }
}
