using Besm6.Runtime.Execution;
using Besm6.Runtime.Timing.Calendar;

namespace Besm6.Runtime.Timing;

/// <summary>A token belongs to exactly one timeline; default is never active.</summary>
public readonly record struct HardwareEventToken
{
    private readonly object? _owner;
    public ulong Id { get; }
    internal HardwareEventToken(object owner, ulong id) { _owner = owner; Id = id; }
    internal bool BelongsTo(object owner) => ReferenceEquals(_owner, owner);
}

/// <summary>A host callback failure, separate from a guest processor fault.</summary>
public sealed class HardwareCallbackException : Exception
{
    public HardwareInstant Time { get; }
    public HardwareEventToken Token { get; }
    internal HardwareCallbackException(HardwareInstant time, HardwareEventToken token, Exception cause)
        : base($"Hardware callback {token.Id} failed at {time.Nanoseconds} ns.", cause)
    { Time = time; Token = token; }
}

/// <summary>
/// Deterministic event calendar in nanoseconds. It may be owned by MachineCore,
/// does not wait on host clocks, and does not reinterpret
/// SimulationClock. Equal-time callbacks follow registration order.
/// </summary>
public sealed partial class HardwareTimeline
{
    private readonly ScheduledEventQueue _queue = new();
    // Internal producers use cached static callbacks with explicit context instead
    // of allocating a closure for each UU/AU (УУ/АУ) or MRAM (МОЗУ) signal.
    private readonly record struct ScheduledEvent(ulong Time, ulong Id, Action<object, ulong> Callback,
        object Context, ulong Payload);
    // Active event IDs are few; a compact swap-remove list avoids hashing on
    // every schedule/delivery. Cancelled IDs stay in a set because they can be
    // far ahead of the queue root.
    private ulong[] _active = new ulong[16];
    private int _activeCount;
    private readonly HashSet<ulong> _cancelled = new();
    private ulong _nextId = 1;
    private bool _advancing;
    internal bool IsAdvancing => _advancing;
    internal bool AdvancementProhibited { get; set; }
    internal Action<bool>? AdvanceStateChanged { get; set; }
    internal ProcessorExecutionOwnership? Ownership { get; set; }

    private void Remember(ulong id)
    {
        if (_activeCount == _active.Length) Array.Resize(ref _active, checked(_active.Length * 2));
        _active[_activeCount++] = id;
    }

    private bool Forget(ulong id)
    {
        for (int i = 0; i < _activeCount; i++)
        {
            if (_active[i] != id) continue;
            _active[i] = _active[--_activeCount];
            return true;
        }
        return false;
    }
    public HardwareInstant Now { get; private set; }
    public HardwareInstant? NextEventTime { get; private set; }

    public HardwareTimeline(HardwareInstant initialTime = default) => Now = initialTime;

    public HardwareEventToken Schedule(HardwareDuration delay, Action callback) =>
        ScheduleAt(Now + delay, callback);

    public HardwareEventToken ScheduleAt(HardwareInstant time, Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return ScheduleAt(time, static (context, _) => ((Action)context)(), callback);
    }

    internal HardwareEventToken Schedule(HardwareDuration delay, Action<object, ulong> callback,
        object context, ulong payload = 0) => ScheduleAt(Now + delay, callback, context, payload);

    internal HardwareEventToken ScheduleAt(HardwareInstant time, Action<object, ulong> callback,
        object context, ulong payload = 0)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ArgumentNullException.ThrowIfNull(context);
        if (time.Nanoseconds < Now.Nanoseconds)
            throw new ArgumentOutOfRangeException(nameof(time), "Cannot schedule in the past.");
        ulong id = _nextId;
        ulong nextId = checked(id + 1);
        _queue.Enqueue(new(time.Nanoseconds, id, callback, context, payload));
        Remember(id);
        _nextId = nextId;
        if (NextEventTime is null || time.Nanoseconds < NextEventTime.Value.Nanoseconds)
            NextEventTime = time;
        return new(this, id);
    }

    public bool Cancel(HardwareEventToken token)
    {
        if (!token.BelongsTo(this) || !Forget(token.Id)) return false;
        _cancelled.Add(token.Id);
        RefreshNextEvent();
        return true;
    }

    private void RefreshNextEvent()
    {
        while (_queue.Count != 0)
        {
            if (_cancelled.Count == 0 || !_cancelled.Remove(_queue.RootId))
            { NextEventTime = new(_queue.RootTime); return; }
            _queue.Dequeue();
        }
        NextEventTime = null;
    }

    public void AdvanceTo(HardwareInstant time) => AdvanceToCore(time, null);

    /// <summary>
    /// Release the calendar's callback guards at an execution boundary. Remaining
    /// callbacks at the same instant keep their order and remain queued. The model
    /// can then complete a shared CPU command outside a calendar callback.
    /// </summary>
    internal void AdvanceUntil(HardwareInstant time, Func<bool> boundary)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        AdvanceToCore(time, boundary);
    }

    private void AdvanceToCore(HardwareInstant time, Func<bool>? boundary)
    {
        if (AdvancementProhibited)
            throw new InvalidOperationException("Hardware advancement inside another machine scheduler is not allowed.");
        if (_advancing) throw new InvalidOperationException("Nested hardware-time advancement is not allowed.");
        if (time.Nanoseconds < Now.Nanoseconds)
            throw new ArgumentOutOfRangeException(nameof(time), "Hardware time cannot move backward.");
        if (boundary is not null)
        {
            // A boundary predicate runs inside the advancement guard so it cannot
            // recursively advance the same calendar.
            _advancing = true;
            bool ready;
            try { ready = boundary(); }
            finally { _advancing = false; }
            if (ready) return;
        }
        // A no-event advance still moves model time, but no callback can observe
        // the advancement guard, so the execution/prohibition callbacks are skipped.
        if (NextEventTime is not { } root || root.Nanoseconds > time.Nanoseconds)
        {
            Now = time;
            return;
        }
        _advancing = true;
        try
        {
            if (Ownership is { } owner) owner.HardwareAdvancementChanged(true);
            else AdvanceStateChanged?.Invoke(true);
            while (NextEventTime is { } next && next.Nanoseconds <= time.Nanoseconds)
            {
                var ev = _queue.Dequeue();
                Forget(ev.Id);
                RefreshNextEvent();
                Now = next;
                try { ev.Callback(ev.Context, ev.Payload); }
                catch (Exception cause) { throw new HardwareCallbackException(Now, new(this, ev.Id), cause); }
                if (boundary?.Invoke() == true) return;
            }
            Now = time;
        }
        finally
        {
            _advancing = false;
            if (Ownership is { } owner) owner.HardwareAdvancementChanged(false);
            else AdvanceStateChanged?.Invoke(false);
        }
    }
}
