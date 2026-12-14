using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Processor.Memory;
using Besm6.Runtime.Timing;
using Besm6.Runtime.Timing.Calendar;
using Besm6.Runtime.Timing.Memory;

namespace Besm6.Runtime.Modeling;

internal readonly record struct HardwareBufferedMemoryToken
{
    private readonly object? _owner;
    internal ulong Id { get; }
    internal HardwareBufferedMemoryToken(object owner, ulong id) { _owner = owner; Id = id; }
    internal bool BelongsTo(object owner) => ReferenceEquals(_owner, owner);
}
internal readonly record struct HardwareBufferedRead(HardwareBufferedMemoryToken Token,
    uint Address, Word48 Word, MemoryWord50 RawWord, MemoryFaultSource Source,
    HardwareInstant CompletedAt, MemoryControlException? Failure);

/// <summary>
/// Timed BRZ/BRS (БРЗ — буферные регистры записи; БРС — буферные регистры слов)
/// bridge using the existing backend registers and raw MRAM port. No parallel cache
/// or guest arithmetic exists. Hit delay and FIFO remain explicit logical policies.
/// </summary>
internal sealed partial class HardwareBufferedMemory
{
    private sealed class Pending
    {
        internal required HardwareBufferedMemoryToken Token;
        internal MramRequestToken MemoryToken;
        internal HardwareEventToken LocalEvent;
        internal bool Write;
        internal bool Store;
        internal uint Address;
        internal HardwareBufferedMemory ReadOwner = null!;
        internal MappedReadAdmission Admission;
        internal Action<HardwareBufferedRead>? ReadCompleted;
    }
    private readonly MappedMemoryBackend _backend;
    private readonly HardwareTimeline _timeline;
    private readonly MramMemoryPort _port;
    private Pending[] _active = new Pending[16];
    private int _activeCount;
    private readonly Stack<Pending> _spareReads = new();
    private ulong _nextId = 1;
    private Pending? _writeback;
    internal HardwareDuration BufferHitLatency { get; }
    internal event Action<HardwareBufferedMemoryToken>? RequestCancelled;
    internal int PendingRequests => _activeCount;

    private void Track(Pending pending)
    {
        if (_activeCount == _active.Length) Array.Resize(ref _active, checked(_active.Length * 2));
        _active[_activeCount++] = pending;
    }

    private bool Untrack(Pending pending)
    {
        for (int i = 0; i < _activeCount; i++)
        {
            if (!ReferenceEquals(_active[i], pending)) continue;
            _active[i] = _active[--_activeCount];
            _active[_activeCount] = null!;
            return true;
        }
        return false;
    }

    internal HardwareBufferedMemory(MappedMemoryBackend backend, HardwareTimeline timeline,
        MramMemoryPort port, HardwareDuration hitLatency)
    {
        _backend = backend; _timeline = timeline; _port = port; BufferHitLatency = hitLatency;
        backend.HardwareRequestsInvalidated += Invalidate;
        backend.HardwareStoresInvalidated += () => { if (_store is { } store) Cancel(store.Pending.Token); };
    }

    internal HardwareBufferedMemoryToken ReadOperand(uint address, Action<HardwareBufferedRead> completed) =>
        Read(address, false, false, completed);
    internal HardwareBufferedMemoryToken FetchInstruction(uint address, bool rightHalf,
        Action<HardwareBufferedRead> completed) => Read(address, true, rightHalf, completed);

    private HardwareBufferedMemoryToken Read(uint address, bool instruction, bool rightHalf,
        Action<HardwareBufferedRead> completed)
    {
        ArgumentNullException.ThrowIfNull(completed);
        ulong id = _nextId;
        _nextId = checked(id + 1);
        var admission = _backend.AdmitHardwareRead(address, instruction, rightHalf);
        var pending = _spareReads.TryPop(out var spare) ? spare : new Pending { Token = default, ReadOwner = this };
        pending.Token = new(this, id); pending.Address = address;
        pending.Admission = admission; pending.ReadCompleted = completed;
        Track(pending);
        if (admission.BufferedWord is not null)
            pending.LocalEvent = _timeline.Schedule(BufferHitLatency, static (context, _) =>
            {
                var current = (Pending)context;
                current.ReadOwner.ReceiveLocal(current);
            }, pending);
        else pending.MemoryToken = _port.Read(admission.PhysicalAddress!.Value,
            static (context, _, transfer) =>
            {
                var current = (Pending)context;
                current.ReadOwner.ReceivePort(current, transfer.Word);
            }, pending, 0);
        return pending.Token;
    }

    private void ReceiveLocal(Pending pending)
    {
        if (!Untrack(pending)) return;
        CompleteRead(pending, pending.Admission.BufferedWord!.Value);
    }

    private void ReceivePort(Pending pending, MemoryWord50 raw)
    {
        if (!Untrack(pending)) return;
        CompleteRead(pending, raw);
    }

    private void CompleteRead(Pending pending, MemoryWord50 raw)
    {
        try
        {
            Word48 word = raw.Data; MemoryControlException? failure = null;
            try { word = _backend.CompleteHardwareRead(pending.Admission, raw); }
            catch (MemoryControlException cause) { failure = cause; }
            pending.ReadCompleted!(new(pending.Token, pending.Address, word, raw,
                pending.Admission.Source, _timeline.Now, failure));
        }
        finally { ReleaseRead(pending); }
    }

    private void ReleaseRead(Pending pending, bool reusable = true)
    {
        pending.Admission = default; pending.ReadCompleted = null;
        pending.MemoryToken = default; pending.LocalEvent = default;
        // A cancelled local event can still retain its context in a tombstone.
        // Such a request is never reused; completed events have left the queue.
        if (reusable && _spareReads.Count < 128) _spareReads.Push(pending);
    }

    internal bool TryPublishOldest(Action<bool> completed, out HardwareBufferedMemoryToken token)
    {
        ArgumentNullException.ThrowIfNull(completed); token = default;
        if (_writeback is not null) return false;
        var admission = _backend.CaptureOldestHardwareWrite();
        if (admission is null) return false;
        ulong id = _nextId;
        _nextId = checked(id + 1);
        var pending = new Pending { Token = new(this, id), Write = true, ReadOwner = this };
        Track(pending);
        pending.MemoryToken = _port.Write(admission.PhysicalAddress, admission.Entry.Word,
            (context, _, _) =>
            {
                var write = (Pending)context;
                write.ReadOwner.Untrack(write); write.ReadOwner._writeback = null;
                bool removed = write.ReadOwner._backend.CompleteHardwareWrite(admission);
                try { completed(removed); }
                finally { write.ReadOwner.ResumeWaitingStore(); }
            }, pending);
        _writeback = pending;
        token = pending.Token; return true;
    }

    internal bool Cancel(HardwareBufferedMemoryToken token)
    {
        if (!token.BelongsTo(this)) return false;
        Pending? pending = null;
        for (int i = 0; i < _activeCount; i++)
            if (_active[i].Token == token) { pending = _active[i]; break; }
        if (pending is null) return false;
        Untrack(pending);
        _timeline.Cancel(pending.LocalEvent); _port.Cancel(pending.MemoryToken);
        if (ReferenceEquals(_writeback, pending)) _writeback = null;
        CancelWaitingStore(token);
        try { RequestCancelled?.Invoke(token); }
        finally { if (!pending.Write && !pending.Store) ReleaseRead(pending, pending.LocalEvent == default); }
        return true;
    }

    private void Invalidate(bool writes)
    {
        for (int i = _activeCount - 1; i >= 0; i--)
        {
            var pending = _active[i];
            if (writes || (!pending.Write && !pending.Store)) Cancel(pending.Token);
        }
    }
}
