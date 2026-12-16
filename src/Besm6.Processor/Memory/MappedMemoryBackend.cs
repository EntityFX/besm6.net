using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;

namespace Besm6.Processor.Memory;

/// <summary>
/// Untimed mathematical-address memory, with host-controlled mode bits and RP/RZ.
/// Shares ordinary instruction handlers; the supervisor profile attaches admission
/// callbacks. In-flight memory requests and prefetch timing remain a later stage.
/// </summary>
public sealed partial class MappedMemoryBackend : IInstructionMemory, ICommandMemory
{
    private readonly AddressBuffer _operands = new(8);
    private readonly AddressBuffer _instructions = new(4);
    private readonly MemoryWord50[] _panel = new MemoryWord50[8];
    private int _panelStores;
    private bool _reserveOperandSlot;

    /// <summary>Serial settled boundary of TO-2 §4.19; the oldest write is published
    /// when the last free BRZ is filled. Untimed host Mapped retains its eight slots.</summary>
    internal void EnableSupervisorWritePublication()
    {
        if (_operands.Count == 8)
            throw new InvalidOperationException("Publish pending writes before attaching the supervisor CPU.");
        // reference model is a persistent eight-entry BRZ write cache with a
        // pseudo-LRU (TABST/OLDEST). The supervisor/native path uses it; the
        // untimed mathematical host policy keeps its documented pending-write
        // list (see HostedMappedPolicyRetainsEightPendingAndNeedsNinePanelStores).
        _operands.Persistent = true;
        _reserveOperandSlot = true;
    }

    public PhysicalMemory PhysicalMemory { get; }
    public PageAssignment Assignment { get; }
    public IHostMemory HostMemory { get; }
    public int Size => (int)PhysicalMemory.CapacityWords;
    // Software bootstrap defaults, not hardware cold-reset semantics or CPU M17.
    public bool Supervisor { get; set; } = true;
    public bool AssignmentBlocked { get; set; } = true;
    public bool ProtectionBlocked { get; set; } = true;
    public bool InvertLeftStoreControl { get; set; }
    public bool InvertRightStoreControl { get; set; }
    public MemoryFault? LastFault { get; private set; }
    public int PendingWriteCount => _operands.PendingWriteCount;

    public MappedMemoryBackend() : this(MemoryConfiguration.Classical32K) { }

    public MappedMemoryBackend(MemoryConfiguration configuration)
    {
        PhysicalMemory = new PhysicalMemory(configuration);
        Assignment = new PageAssignment(configuration);
        for (uint address = 0; address < PhysicalMemory.CapacityWords; address++)
            PhysicalMemory.Store(address, Word48.Zero, true, true);
        for (int i = 1; i < 8; i++) _panel[i] = MemoryWord50.Form(Word48.Zero, false, false);
        HostMemory = new HostView(this);
    }

    public AddressedMemoryBufferEntry[] GetOperandSnapshot() => _operands.Snapshot();
    public AddressedMemoryBufferEntry[] GetInstructionSnapshot() => _instructions.Snapshot();
    /// <summary>Physical BRZ storage, independent of its current recency/tag validity.</summary>
    public MemoryWord50 ReadOperandBufferRegister(int register) => _operands.ReadRegister(register);
    /// <summary>Physical BRS storage; observation does not fetch a word or change recency.</summary>
    public MemoryWord50 ReadInstructionBufferRegister(int register) => _instructions.ReadRegister(register);
    public void WriteOperandBufferRegister(int register, Word48 value) => _operands.WriteRegister(register,
        MemoryWord50.Form(value, InvertLeftStoreControl, InvertRightStoreControl));
    public int FindOperandBufferRegister(MemoryRequestAddress request) => _operands.FindRegister(request);
    internal Action<MemoryRequestAddress, bool>? OperandAccessAdmitted { get; set; }
    internal Action<MemoryRequestAddress, bool>? InstructionAccessAdmitted { get; set; }
    /// <summary>
    /// Explicit host bridge for the two operand-memory controls. Other M17 flags,
    /// supervisor mode and store parity are independent; no guest instruction runs.
    /// </summary>
    public void ApplyControlStatus(ControlUnitStatus status)
    {
        AssignmentBlocked = status.AssignmentBlocked;
        ProtectionBlocked = status.ProtectionBlocked;
    }

    public void ClearInstructionBuffer() { InvalidateHardwareRequests(false); _instructions.Clear(); }
    public void ClearFault() => LastFault = null;

    /// <summary>
    /// Host cold-reset helper: clears RP/RZ and the two operand/instruction
    /// buffers while preserving MRAM contents and attached devices. The guest
    /// sets RP/RZ itself through 002; this is the documented reset state
    /// (supervisor, БлП/БлЗ set, all mathematical pages assigned to physical 0).
    /// </summary>
    public void ResetAssignmentAndProtection()
    {
        InvalidateHardwareRequests(true);
        FlushOperands();
        for (uint page = 0; page < PageAssignment.PageCount; page++)
            Assignment.SetPhysicalPage(page, 0);
        Assignment.OperandProtectionMask = 0;
        ClearInstructionBuffer();
        Supervisor = true;
        AssignmentBlocked = true;
        ProtectionBlocked = true;
        InvertLeftStoreControl = false;
        InvertRightStoreControl = false;
        _operands.Clear();
        _panelStores = 0;
    }

    public MemoryWord50 GetPanel(uint address) { ValidatePanel(address); return _panel[address]; }
    public void SetPanel(uint address, MemoryWord50 word)
    {
        ValidatePanel(address);
        _panel[address] = word;
        // A host/panel write changes the physical fetch source (ТР1..7 and the
        // hardwired program 9 ROM). Stale BRS entries must not hide it.
        ClearInstructionBuffer();
    }

    public Word48 Read(uint address)
    {
        var request = new MemoryRequestAddress(address, AssignmentBlocked);
        var resolved = AdmitOperand(request, false);
        if (resolved.Kind == MemoryAddressKind.ZeroOperand) return Word48.Zero;
        OperandAccessAdmitted?.Invoke(request, false);
        if (resolved.Kind == MemoryAddressKind.PanelRegister)
            return CheckOperand(request, _panel[address], address, MemoryFaultSource.Panel);
        int index = _operands.Find(request);
        MemoryWord50 word = index < 0 ? PhysicalMemory.ReadRaw(resolved.Address) : _operands.Touch(index).Word;
        return CheckOperand(request, word, resolved.Address,
            index < 0 ? MemoryFaultSource.PhysicalMemory : MemoryFaultSource.OperandBuffer);
    }

    public void Write(uint address, Word48 word)
    {
        var request = new MemoryRequestAddress(address, AssignmentBlocked);
        var resolved = AdmitOperand(request, true);
        if (resolved.Kind == MemoryAddressKind.ZeroOperand) return;
        OperandAccessAdmitted?.Invoke(request, true);
        var entry = new AddressedMemoryBufferEntry(request,
            MemoryWord50.Form(word, InvertLeftStoreControl, InvertRightStoreControl));
        if (resolved.Kind == MemoryAddressKind.PanelRegister)
        {
            if (_operands.Persistent)
            {
                // reference mmu_store (CACHE_ENB) with mmu_is_switch: a switch-register
                // store always occupies OLDEST (no BAZ match), becomes newest, then
                // the next oldest dirty BRZ is published. This evicts older cached
                // addresses (DISPAK clears disk service words then relies on DMA
                // bypassing BRZ; panel stores flush those stale entries).
                _operands.StoreSwitch(entry, PublishOperandEntry);
                return;
            }
            // Untimed publication sequence: first store starts the sequence, next
            // eight publish BRZ oldest first. No guest write changes a panel register.
            if (_panelStores > 0) FlushOldest();
            _panelStores = Math.Min(_panelStores + 1, 8);
            return;
        }
        _panelStores = 0;
        if (_operands.Persistent)
        {
            // reference mmu_store (CACHE_ENB): the address matches a BAZ or takes the
            // pseudo-LRU OLDEST slot; the new OLDEST is then written back and the
            // BRZ/BAZ identity retained (ТО-2 2.12).
            _operands.Store(entry, PublishOperandEntry);
            return;
        }
        int index = _operands.Find(request);
        if (index < 0 && _operands.IsFull) FlushOldest();
        _operands.Put(entry, index);
        if (_reserveOperandSlot && _operands.IsFull) FlushOldest();
    }

    /// <summary>
    /// reference mmu_prefetch(addr, 0): fill BRS with the word ahead without updating
    /// recency on a hit and without protection/fault checks. The supervisor path
    /// passes a physical-tagged request so instruction fetch ignores RP mapping.
    /// </summary>
    public void PrefetchInstruction(uint address)
    {
        if (address == 0) return;
        var request = new MemoryRequestAddress(address, Supervisor);
        ResolvedMemoryAddress resolved;
        try { resolved = Assignment.ResolveInstruction(address, Supervisor, false); }
        catch (MemoryProtectionException) { return; }
        if (_instructions.Find(request) >= 0) return;
        var word = resolved.Kind == MemoryAddressKind.PanelRegister
            ? _panel[address] : PhysicalMemory.ReadRaw(resolved.Address);
        _instructions.Put(new AddressedMemoryBufferEntry(request, word, resolved.Address), -1);
    }

    public Word48 FetchInstruction(uint address, bool rightHalf)
    {
        var request = new MemoryRequestAddress(address, Supervisor);
        MemoryAccessKind access = rightHalf ? MemoryAccessKind.InstructionRight : MemoryAccessKind.InstructionLeft;
        ResolvedMemoryAddress resolved;
        try { resolved = Assignment.ResolveInstruction(address, Supervisor, rightHalf); }
        catch (MemoryProtectionException) { LastFault = new(request, access, MemoryFaultSource.Protection, null); throw; }
        InstructionAccessAdmitted?.Invoke(request, rightHalf);
        int index = _instructions.Find(request);
        AddressedMemoryBufferEntry entry;
        MemoryFaultSource source;
        if (index < 0)
        {
            var word = resolved.Kind == MemoryAddressKind.PanelRegister ? _panel[address] : PhysicalMemory.ReadRaw(resolved.Address);
            entry = new(request, word, resolved.Address);
            _instructions.Put(entry, -1);
            source = resolved.Kind == MemoryAddressKind.PanelRegister ? MemoryFaultSource.Panel : MemoryFaultSource.PhysicalMemory;
        }
        else { entry = _instructions.Touch(index); source = MemoryFaultSource.InstructionBuffer; }
        if (!entry.Word.HasValidInstructionControl(rightHalf))
        {
            LastFault = new(request, access, source, entry.FetchAddress);
            throw new MemoryControlException(entry.FetchAddress!.Value, access);
        }
        return entry.Word.Data;
    }

    /// <summary>Side-effect-free peek at the command source for JIT decode/fingerprinting.</summary>
    internal Word48 PeekInstructionWord(uint address, bool rightHalf)
    {
        var request = new MemoryRequestAddress(address, Supervisor);
        ResolvedMemoryAddress resolved;
        try { resolved = Assignment.ResolveInstruction(address, Supervisor, rightHalf); }
        catch (MemoryProtectionException) { return Word48.Zero; }
        int index = _instructions.Find(request);
        MemoryWord50 word;
        if (index >= 0) word = _instructions.At(index).Word;
        else word = resolved.Kind == MemoryAddressKind.PanelRegister ? _panel[address] : PhysicalMemory.ReadRaw(resolved.Address);
        return word.Data;
    }

    /// <summary>Publish and release BRZ using current RP; does not invalidate BRS.</summary>
    public void FlushOperands()
    {
        if (_operands.Persistent)
        {
            // reference mmu_sync: publish every retained BRZ under the current RP,
            // then clear their BAZ so no clean BRZ survives a host/remap change.
            if (HardwareRequestsInvalidated is not null) InvalidateHardwareRequests(true);
            _operands.FlushAll(PublishOperandEntry);
            return;
        }
        while (_operands.Count != 0) FlushOldest();
    }

    /// <summary>Host serialization: validate, publish under old RP, then change assignment.</summary>
    public void SetPhysicalPage(uint mathematicalPage, uint physicalPage)
    {
        if (mathematicalPage >= PageAssignment.PageCount) throw new ArgumentOutOfRangeException(nameof(mathematicalPage));
        if (physicalPage >= Assignment.PhysicalPageCount) throw new ArgumentOutOfRangeException(nameof(physicalPage));
        InvalidateHardwareRequests(true);
        FlushOperands();
        Assignment.SetPhysicalPage(mathematicalPage, physicalPage);
    }

    public void ImportAssignmentGroup(uint group, Word48 accumulator)
    {
        Assignment.ValidateImportAssignmentGroup(group, accumulator);
        InvalidateHardwareRequests(true);
        FlushOperands();
        Assignment.ImportAssignmentGroup(group, accumulator);
    }

    /// <summary>
    /// Hosted Dubna CTX contract: command control, actual MRAM publication and coherent
    /// next fetch. Not an implementation of the historical supervisor subroutine.
    /// </summary>
    public void StoreCommand(uint address, Word48 word)
    {
        var request = new MemoryRequestAddress(address, AssignmentBlocked);
        var resolved = AdmitOperand(request, true);
        if (resolved.Kind == MemoryAddressKind.ZeroOperand) return;
        if (resolved.Kind == MemoryAddressKind.PanelRegister) { Write(address, word); return; }
        // Older aliased pending values must be published before the final command.
        FlushOperands();
        ReplacePhysicalFromHost(resolved.Address, MemoryWord50.Form(word, false, false));
    }

    private ResolvedMemoryAddress AdmitOperand(MemoryRequestAddress request, bool write)
    {
        try { return Assignment.ResolveOperand(request.Address, write, request.IsPhysical, ProtectionBlocked, Supervisor); }
        catch (MemoryProtectionException)
        {
            LastFault = new(request, write ? MemoryAccessKind.OperandWrite : MemoryAccessKind.OperandRead,
                MemoryFaultSource.Protection, null);
            throw;
        }
    }

    private Word48 CheckOperand(MemoryRequestAddress request, MemoryWord50 word, uint physical, MemoryFaultSource source)
    {
        if (!word.HasValidOperandControl)
        {
            LastFault = new(request, MemoryAccessKind.OperandRead, source, physical);
            throw new MemoryControlException(physical, MemoryAccessKind.OperandRead);
        }
        return word.Data;
    }

    private void FlushOldest()
    {
        if (_operands.Persistent)
        {
            // Panel publication drains the least recent pending BRZ without
            // discarding its retained address (used by the stopped-machine dialog).
            if (HardwareRequestsInvalidated is not null) InvalidateHardwareRequests(true);
            _operands.PublishOldestDirty(PublishOperandEntry);
            return;
        }
        if (_operands.Count == 0) return;
        // A synchronous host/legacy flush is a barrier against an older delayed write.
        if (HardwareRequestsInvalidated is not null) InvalidateHardwareRequests(true);
        var entry = _operands.At(_operands.Count - 1);
        PhysicalMemory.WriteRaw(Assignment.TranslateRequest(entry.Request), entry.Word);
        _operands.RemoveAt(_operands.Count - 1);
    }

    // reference mmu_physaddr(BAZ[idx]): the retained virtual tag is re-translated at
    // publication time, not frozen to the store-time page.
    private void PublishOperandEntry(AddressedMemoryBufferEntry entry)
    {
        uint address = Assignment.TranslateRequest(entry.Request);
        // reference mmu_flush: physical panel addresses < 010 are not MRAM writes.
        if (address >= 8) PhysicalMemory.WriteRaw(address, entry.Word);
    }

    private Word48 PeekPhysical(uint address)
    {
        // Observe the last value in publication order; guest lookup remains by tag.
        for (int i = 0; i < _operands.Count; i++)
        {
            var entry = _operands.At(i);
            if (Assignment.TranslateRequest(entry.Request) == address) return entry.Word.Data;
        }
        return PhysicalMemory.ReadRaw(address).Data;
    }

    private void ReplacePhysicalFromHost(uint address, MemoryWord50 word)
    {
        _ = PhysicalMemory.ReadRaw(address); // Validate before cancelling any admitted transfer.
        InvalidateHardwareRequests(true);
        PhysicalMemory.WriteRaw(address, word);
        for (int i = _operands.Count - 1; i >= 0; i--)
            if (Assignment.TranslateRequest(_operands.At(i).Request) == address) _operands.RemoveAt(i);
        for (int i = _instructions.Count - 1; i >= 0; i--)
            if (_instructions.At(i).FetchAddress == address) _instructions.RemoveAt(i);
    }

    private static void ValidatePanel(uint address)
    {
        if (address is < 1 or > 7) throw new ArgumentOutOfRangeException(nameof(address));
    }

    // Separate physical loader/debugger view: no protection, control checks or recency.
    private sealed class HostView(MappedMemoryBackend backend) : IHostMemory
    {
        public int Size => backend.Size;
        public Word48 Read(uint address)
        {
            if (address >= backend.PhysicalMemory.CapacityWords) throw new ArgumentOutOfRangeException(nameof(address));
            return backend.PeekPhysical(address);
        }
        public void Write(uint address, Word48 word) => backend.ReplacePhysicalFromHost(address, MemoryWord50.Form(word, false, false));
    }

    /// <summary>
    /// Operand BRZ / instruction BRS registers. In persistent mode the operand
    /// buffer is the reference model eight-entry write cache: TABST/OLDEST
    /// pseudo-LRU selection, store-time BAZ retained across publication, and
    /// no register is released when the oldest is written back (ТО-2 2.12).
    /// </summary>
    private sealed class AddressBuffer(int capacity)
    {
        // betsm6_mmu.c win_mask[8] / lose_mask[8]: bit (N,M) means N wins over M.
        private static readonly uint[] WinMask =
        {
            0x7F, 0x3F << 7, 0x1F << 13, 0x0F << 18,
            0x07 << 22, 0x03 << 25, 0x01 << 27, 0
        };
        private static readonly uint[] LoseMask =
        {
            0,
            1 << 0,
            1 << 1 | 1 << 7,
            1 << 2 | 1 << 8 | 1 << 13,
            1 << 3 | 1 << 9 | 1 << 14 | 1 << 18,
            1 << 4 | 1 << 10 | 1 << 15 | 1 << 19 | 1 << 22,
            1 << 5 | 1 << 11 | 1 << 16 | 1 << 20 | 1 << 23 | 1 << 25,
            1 << 6 | 1 << 12 | 1 << 17 | 1 << 21 | 1 << 24 | 1 << 26 | 1 << 27
        };

        private readonly AddressedMemoryBufferEntry[] _entries = new AddressedMemoryBufferEntry[capacity];
        private readonly int[] _slots = new int[capacity];
        private readonly MemoryWord50[] _registers = new MemoryWord50[capacity];
        private readonly ulong[] _versions = new ulong[capacity];
        private readonly bool[] _valid = new bool[capacity];   // BAZ != 0
        private readonly bool[] _dirty = new bool[capacity];   // not yet published
        private uint _tabst;
        private int _oldest;

        /// <summary>Persistent reference BRZ write cache (operands under the supervisor profile).</summary>
        public bool Persistent { get; set; }
        public int Count { get; private set; }
        public bool IsFull => Count == capacity;
        public AddressedMemoryBufferEntry At(int index) => _entries[index];

        internal void CaptureHardwareState(HardwareBufferSnapshot.BufferState target)
        {
            if (target.Entries is null || target.Entries.Length != _entries.Length)
            {
                target.Entries = new AddressedMemoryBufferEntry[_entries.Length];
                target.Slots = new int[_slots.Length];
                target.Registers = new MemoryWord50[_registers.Length];
                target.Versions = new ulong[_versions.Length];
                target.Valid = new bool[_valid.Length];
                target.Dirty = new bool[_dirty.Length];
            }
            target.Count = Count;
            CopyFixed(_entries, target.Entries);
            CopyFixed(_slots, target.Slots);
            CopyFixed(_registers, target.Registers);
            CopyFixed(_versions, target.Versions);
            CopyFixed(_valid, target.Valid);
            CopyFixed(_dirty, target.Dirty);
            target.Tabst = _tabst;
            target.Oldest = _oldest;
        }

        internal void RestoreHardwareState(HardwareBufferSnapshot.BufferState state)
        {
            Count = state.Count;
            CopyFixed(state.Entries, _entries);
            CopyFixed(state.Slots, _slots);
            CopyFixed(state.Registers, _registers);
            CopyFixed(state.Versions, _versions);
            CopyFixed(state.Valid, _valid);
            CopyFixed(state.Dirty, _dirty);
            _tabst = state.Tabst;
            _oldest = state.Oldest;
        }

        private static void CopyFixed<T>(T[] source, T[] target)
        {
            source.AsSpan().CopyTo(target);
        }

        private static void CopyFixed(bool[] source, bool[] target)
        {
            for (int i = 0; i < source.Length; i++) target[i] = source[i];
        }

        private void ShiftRight(int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                _entries[i + 1] = _entries[i];
                _slots[i + 1] = _slots[i];
            }
        }

        private void ShiftLeft(int index, int last)
        {
            for (int i = index; i < last; i++)
            {
                _entries[i] = _entries[i + 1];
                _slots[i] = _slots[i + 1];
            }
        }

        public int PendingWriteCount
        {
            get
            {
                if (!Persistent) return Count;
                int pending = 0;
                for (int slot = 0; slot < capacity; slot++)
                    if (_valid[slot] && _dirty[slot]) pending++;
                return pending;
            }
        }

        public int Find(MemoryRequestAddress request)
        {
            for (int i = 0; i < Count; i++) if (_entries[i].Request == request) return i;
            return -1;
        }
        private int FindSlot(MemoryRequestAddress request)
        {
            for (int i = 0; i < Count; i++) if (_entries[i].Request == request) return _slots[i];
            return -1;
        }
        private int IndexOfSlot(int slot)
        {
            for (int i = 0; i < Count; i++) if (_slots[i] == slot) return i;
            return -1;
        }
        private AddressedMemoryBufferEntry EntryOfSlot(int slot)
        {
            int index = IndexOfSlot(slot);
            return index < 0 ? default : _entries[index];
        }

        public AddressedMemoryBufferEntry Touch(int index)
        {
            var entry = _entries[index];
            if (Persistent)
            {
                // reference MMU load path: seniority is updated only when the hit
                // does not touch the current OLDEST (ТО-2).
                int slot = _slots[index];
                if (slot != _oldest) SetWins(slot);
            }
            Put(entry, index, false);
            return entry;
        }

        public void Put(AddressedMemoryBufferEntry entry, int index, bool changed = true)
        {
            int slot = index < 0 ? FreeSlot() : _slots[index];
            int shifted = index < 0 ? Math.Min(Count, capacity - 1) : index;
            ShiftRight(shifted);
            _entries[0] = entry;
            _slots[0] = slot;
            _registers[slot] = entry.Word;
            _valid[slot] = true;
            if (changed)
            {
                _versions[slot] = unchecked(_versions[slot] + 1);
                _dirty[slot] = true;
            }
            if (index < 0 && !IsFull) Count++;
        }

        public void RemoveAt(int index)
        {
            int slot = _slots[index];
            int last = Count - 1;
            ShiftLeft(index, last);
            _entries[--Count] = default;
            _valid[slot] = false;
            _dirty[slot] = false;
            if (Persistent) UpdateOldest();
        }

        public void Clear()
        {
            Array.Clear(_entries);
            Count = 0;
            Array.Clear(_valid);
            Array.Clear(_dirty);
            _tabst = 0;
            _oldest = 0;
        }

        public AddressedMemoryBufferEntry[] Snapshot() => _entries.AsSpan(0, Count).ToArray();
        private int FreeSlot()
        {
            for (int slot = 0; slot < capacity; slot++)
            {
                bool used = false;
                for (int i = 0; i < Count; i++) if (_slots[i] == slot) { used = true; break; }
                if (!used) return slot;
            }
            return _slots[Count - 1];
        }
        public int SlotAt(int index) => _slots[index];
        public ulong VersionAt(int slot) => _versions[slot];
        public int FindIndexBySlot(int slot) => IndexOfSlot(slot);
        public void MarkSlotClean(int slot) => _dirty[slot] = false;
        public int FindRegister(MemoryRequestAddress request)
        {
            int index = Find(request);
            return index < 0 ? -1 : _slots[index];
        }
        public MemoryWord50 ReadRegister(int register)
        {
            if ((uint)register >= capacity) throw new ArgumentOutOfRangeException(nameof(register));
            return _registers[register];
        }
        public void WriteRegister(int register, MemoryWord50 word)
        {
            if ((uint)register >= capacity) throw new ArgumentOutOfRangeException(nameof(register));
            _registers[register] = word;
            _versions[register] = unchecked(_versions[register] + 1);
            if (_valid[register]) _dirty[register] = true;
            for (int i = 0; i < Count; i++)
                if (_slots[i] == register) _entries[i] = _entries[i] with { Word = word };
        }

        // --- reference model pseudo-LRU -------------------------------------
        private bool LosesToAll(int slot) =>
            (_tabst & WinMask[slot]) == 0 && (_tabst & LoseMask[slot]) == LoseMask[slot];
        private void SetWins(int slot) => _tabst = (_tabst & ~LoseMask[slot]) | WinMask[slot];
        private void UpdateOldest()
        {
            for (int slot = 0; slot < capacity; slot++)
                if (LosesToAll(slot)) { _oldest = slot; return; }
        }

        /// <summary>reference mmu_store + mmu_is_switch: panel writes always occupy
        /// OLDEST (no BAZ match), become newest, then publish the new OLDEST.</summary>
        public void StoreSwitch(AddressedMemoryBufferEntry entry, Action<AddressedMemoryBufferEntry> publish)
        {
            int slot = _oldest;
            if (_valid[slot])
            {
                if (_dirty[slot]) publish(EntryOfSlot(slot));
                RemoveSlot(slot);
            }
            InsertFront(slot, entry);
            // Switch/panel registers never live in MRAM; the slot only records
            // the reference mmu_store pseudo-LRU position, so it needs no publication.
            _dirty[slot] = false;
            SetWins(slot);
            UpdateOldest();
            FlushSlot(_oldest, publish);
        }

        /// <summary>
        /// reference mmu_store persistent-cache slot/LRU update for the timed hardware
        /// memory path. Leaves the new OLDEST dirty; the caller publishes it over
        /// the MRAM port and completes publication before the store retires.
        /// </summary>
        public bool StoreHardware(AddressedMemoryBufferEntry entry, bool isSwitch, out int publicationSlot)
        {
            publicationSlot = -1;
            int slot;
            if (isSwitch)
            {
                slot = _oldest;
                if (_valid[slot]) RemoveSlot(slot);
                InsertFront(slot, entry);
                _dirty[slot] = false;
                SetWins(slot);
                UpdateOldest();
                publicationSlot = _oldest;
                return _valid[publicationSlot];
            }
            slot = FindSlot(entry.Request);
            if (slot >= 0)
            {
                Put(entry, Find(entry.Request), true);
                SetWins(slot);
                if (slot != _oldest) return false;
                UpdateOldest();
                publicationSlot = _oldest;
                return _valid[publicationSlot];
            }
            slot = _oldest;
            if (_valid[slot]) RemoveSlot(slot);
            InsertFront(slot, entry);
            SetWins(slot);
            if (slot != _oldest) return false;
            UpdateOldest();
            publicationSlot = _oldest;
            return _valid[publicationSlot];
        }

        /// <summary>reference mmu_store: place the word, then publish the new OLDEST.</summary>
        public void Store(AddressedMemoryBufferEntry entry, Action<AddressedMemoryBufferEntry> publish)
        {
            int slot = FindSlot(entry.Request);
            if (slot >= 0)
            {
                Put(entry, Find(entry.Request), true);
                SetWins(slot);
                if (slot == _oldest) { UpdateOldest(); FlushSlot(_oldest, publish); }
                return;
            }

            slot = _oldest;
            if (_valid[slot])
            {
                // A rewritten BRZ keeps its address (ТО-2 2.12, г). The slot was
                // already published when it became OLDEST; publish defensively if
                // a prior legacy barrier left it dirty, then reuse it.
                if (_dirty[slot]) publish(EntryOfSlot(slot));
                RemoveSlot(slot);
            }
            InsertFront(slot, entry);
            SetWins(slot);
            if (slot == _oldest) { UpdateOldest(); FlushSlot(_oldest, publish); }
        }

        private void InsertFront(int slot, AddressedMemoryBufferEntry entry)
        {
            int shifted = Math.Min(Count, capacity - 1);
            ShiftRight(shifted);
            _entries[0] = entry;
            _slots[0] = slot;
            _registers[slot] = entry.Word;
            _valid[slot] = true;
            _dirty[slot] = true;
            _versions[slot] = unchecked(_versions[slot] + 1);
            if (Count < capacity) Count++;
        }

        private void RemoveSlot(int slot)
        {
            int index = IndexOfSlot(slot);
            if (index >= 0) RemoveAt(index);
        }

        /// <summary>
        /// reference retention after a completed timed writeback: the BRZ and its
        /// address stay valid (clean), and the register becomes the oldest so a
        /// later pseudo-LRU fill sees the same order as a synchronous mmu_flush.
        /// </summary>
        public void RetainCompleted(int index)
        {
            int slot = _slots[index];
            _dirty[slot] = false;
            int last = Count - 1;
            if (index == last) return;
            var entry = _entries[index];
            ShiftLeft(index, last);
            _entries[last] = entry;
            _slots[last] = slot;
        }

        private void FlushSlot(int slot, Action<AddressedMemoryBufferEntry> publish)
        {
            if (!_valid[slot]) return;
            int index = IndexOfSlot(slot);
            if (index < 0) return;
            publish(_entries[index]);
            _dirty[slot] = false;
        }

        /// <summary>Least recent still-pending write (timed publication / panel barrier).</summary>
        public int OldestPendingIndex()
        {
            for (int i = Count - 1; i >= 0; i--)
                if (!Persistent || _dirty[_slots[i]]) return i;
            return -1;
        }

        /// <summary>Publish the least recent still-dirty BRZ (panel publication barrier).</summary>
        public void PublishOldestDirty(Action<AddressedMemoryBufferEntry> publish)
        {
            for (int i = Count - 1; i >= 0; i--)
            {
                int slot = _slots[i];
                if (!_dirty[slot]) continue;
                publish(_entries[i]);
                _dirty[slot] = false;
                return;
            }
        }

        /// <summary>reference mmu_sync: publish every retained BRZ, then release all BAZ.</summary>
        public void FlushAll(Action<AddressedMemoryBufferEntry> publish)
        {
            for (int i = Count - 1; i >= 0; i--)
            {
                int slot = _slots[i];
                if (!_valid[slot]) continue;
                publish(_entries[i]);
                _dirty[slot] = false;
            }
            Clear();
        }
    }
}
