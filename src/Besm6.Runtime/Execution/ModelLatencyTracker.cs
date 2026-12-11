namespace Besm6.Runtime.Execution;

/// <summary>Deterministic model-time bookkeeping. One functional instruction is one tick.</summary>
public sealed record ModelLatencySample(string Name, long Requests, ulong TotalTicks, ulong MinTicks,
    ulong MaxTicks, ulong LastTicks)
{
    public double AverageTicks => Requests == 0 ? 0 : (double)TotalTicks / Requests;
}

/// <summary>
/// Accumulates modeled (emulated) service latency in scheduler ticks. It is a
/// host observation only: recording never advances time and never changes device
/// state. Wall-clock time is deliberately not consulted.
/// </summary>
public sealed class ModelLatencyTracker
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public void Record(string name, ulong ticks)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Latency name is required.", nameof(name));
        if (!_entries.TryGetValue(name, out Entry? entry))
            _entries[name] = entry = new Entry();
        entry.Requests++;
        entry.TotalTicks = checked(entry.TotalTicks + ticks);
        entry.LastTicks = ticks;
        if (entry.Requests == 1 || ticks < entry.MinTicks) entry.MinTicks = ticks;
        if (entry.Requests == 1 || ticks > entry.MaxTicks) entry.MaxTicks = ticks;
    }

    public ModelLatencySample? Find(string name) => _entries.TryGetValue(name, out Entry? entry)
        ? new(name, entry.Requests, entry.TotalTicks, entry.MinTicks, entry.MaxTicks, entry.LastTicks)
        : null;

    public IReadOnlyList<ModelLatencySample> Snapshot() => _entries
        .OrderBy(pair => pair.Key, StringComparer.Ordinal)
        .Select(pair => new ModelLatencySample(pair.Key, pair.Value.Requests, pair.Value.TotalTicks,
            pair.Value.MinTicks, pair.Value.MaxTicks, pair.Value.LastTicks))
        .ToArray();

    public void Clear() => _entries.Clear();

    private sealed class Entry
    {
        public long Requests;
        public ulong TotalTicks;
        public ulong MinTicks;
        public ulong MaxTicks;
        public ulong LastTicks;
    }
}

/// <summary>
/// Converts modeled instruction/scheduler ticks to an equivalent model time at
/// a host-selected clock. This is an explicit scaling choice, not a hardware
/// timing claim, P&amp;R result or fmax.
/// </summary>
public static class ModelTime
{
    /// <summary>Common BESM-6 nominal clock used only as a presentation default (10 MHz).</summary>
    public const double DefaultClockMhz = 10.0;

    public static double TicksToSeconds(ulong ticks, double clockMhz = DefaultClockMhz)
    {
        if (clockMhz <= 0 || double.IsNaN(clockMhz) || double.IsInfinity(clockMhz))
            throw new ArgumentOutOfRangeException(nameof(clockMhz));
        return ticks / (clockMhz * 1_000_000.0);
    }

    public static double TicksToMilliseconds(ulong ticks, double clockMhz = DefaultClockMhz) =>
        TicksToSeconds(ticks, clockMhz) * 1000.0;

    public static double TicksToMicroseconds(ulong ticks, double clockMhz = DefaultClockMhz) =>
        TicksToSeconds(ticks, clockMhz) * 1_000_000.0;
}
