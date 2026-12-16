using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;

namespace Besm6.Processor.Memory;

/// <summary>A diagnostic copy of one register; snapshots do not count as accesses.</summary>
public readonly record struct MemoryBufferEntry(uint PhysicalAddress, MemoryWord50 Word, bool PendingWrite);

/// <summary>
/// Untimed, physical-address buffer model for TO-8 (1967), §4.2–4.4, §4.10–4.11.
/// Eight operand write registers and four command word registers have independent LRU.
/// Not a CPU adapter: mathematical tags, privileged flush operations and asynchronous
/// writeback timing still require a configuration-specific specification.
/// </summary>
public sealed class BufferedMemory
{
    public const int OperandRegisterCount = 8;
    public const int InstructionRegisterCount = 4;

    private readonly PhysicalMemory _memory;
    private readonly RegisterBuffer _operands = new(OperandRegisterCount);
    private readonly RegisterBuffer _instructions = new(InstructionRegisterCount);

    public BufferedMemory(PhysicalMemory memory)
    {
        ArgumentNullException.ThrowIfNull(memory);
        _memory = memory;
    }

    public int PendingWriteCount => _operands.PendingWriteCount;

    /// <summary>Copies ordered from most recently to least recently accessed.</summary>
    public MemoryBufferEntry[] GetOperandSnapshot() => _operands.Snapshot();
    public MemoryBufferEntry[] GetInstructionSnapshot() => _instructions.Snapshot();

    /// <summary>Side-effect-free host observation of the current operand value, including BRZ.</summary>
    public MemoryWord50 PeekOperand(uint physicalAddress)
    {
        ValidateAddress(physicalAddress);
        int index = _operands.Find(physicalAddress);
        return index < 0 ? _memory.ReadRaw(physicalAddress) : _operands.At(index).Word;
    }

    /// <summary>
    /// Explicit coherent host replacement for loaders and hosted extracodes.
    /// Replaces MRAM and discards matching BRZ/BRS copies, including a pending store.
    /// This is not a hardware bus transfer or a privileged instruction sequence.
    /// </summary>
    public void ReplaceFromHost(uint physicalAddress, MemoryWord50 word)
    {
        ValidateAddress(physicalAddress);
        _memory.WriteRaw(physicalAddress, word);
        _operands.Remove(physicalAddress);
        _instructions.Remove(physicalAddress);
    }

    public void Store(uint physicalAddress, Word48 data, bool invertLeft, bool invertRight) =>
        StoreRaw(physicalAddress, MemoryWord50.Form(data, invertLeft, invertRight));

    /// <summary>Stores a word with its control bits, without making it visible to commands.</summary>
    public void StoreRaw(uint physicalAddress, MemoryWord50 word)
    {
        ValidateAddress(physicalAddress);
        int index = _operands.Find(physicalAddress);
        if (index < 0)
        {
            if (_operands.IsFull)
                WriteBack(_operands.LeastRecent);
            _operands.Insert(new(physicalAddress, word, true));
        }
        else
            _operands.ReplaceAndTouch(index, new(physicalAddress, word, true));
    }

    /// <summary>Only stores populate BRZ. A read miss goes to MRAM without allocating a register.</summary>
    public Word48 LoadOperand(uint physicalAddress)
    {
        ValidateAddress(physicalAddress);
        int index = _operands.Find(physicalAddress);
        MemoryWord50 word = index < 0 ? _memory.ReadRaw(physicalAddress) : _operands.Touch(index).Word;
        if (!word.HasValidOperandControl)
            throw new MemoryControlException(physicalAddress, MemoryAccessKind.OperandRead);
        return word.Data;
    }

    /// <summary>Side-effect-free peek at the strict command fetch source (BRS then MRAM).</summary>
    internal Word48 PeekInstructionData(uint physicalAddress)
    {
        ValidateAddress(physicalAddress);
        int index = _instructions.Find(physicalAddress);
        MemoryWord50 word = index < 0 ? _memory.ReadRaw(physicalAddress) : _instructions.At(index).Word;
        return word.Data;
    }

    /// <summary>Side-effect-free peek at the coherent hosted fetch source (BRS then BRZ/MRAM).</summary>
    internal Word48 PeekHostedInstructionData(uint physicalAddress)
    {
        ValidateAddress(physicalAddress);
        int index = _instructions.Find(physicalAddress);
        MemoryWord50 word = index < 0 ? PeekOperand(physicalAddress) : _instructions.At(index).Word;
        return word.Data;
    }

    /// <summary>Commands come from BRS or MRAM, never from BRZ; only the selected half is checked.</summary>
    public Word48 FetchInstruction(uint physicalAddress, bool rightHalf)
    {
        ValidateAddress(physicalAddress);
        int index = _instructions.Find(physicalAddress);
        MemoryWord50 word;
        if (index < 0)
        {
            word = _memory.ReadRaw(physicalAddress);
            _instructions.Insert(new(physicalAddress, word, false));
        }
        else
            word = _instructions.Touch(index).Word;
        if (!word.HasValidInstructionControl(rightHalf))
            throw new MemoryControlException(physicalAddress, rightHalf
                ? MemoryAccessKind.InstructionRight : MemoryAccessKind.InstructionLeft);
        return word.Data;
    }

    /// <summary>Coherent hosted Dubna fetch. Its untyped, self-modifying code must see pending CPU stores.</summary>
    public Word48 FetchHostedInstruction(uint physicalAddress, bool rightHalf)
    {
        ValidateAddress(physicalAddress);
        int index = _instructions.Find(physicalAddress);
        MemoryWord50 word;
        if (index < 0)
        {
            word = PeekOperand(physicalAddress);
            _instructions.Insert(new(physicalAddress, word, false));
        }
        else word = _instructions.Touch(index).Word;
        if (!word.HasValidInstructionControl(rightHalf))
            throw new MemoryControlException(physicalAddress, rightHalf ? MemoryAccessKind.InstructionRight : MemoryAccessKind.InstructionLeft);
        return word.Data;
    }

    /// <summary>Hosted coherence only; hardware stores retain their separate instruction-buffer semantics.</summary>
    public void InvalidateHostedInstruction(uint physicalAddress) => _instructions.Remove(physicalAddress);

    /// <summary>
    /// Explicit host synchronization, not an emulated interrupt or CTX instruction.
    /// Commits pending BRZ values oldest first; retains registers and their recency.
    /// Does not invalidate BRS or advance any clock.
    /// </summary>
    public void WriteBackPendingOperands()
    {
        for (int index = _operands.Count - 1; index >= 0; index--)
        {
            MemoryBufferEntry entry = _operands.At(index);
            WriteBack(entry);
            _operands.SetAt(index, entry with { PendingWrite = false });
        }
    }

    /// <summary>Explicit host operation, not an inferred hardware reset or automatic store invalidation.</summary>
    public void ClearInstructionBuffer() => _instructions.Clear();

    private void WriteBack(MemoryBufferEntry entry)
    {
        if (entry.PendingWrite)
            _memory.WriteRaw(entry.PhysicalAddress, entry.Word);
    }

    private static void ValidateAddress(uint address)
    {
        if (address >= ArchitectureConstants.WordCount)
            throw new ArgumentOutOfRangeException(nameof(address));
    }

    // Bounded recency order avoids timestamp rollover and needs no host or model clock.
    private sealed class RegisterBuffer(int capacity)
    {
        private readonly MemoryBufferEntry[] _entries = new MemoryBufferEntry[capacity];
        public int Count { get; private set; }
        public bool IsFull => Count == _entries.Length;
        public MemoryBufferEntry LeastRecent => _entries[Count - 1];
        public int PendingWriteCount
        {
            get
            {
                int pending = 0;
                for (int i = 0; i < Count; i++) if (_entries[i].PendingWrite) pending++;
                return pending;
            }
        }

        public int Find(uint address)
        {
            for (int i = 0; i < Count; i++)
                if (_entries[i].PhysicalAddress == address) return i;
            return -1;
        }

        public MemoryBufferEntry At(int index) => _entries[index];
        public void SetAt(int index, MemoryBufferEntry entry) => _entries[index] = entry;

        public MemoryBufferEntry Touch(int index)
        {
            MemoryBufferEntry entry = _entries[index];
            ReplaceAndTouch(index, entry);
            return entry;
        }

        public void ReplaceAndTouch(int index, MemoryBufferEntry entry)
        {
            for (int i = index - 1; i >= 0; i--) _entries[i + 1] = _entries[i];
            _entries[0] = entry;
        }

        public void Insert(MemoryBufferEntry entry)
        {
            int shifted = Math.Min(Count, _entries.Length - 1);
            for (int i = shifted - 1; i >= 0; i--) _entries[i + 1] = _entries[i];
            _entries[0] = entry;
            if (!IsFull) Count++;
        }

        public MemoryBufferEntry[] Snapshot() => _entries.AsSpan(0, Count).ToArray();
        public void Remove(uint address)
        {
            int index = Find(address);
            if (index < 0) return;
            int last = Count - 1;
            for (int i = index; i < last; i++) _entries[i] = _entries[i + 1];
            _entries[--Count] = default;
        }
        public void Clear()
        {
            Array.Clear(_entries);
            Count = 0;
        }
    }
}
