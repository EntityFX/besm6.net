using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;

namespace Besm6.Processor.Memory;

/// <summary>A captured admission; physical address and raw buffer word are frozen for this transfer.</summary>
internal readonly record struct MappedReadAdmission(MappedMemoryBackend Owner, MemoryRequestAddress Request,
    MemoryAccessKind Access, MemoryFaultSource Source, uint? PhysicalAddress,
    MemoryWord50? BufferedWord, ulong Epoch);
internal sealed record MappedWriteAdmission(MappedMemoryBackend Owner, AddressedMemoryBufferEntry Entry,
    uint PhysicalAddress, int Slot, ulong Version);
internal sealed record MappedStoreAdmission(MappedMemoryBackend Owner, MemoryRequestAddress Request,
    MemoryAddressKind Kind, MemoryWord50 Word, ulong Epoch);
internal enum BufferedStoreAcceptance { WaitingForSlot, Accepted, AcceptedWithPublication }

public sealed partial class MappedMemoryBackend
{
    internal sealed class HardwareBufferSnapshot
    {
        internal sealed class BufferState
        {
            internal int Count;
            internal AddressedMemoryBufferEntry[] Entries = null!;
            internal int[] Slots = null!;
            internal MemoryWord50[] Registers = null!;
            internal ulong[] Versions = null!;
            internal bool[] Valid = null!;
            internal bool[] Dirty = null!;
            internal uint Tabst;
            internal int Oldest;
        }

        internal BufferState Operands = null!;
        internal BufferState Instructions = null!;
        internal int PanelStores;
        internal bool ReserveOperandSlot;
        internal MemoryFault? LastFault;
        internal ulong HardwareReadEpoch;
        internal ulong HardwareStoreEpoch;
        internal int HardwarePublicationSlot;
    }

    internal bool PersistentOperandCache => _operands.Persistent;

    internal HardwareBufferSnapshot CaptureHardwareBufferSnapshot(HardwareBufferSnapshot? target = null)
    {
        target ??= new();
        target.Operands ??= new();
        target.Instructions ??= new();
        _operands.CaptureHardwareState(target.Operands);
        _instructions.CaptureHardwareState(target.Instructions);
        target.PanelStores = _panelStores;
        target.ReserveOperandSlot = _reserveOperandSlot;
        target.LastFault = LastFault;
        target.HardwareReadEpoch = _hardwareReadEpoch;
        target.HardwareStoreEpoch = _hardwareStoreEpoch;
        target.HardwarePublicationSlot = _hardwarePublicationSlot;
        return target;
    }

    internal void RestoreHardwareBufferSnapshot(HardwareBufferSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _operands.RestoreHardwareState(snapshot.Operands);
        _instructions.RestoreHardwareState(snapshot.Instructions);
        _panelStores = snapshot.PanelStores;
        _reserveOperandSlot = snapshot.ReserveOperandSlot;
        LastFault = snapshot.LastFault;
        _hardwareReadEpoch = snapshot.HardwareReadEpoch;
        _hardwareStoreEpoch = snapshot.HardwareStoreEpoch;
        _hardwarePublicationSlot = snapshot.HardwarePublicationSlot;
    }

    internal MappedStoreAdmission AdmitHardwareStore(uint address, Word48 word)
    {
        var request = new MemoryRequestAddress(address, AssignmentBlocked);
        var resolved = AdmitOperand(request, true);
        if (resolved.Kind != MemoryAddressKind.ZeroOperand) OperandAccessAdmitted?.Invoke(request, true);
        return new(this, request, resolved.Kind,
            MemoryWord50.Form(word, InvertLeftStoreControl, InvertRightStoreControl), _hardwareStoreEpoch);
    }

    internal BufferedStoreAcceptance AcceptHardwareStore(MappedStoreAdmission admission, bool panelPublished)
    {
        if (!ReferenceEquals(admission.Owner, this) || admission.Epoch != _hardwareStoreEpoch)
            throw new InvalidOperationException("The buffered store admission is no longer active.");
        if (admission.Kind == MemoryAddressKind.ZeroOperand) return BufferedStoreAcceptance.Accepted;
        if (_operands.Persistent)
        {
            bool isSwitch = admission.Kind == MemoryAddressKind.PanelRegister;
            var entry = new AddressedMemoryBufferEntry(admission.Request, admission.Word);
            bool hasTarget = _operands.StoreHardware(entry, isSwitch, out int targetSlot);
            _panelStores = 0;
            if (!hasTarget) return BufferedStoreAcceptance.Accepted;
            int index = _operands.FindIndexBySlot(targetSlot);
            if (index < 0)
            {
                _operands.MarkSlotClean(targetSlot);
                return BufferedStoreAcceptance.Accepted;
            }
            var target = _operands.At(index);
            uint physical = Assignment.TranslateRequest(target.Request);
            if (physical < 8)
            {
                // reference mmu_flush does not write panel/switch physical addresses
                // to MRAM; the BRZ slot simply becomes published/clean.
                _operands.MarkSlotClean(targetSlot);
                return BufferedStoreAcceptance.Accepted;
            }
            _hardwarePublicationSlot = targetSlot;
            return BufferedStoreAcceptance.AcceptedWithPublication;
        }
        if (admission.Kind == MemoryAddressKind.PanelRegister)
        {
            if (_panelStores > 0 && _operands.OldestPendingIndex() >= 0 && !panelPublished)
                return BufferedStoreAcceptance.WaitingForSlot;
            _panelStores = Math.Min(_panelStores + 1, 8);
            return BufferedStoreAcceptance.Accepted;
        }
        _panelStores = 0;
        int legacyIndex = _operands.Find(admission.Request);
        if (legacyIndex < 0 && _operands.IsFull)
        {
            if (_operands.OldestPendingIndex() >= 0) return BufferedStoreAcceptance.WaitingForSlot;
            _operands.RemoveAt(_operands.Count - 1);
        }
        _operands.Put(new(admission.Request, admission.Word), legacyIndex);
        return _reserveOperandSlot && _operands.IsFull ?
            BufferedStoreAcceptance.AcceptedWithPublication : BufferedStoreAcceptance.Accepted;
    }

    private ulong _hardwareReadEpoch;
    private ulong _hardwareStoreEpoch;
    /// <summary>Logical host barrier. False clears outstanding reads; true also abandons writeback leases.</summary>
    internal event Action<bool>? HardwareRequestsInvalidated;
    internal event Action? HardwareStoresInvalidated;
    internal void GuestAssignmentChanging()
    {
        InvalidateHardwareRequests(false);
        _hardwareStoreEpoch = unchecked(_hardwareStoreEpoch + 1);
        HardwareStoresInvalidated?.Invoke();
    }
    private void InvalidateHardwareRequests(bool writes)
    {
        HardwareRequestsInvalidated?.Invoke(writes);
        _hardwareReadEpoch = unchecked(_hardwareReadEpoch + 1);
        if (writes)
        {
            _hardwareStoreEpoch = unchecked(_hardwareStoreEpoch + 1);
            _hardwarePublicationSlot = -1;
        }
    }

    internal MappedReadAdmission AdmitHardwareRead(uint address, bool instruction, bool rightHalf)
    {
        MemoryRequestAddress request;
        ResolvedMemoryAddress resolved;
        MemoryAccessKind access;
        if (instruction)
        {
            request = new(address, Supervisor);
            access = rightHalf ? MemoryAccessKind.InstructionRight : MemoryAccessKind.InstructionLeft;
            try { resolved = Assignment.ResolveInstruction(address, Supervisor, rightHalf); }
            catch (MemoryProtectionException) { LastFault = new(request, access, MemoryFaultSource.Protection, null); throw; }
            InstructionAccessAdmitted?.Invoke(request, rightHalf);
            int index = _instructions.Find(request);
            if (index >= 0)
            {
                var hit = _instructions.At(index);
                return new(this, request, access, MemoryFaultSource.InstructionBuffer, hit.FetchAddress, hit.Word, _hardwareReadEpoch);
            }
        }
        else
        {
            request = new(address, AssignmentBlocked); access = MemoryAccessKind.OperandRead;
            resolved = AdmitOperand(request, false);
            if (resolved.Kind == MemoryAddressKind.ZeroOperand)
                return new(this, request, access, MemoryFaultSource.Panel, null,
                    MemoryWord50.Form(Word48.Zero, true, true), _hardwareReadEpoch);
            OperandAccessAdmitted?.Invoke(request, false);
            if (resolved.Kind != MemoryAddressKind.PanelRegister)
            {
                int index = _operands.Find(request);
                if (index >= 0)
                    return new(this, request, access, MemoryFaultSource.OperandBuffer, resolved.Address,
                        _operands.At(index).Word, _hardwareReadEpoch);
            }
        }
        bool panel = resolved.Kind == MemoryAddressKind.PanelRegister;
        return new(this, request, access, panel ? MemoryFaultSource.Panel : MemoryFaultSource.PhysicalMemory,
            resolved.Address, panel ? _panel[address] : null, _hardwareReadEpoch);
    }

    internal Word48 CompleteHardwareRead(MappedReadAdmission admission, MemoryWord50 word)
    {
        if (!ReferenceEquals(admission.Owner, this)) throw new InvalidOperationException("Foreign memory admission.");
        bool instruction = admission.Access != MemoryAccessKind.OperandRead;
        if (admission.Epoch == _hardwareReadEpoch)
        {
            var buffer = instruction ? _instructions : _operands;
            int index = buffer.Find(admission.Request);
            if (instruction && admission.Source != MemoryFaultSource.InstructionBuffer)
                buffer.Put(new(admission.Request, word, admission.PhysicalAddress), index);
            else if (index >= 0 && buffer.At(index).Word == word)
                buffer.Touch(index);
        }
        if (admission.PhysicalAddress is null) return Word48.Zero;
        if (!instruction)
            return CheckOperand(admission.Request, word, admission.PhysicalAddress.Value, admission.Source);
        bool right = admission.Access == MemoryAccessKind.InstructionRight;
        if (!word.HasValidInstructionControl(right))
        {
            LastFault = new(admission.Request, admission.Access, admission.Source, admission.PhysicalAddress);
            throw new MemoryControlException(admission.PhysicalAddress.Value, admission.Access);
        }
        return word.Data;
    }

    private int _hardwarePublicationSlot = -1;
    internal MappedWriteAdmission? CaptureOldestHardwareWrite()
    {
        if (_operands.Persistent && _hardwarePublicationSlot >= 0)
        {
            int targetSlot = _hardwarePublicationSlot;
            _hardwarePublicationSlot = -1;
            int targetIndex = _operands.FindIndexBySlot(targetSlot);
            if (targetIndex < 0) return null;
            var pending = _operands.At(targetIndex);
            return new(this, pending, Assignment.TranslateRequest(pending.Request), targetSlot,
                _operands.VersionAt(targetSlot));
        }
        int index = _operands.OldestPendingIndex();
        if (index < 0) return null;
        var entry = _operands.At(index);
        int slot = _operands.SlotAt(index);
        return new(this, entry, Assignment.TranslateRequest(entry.Request), slot, _operands.VersionAt(slot));
    }

    internal bool CompleteHardwareWrite(MappedWriteAdmission admission)
    {
        if (!ReferenceEquals(admission.Owner, this)) throw new InvalidOperationException("Foreign memory writeback.");
        int index = _operands.Persistent
            ? _operands.FindIndexBySlot(admission.Slot)
            : _operands.Find(admission.Entry.Request);
        if (index < 0 || _operands.SlotAt(index) != admission.Slot ||
            _operands.At(index).Request != admission.Entry.Request ||
            _operands.VersionAt(admission.Slot) != admission.Version) return false;
        // A new value in the same BRZ must survive an old completion. In the
        // persistent reference cache the published register is retained (clean) and
        // becomes the oldest; the legacy pending-list policy releases the slot.
        if (_operands.Persistent) _operands.RetainCompleted(index);
        else _operands.RemoveAt(index);
        return true;
    }
}
