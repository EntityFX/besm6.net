using Besm6.Architecture.Memory;
using Besm6.Processor.Memory;
using Besm6.Runtime.Timing.Calendar;

namespace Besm6.Runtime.Timing.Memory;

/// <summary>Explicit logical approximations, not an inferred electrical priority.</summary>
public enum MramReadSampling { AtCycleStart, AtDataReturn }
public enum MramArbitration { FifoPerBank }

/// <summary>LogicalLowThreeBits is a caller-selected approximation, including expanded storage.</summary>
public enum MramBanking { DocumentedClassical, LogicalLowThreeBits }

/// <summary>Read latency is approximate in TO-4; write visibility and sampling are caller-selected.</summary>
public readonly record struct MramPortConfiguration(HardwareDuration BankCycle,
    HardwareDuration ReadLatency, HardwareDuration WriteVisibility,
    MramReadSampling ReadSampling, MramArbitration Arbitration,
    MramBanking Banking = MramBanking.DocumentedClassical);

public readonly record struct MramRequestToken
{
    private readonly object? _owner;
    public ulong Id { get; }
    internal MramRequestToken(object owner, ulong id) { _owner = owner; Id = id; }
    internal bool BelongsTo(object owner) => ReferenceEquals(_owner, owner);
}

/// <summary>Raw 50-bit transfer; control-bit interpretation belongs to the receiving unit.</summary>
public readonly record struct MramTransfer(MramRequestToken Token, uint Address, bool Write,
    MemoryWord50 Word, HardwareInstant Started, HardwareInstant DataReady, HardwareInstant BankAvailable);

/// <summary>
/// MRAM (МОЗУ — магнитное оперативное запоминающее устройство) port on the machine calendar.
/// All requests use the shared PhysicalMemory. FIFO and write timing are explicit logical
/// approximations; this port does not infer buffer ownership, mapping, parity or CPU deadlines.
/// Cancellation suppresses an unreturned transfer, never shortens an accepted magnetic cycle.
/// </summary>
public sealed class MramMemoryPort
{
    private sealed class Request
    {
        internal MramMemoryPort Owner = null!;
        internal MramRequestToken Token;
        internal uint Address;
        internal Action<object, ulong, MramTransfer> Completion = null!;
        internal object CompletionContext = null!;
        internal ulong CompletionPayload;
        internal bool Write;
        internal MemoryWord50 Word;
        internal HardwareEventToken ReturnEvent;
        internal LinkedListNode<Request>? QueueNode;
        internal LinkedListNode<Request> Node;
        internal MramReadReservation Cycle;
        internal HardwareInstant Ready;
        internal Request() => Node = new(this);
    }

    private readonly PhysicalMemory _memory;
    private readonly HardwareTimeline _timeline;
    private readonly MramReadTiming _banks;
    private readonly LinkedList<Request>[] _waiting = Enumerable.Range(0, 8).Select(_ => new LinkedList<Request>()).ToArray();
    private readonly HardwareEventToken[] _starts = new HardwareEventToken[8];
    private Request[] _active = new Request[16];
    private int _activeCount;
    private readonly Stack<Request> _spareRequests = new();
    private const int MaximumSpareRequests = 128;
    private ulong _nextId = 1;
    internal PhysicalMemory Storage => _memory;
    internal HardwareTimeline Timeline => _timeline;
    public MramPortConfiguration Configuration { get; }
    public int PendingRequests => _activeCount;

    private void Track(Request request)
    {
        if (_activeCount == _active.Length) Array.Resize(ref _active, checked(_active.Length * 2));
        _active[_activeCount++] = request;
    }

    private bool Untrack(Request request)
    {
        for (int i = 0; i < _activeCount; i++)
        {
            if (!ReferenceEquals(_active[i], request)) continue;
            _active[i] = _active[--_activeCount];
            _active[_activeCount] = null!;
            return true;
        }
        return false;
    }

    private Request? Find(MramRequestToken token)
    {
        for (int i = 0; i < _activeCount; i++)
            if (_active[i].Token.Id == token.Id) return _active[i];
        return null;
    }
    public HardwareInstant AvailableAt(uint address) => _banks.AvailableAt(address);

    internal HardwareInstant[] SnapshotBankAvailability() => _banks.SnapshotAvailability();
    internal void SnapshotBankAvailability(HardwareInstant[] target) => _banks.SnapshotAvailability(target);
    internal void RestoreBankAvailability(HardwareInstant[] snapshot) => _banks.RestoreAvailability(snapshot);

    /// <summary>
    /// Synchronous CPU-only reservation for the opt-in hardware JIT path. The
    /// caller guarantees that no other request is queued on this port and that
    /// no external timeline event can interleave before the computed completion.
    /// </summary>
    internal HardwareInstant ReserveFastOperation(uint address, HardwareInstant requestTime,
        bool write, out HardwareInstant started)
    {
        if (_activeCount != 0)
            throw new InvalidOperationException("Cannot fast-reserve a non-idle MRAM port.");
        var reservation = _banks.ReserveAtOrAfter(address, requestTime);
        started = reservation.Started;
        return write
            ? reservation.Started + Configuration.WriteVisibility
            : reservation.DataReady;
    }

    public MramMemoryPort(PhysicalMemory memory, HardwareTimeline timeline, MramPortConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(timeline);
        if (!Enum.IsDefined(configuration.ReadSampling) || configuration.Arbitration != MramArbitration.FifoPerBank)
            throw new ArgumentOutOfRangeException(nameof(configuration));
        if (configuration.WriteVisibility.Nanoseconds == 0 ||
            configuration.WriteVisibility.Nanoseconds > configuration.BankCycle.Nanoseconds)
            throw new ArgumentOutOfRangeException(nameof(configuration));
        _banks = new(memory.Configuration, configuration.BankCycle, configuration.ReadLatency, configuration.Banking);
        _memory = memory; _timeline = timeline; Configuration = configuration;
    }

    public MramRequestToken Read(uint address, Action<MramTransfer> completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        return Enqueue(address, false, default, static (context, _, transfer) => ((Action<MramTransfer>)context)(transfer), completion, 0);
    }
    public MramRequestToken Write(uint address, MemoryWord50 word, Action<MramTransfer> completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        return Enqueue(address, true, word, static (context, _, transfer) => ((Action<MramTransfer>)context)(transfer), completion, 0);
    }

    internal MramRequestToken Read(uint address, Action<object, ulong, MramTransfer> completion,
        object context, ulong payload) => Enqueue(address, false, default, completion, context, payload);
    internal MramRequestToken Write(uint address, MemoryWord50 word, Action<object, ulong, MramTransfer> completion,
        object context, ulong payload = 0) => Enqueue(address, true, word, completion, context, payload);

    private MramRequestToken Enqueue(uint address, bool write, MemoryWord50 word,
        Action<object, ulong, MramTransfer> completion, object context, ulong payload)
    {
        ArgumentNullException.ThrowIfNull(completion);
        ArgumentNullException.ThrowIfNull(context);
        var available = _banks.AvailableAt(address); // Validate the physical address before allocating state.
        int bank = (int)(address & 7);
        ulong start = Math.Max(available.Nanoseconds, _timeline.Now.Nanoseconds);
        // Validate the latest FIFO cycle before registering any event or consuming a token.
        start = checked(start + checked((ulong)_waiting[bank].Count * Configuration.BankCycle.Nanoseconds));
        _ = checked(start + Configuration.BankCycle.Nanoseconds);
        ulong next = checked(_nextId + 1);
        var request = _spareRequests.TryPop(out var spare) ? spare : new Request();
        request.Owner = this; request.Token = new(this, _nextId); request.Address = address; request.Write = write;
        request.Word = word; request.Completion = completion;
        request.CompletionContext = context; request.CompletionPayload = payload;
        if (_waiting[bank].Count == 0)
            _starts[bank] = ScheduleStart(new(Math.Max(available.Nanoseconds, _timeline.Now.Nanoseconds)), bank);
        _waiting[bank].AddLast(request.Node); request.QueueNode = request.Node;
        Track(request);
        _nextId = next;
        return request.Token;
    }

    private HardwareEventToken ScheduleStart(HardwareInstant time, int bank) =>
        _timeline.ScheduleAt(time, static (context, value) => ((MramMemoryPort)context).Start((int)value), this, (ulong)bank);

    private void Release(Request request)
    {
        // Cancelled tombstones may still retain this Request until their unique
        // event ID reaches the root; that ID is discarded without invoking it.
        request.Completion = null!; request.CompletionContext = null!; request.CompletionPayload = 0;
        request.ReturnEvent = default;
        request.Cycle = default; request.Ready = default;
        if (_spareRequests.Count < MaximumSpareRequests) _spareRequests.Push(request);
    }

    private void Start(int bank)
    {
        _starts[bank] = default;
        var request = _waiting[bank].First!.Value;
        if (!_banks.TryBeginRead(request.Address, _timeline.Now, out var cycle))
            throw new InvalidOperationException("The MRAM queue started before its bank was available.");
        _waiting[bank].RemoveFirst(); request.QueueNode = null;
        if (!request.Write && Configuration.ReadSampling == MramReadSampling.AtCycleStart)
            request.Word = _memory.ReadRaw(request.Address);
        var ready = request.Write ? cycle.Started + Configuration.WriteVisibility : cycle.DataReady;
        request.Cycle = cycle; request.Ready = ready;
        request.ReturnEvent = _timeline.ScheduleAt(ready, static (context, _) =>
        {
            var current = (Request)context;
            current.Owner.Return(current);
        }, request);
        if (_waiting[bank].Count != 0)
            _starts[bank] = ScheduleStart(cycle.BankAvailable, bank);
    }

    private void Return(Request request)
    {
        Untrack(request); // The transfer is terminal even if its observer fails.
        request.ReturnEvent = default;
        try
        {
            if (request.Write) _memory.WriteRaw(request.Address, request.Word);
            else if (Configuration.ReadSampling == MramReadSampling.AtDataReturn)
                request.Word = _memory.ReadRaw(request.Address);
            request.Completion(request.CompletionContext, request.CompletionPayload,
                new(request.Token, request.Address, request.Write, request.Word,
                request.Cycle.Started, request.Ready, request.Cycle.BankAvailable));
        }
        finally { Release(request); }
    }

    /// <summary>Abort an external exchange without erasing an already accepted write cycle.</summary>
    internal bool CancelQueuedOrDetachAcceptedWrite(MramRequestToken token)
    {
        if (!token.BelongsTo(this) || Find(token) is not { } request) return false;
        if (request.Write && request.QueueNode is null)
        {
            request.Completion = static (_, _, _) => { };
            request.CompletionContext = this; request.CompletionPayload = 0;
            return true;
        }
        return Cancel(token);
    }

    public bool Cancel(MramRequestToken token)
    {
        if (!token.BelongsTo(this) || Find(token) is not { } request) return false;
        Untrack(request);
        if (request.QueueNode is { } node)
        {
            int bank = (int)(request.Address & 7);
            bool head = node == _waiting[bank].First;
            _waiting[bank].Remove(node); request.QueueNode = null;
            if (head)
            {
                _timeline.Cancel(_starts[bank]); _starts[bank] = default;
                if (_waiting[bank].Count != 0)
                    _starts[bank] = ScheduleStart(new(Math.Max(_timeline.Now.Nanoseconds,
                        _banks.AvailableAt(request.Address).Nanoseconds)), bank);
            }
        }
        else _timeline.Cancel(request.ReturnEvent);
        Release(request);
        return true;
    }
}
