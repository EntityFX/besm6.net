using System.Diagnostics.CodeAnalysis;

namespace Besm6.Jit;

/// <summary>Hotness, block-shape and capacity settings for the side JIT cache.</summary>
public sealed class JitCacheOptions
{
    public int CompileThreshold { get; init; } = 4096;
    public int MaxBlockInstructions { get; init; } = JitBlockBuilder.DefaultMaxInstructions;
    public int MaxCachedBlocks { get; init; } = 4096;

    public void Validate()
    {
        if (CompileThreshold < 1)
            throw new ArgumentOutOfRangeException(nameof(CompileThreshold));
        if (MaxBlockInstructions < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxBlockInstructions));
        if (MaxCachedBlocks < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxCachedBlocks));
    }
}

public enum JitObserveOutcome
{
    Warming,
    Compiled,
    Unsupported,
    CompilationFailed,
}

/// <summary>Counters useful for tests and diagnostics; updated only by the side JIT cache.</summary>
public sealed class JitCacheStats
{
    public long Lookups { get; internal set; }
    public long Hits { get; internal set; }
    public long Misses { get; internal set; }
    public long Observations { get; internal set; }
    public long Compilations { get; internal set; }
    public long Invalidations { get; internal set; }
    public long Unsupported { get; internal set; }
    public long CompilationFailures { get; internal set; }
}

/// <summary>
/// Opt-in side cache: hotness counting, content-addressed validation, explicit
/// write invalidation and safe fallback when the backend cannot compile.
/// It is not referenced by Processor/Runtime.
/// </summary>
public sealed class JitBlockCache
{
    private readonly IJitBackend _backend;
    private readonly JitBlockBuilder _builder;
    private readonly JitCacheOptions _options;
    private readonly Dictionary<JitBlockKey, Entry> _entries = new();
    private long _useSequence;

    private sealed class Entry
    {
        public int Observations;
        public CompiledJitBlock? Compiled;
        public bool Unsupported;
        public ulong Fingerprint;
        public uint RangeStart;
        public uint RangeEndExclusive;
        public long LastUsed;
    }

    public JitBlockCache(IJitBackend backend, JitCacheOptions? options = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _options = options ?? new JitCacheOptions();
        _options.Validate();
        _builder = new JitBlockBuilder(_options.MaxBlockInstructions);
    }

    public JitCacheOptions Options => _options;
    public JitCacheStats Stats { get; } = new();
    public int EntryCount => _entries.Count;

    /// <summary>
    /// Returns a compiled block only when it is present and its code range still
    /// matches the memory content. Silent external writes are detected here.
    /// </summary>
    public bool TryGetCompiled(JitBlockKey key, IJitMemory memory, [NotNullWhen(true)] out CompiledJitBlock? block)
    {
        ArgumentNullException.ThrowIfNull(memory);
        block = null;
        Stats.Lookups++;
        if (!_entries.TryGetValue(key, out Entry? entry) || entry.Compiled is null)
        {
            Stats.Misses++;
            return false;
        }

        JitBlockPlan plan = entry.Compiled.Plan;
        ulong current = JitCodeFingerprint.Compute(memory, plan.WordStart, plan.WordEndExclusive);
        if (current != plan.Fingerprint)
        {
            _entries.Remove(key);
            Stats.Invalidations++;
            Stats.Misses++;
            return false;
        }

        entry.LastUsed = ++_useSequence;
        Stats.Hits++;
        block = entry.Compiled;
        return true;
    }

    /// <summary>
    /// Records one interpreter fallback hit at a block entry. When the hotness
    /// threshold is reached the block is built and compiled by the backend.
    /// Any backend failure or exception is converted into a safe fallback result.
    /// </summary>
    public JitObserveOutcome Observe(JitBlockKey key, IJitMemory memory)
    {
        ArgumentNullException.ThrowIfNull(memory);
        Stats.Observations++;

        if (!_entries.TryGetValue(key, out Entry? entry))
        {
            uint start = key.NormalizedAddress;
            entry = new Entry { RangeStart = start, RangeEndExclusive = start + 1 };
            _entries[key] = entry;
        }
        else if (entry.Compiled is not null)
        {
            JitBlockPlan existingPlan = entry.Compiled.Plan;
            ulong current = JitCodeFingerprint.Compute(memory, existingPlan.WordStart, existingPlan.WordEndExclusive);
            if (current == existingPlan.Fingerprint)
            {
                entry.LastUsed = ++_useSequence;
                return JitObserveOutcome.Compiled;
            }
            Stats.Invalidations++;
            entry = new Entry
            {
                RangeStart = existingPlan.WordStart,
                RangeEndExclusive = existingPlan.WordEndExclusive,
            };
            _entries[key] = entry;
        }
        else if (entry.Unsupported)
        {
            ulong current = TryComputeRange(memory, entry.RangeStart, entry.RangeEndExclusive);
            if (current == entry.Fingerprint)
                return JitObserveOutcome.Unsupported;
            entry = new Entry { RangeStart = entry.RangeStart, RangeEndExclusive = entry.RangeEndExclusive };
            _entries[key] = entry;
        }

        entry.Observations++;
        if (entry.Observations < _options.CompileThreshold)
            return JitObserveOutcome.Warming;

        if (CountCompiledBlocks() >= _options.MaxCachedBlocks)
            EvictLeastRecentlyUsedCompiled();

        JitBlockPlan? plan = _builder.Build(key, memory);
        if (plan is null)
        {
            entry.Unsupported = true;
            entry.RangeStart = key.NormalizedAddress;
            entry.RangeEndExclusive = key.NormalizedAddress + 1;
            entry.Fingerprint = TryComputeRange(memory, entry.RangeStart, entry.RangeEndExclusive);
            Stats.Unsupported++;
            return JitObserveOutcome.Unsupported;
        }

        CompiledJitBlock? compiled;
        try
        {
            compiled = _backend.Compile(plan);
        }
        catch (Exception)
        {
            // A broken/unavailable backend must never break the emulator.
            compiled = null;
        }

        if (compiled is null)
        {
            entry.Unsupported = true;
            entry.RangeStart = plan.WordStart;
            entry.RangeEndExclusive = plan.WordEndExclusive;
            entry.Fingerprint = plan.Fingerprint;
            Stats.CompilationFailures++;
            return JitObserveOutcome.CompilationFailed;
        }

        entry.Compiled = compiled;
        entry.Unsupported = false;
        entry.RangeStart = plan.WordStart;
        entry.RangeEndExclusive = plan.WordEndExclusive;
        entry.Fingerprint = plan.Fingerprint;
        entry.LastUsed = ++_useSequence;
        Stats.Compilations++;
        return JitObserveOutcome.Compiled;
    }

    /// <summary>Removes one entry, returning true when it existed.</summary>
    public bool Invalidate(JitBlockKey key)
    {
        if (!_entries.Remove(key))
            return false;
        Stats.Invalidations++;
        return true;
    }

    /// <summary>
    /// Explicit write notification: drops entries whose code range intersects the
    /// written word range. Overlapping and non-overlapping ranges are handled alike.
    /// </summary>
    public int InvalidateRange(uint address, int wordCount = 1)
    {
        if (wordCount <= 0)
            wordCount = 1;
        uint start = address & 0x7FFF;
        ulong end = (ulong)start + (ulong)wordCount;
        var stale = new List<JitBlockKey>();
        foreach (KeyValuePair<JitBlockKey, Entry> pair in _entries)
        {
            Entry entry = pair.Value;
            uint entryStart = entry.RangeStart;
            uint entryEnd = entry.RangeEndExclusive;
            if (start < entryEnd && entryStart < end)
                stale.Add(pair.Key);
        }
        foreach (JitBlockKey key in stale)
        {
            _entries.Remove(key);
            Stats.Invalidations++;
        }
        return stale.Count;
    }

    public int InvalidateAll()
    {
        int count = _entries.Count;
        _entries.Clear();
        Stats.Invalidations += count;
        return count;
    }

    private int CountCompiledBlocks()
    {
        int count = 0;
        foreach (Entry entry in _entries.Values)
            if (entry.Compiled is not null)
                count++;
        return count;
    }

    private void EvictLeastRecentlyUsedCompiled()
    {
        JitBlockKey? victim = null;
        long oldest = long.MaxValue;
        foreach (KeyValuePair<JitBlockKey, Entry> pair in _entries)
        {
            if (pair.Value.Compiled is null)
                continue;
            if (pair.Value.LastUsed < oldest)
            {
                oldest = pair.Value.LastUsed;
                victim = pair.Key;
            }
        }
        if (victim is { } key)
            Invalidate(key);
    }

    private static ulong TryComputeRange(IJitMemory memory, uint start, uint endExclusive)
    {
        if (start == 0 || start >= (uint)memory.Size || endExclusive <= start)
            return 0;
        try
        {
            return JitCodeFingerprint.Compute(memory, start, endExclusive);
        }
        catch (Exception)
        {
            return 0;
        }
    }
}
