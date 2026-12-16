using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Besm6.Jit.Contracts;

namespace Besm6.Jit;

/// <summary>Hotness, block-shape and capacity settings for the side JIT cache.</summary>
public sealed class JitCacheOptions
{
    public int CompileThreshold { get; init; } = 1024;
    public int MaxBlockInstructions { get; init; } = JitBlockBuilder.DefaultMaxInstructions;
    public int MaxCachedBlocks { get; init; } = 8192;
    public string Profile { get; init; } = "dubna-core";

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void Validate()
    {
        if (CompileThreshold < 1)
            throw new ArgumentOutOfRangeException(nameof(CompileThreshold));
        if (MaxBlockInstructions < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxBlockInstructions));
        if (MaxCachedBlocks < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxCachedBlocks));
        if (string.IsNullOrEmpty(Profile))
            throw new ArgumentException("Profile must be non-empty.", nameof(Profile));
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
    public long CompileTicks { get; internal set; }
    public double CompileMilliseconds => CompileTicks * 1000.0 / Stopwatch.Frequency;
}

/// <summary>
/// Opt-in side cache: hotness counting, content-addressed validation, explicit
/// write invalidation and safe fallback when the backend cannot compile.
/// It is not referenced by Processor/Runtime.
/// </summary>
public sealed class JitBlockCache
{
    private const int GuestWordCount = 32768;
    private const int BitWordCount = (GuestWordCount + 63) / 64;
    private const int SlotCount = 1 << 16;

    private readonly IJitBackend _backend;
    private readonly JitBlockBuilder _builder;
    private readonly JitCacheOptions _options;
    private readonly Entry?[] _slotEntries = new Entry?[SlotCount];
    private readonly Dictionary<JitBlockKey, Entry> _otherProfileEntries = new();
    private readonly ulong[] _codeWordBits = new ulong[BitWordCount];
    private readonly List<JitBlockKey>?[] _wordBlocks = new List<JitBlockKey>?[GuestWordCount];
    private readonly byte[] _invalidationPenalty = new byte[SlotCount];
    private const int MaxInvalidationPenalty = 3;
    private long _useSequence;
    private int _entryCount;
    private int _compiledCount;

    private sealed class Entry
    {
        public JitBlockKey Key;
        public int Observations;
        public CompiledJitBlock? Compiled;
        public JitBlockPlan? FallbackPlan;
        public bool Registered;
        public bool Unsupported;
        public ulong Fingerprint;
        public uint RangeStart;
        public uint RangeEndExclusive;
        public long LastUsed;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public JitBlockCache(IJitBackend backend, JitCacheOptions? options = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _options = options ?? new JitCacheOptions();
        _options.Validate();
        _builder = new JitBlockBuilder(_options.MaxBlockInstructions);
    }

    public JitCacheOptions Options => _options;
    public JitCacheStats Stats { get; } = new();
    public int EntryCount => _entryCount;

    /// <summary>
    /// Returns a compiled block only when it is present and its code range still
    /// matches the memory content. Silent external writes are detected here.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public bool TryGetCompiled(JitBlockKey key, IJitMemory memory, [NotNullWhen(true)] out CompiledJitBlock? block)
    {
        ArgumentNullException.ThrowIfNull(memory);
        block = null;
        Stats.Lookups++;
        Entry? entry = GetEntry(key);
        if (entry?.Compiled is null)
        {
            Stats.Misses++;
            return false;
        }

        JitBlockPlan plan = entry.Compiled.Plan;
        ulong current = JitCodeFingerprint.Compute(memory, plan.WordStart, plan.WordEndExclusive);
        if (current != plan.Fingerprint)
        {
            RemoveEntry(key);
            Stats.Invalidations++;
            Stats.Misses++;
            return false;
        }

        entry.LastUsed = ++_useSequence;
        Stats.Hits++;
        block = entry.Compiled;
        return true;
    }

    /// <summary>True when this slot is a write-invalidated negative (unsupported) entry.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal bool IsKnownUnsupported(int slot)
    {
        Entry? entry = _slotEntries[slot];
        return entry is not null && entry.Unsupported && entry.Registered;
    }

    /// <summary>
    /// Caches an unsupported instruction at the current PC as a trusted negative entry
    /// registered for write invalidation, avoiding repeated decode/fingerprint work.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal void MarkFallbackUnsupported(JitBlockKey key, IJitMemory memory)
    {
        Entry? entry = GetEntry(key);
        if (entry is null)
        {
            entry = NewEntry(key, key.NormalizedAddress, key.NormalizedAddress + 1);
            SetEntry(key, entry);
        }
        else if (entry.Unsupported)
        {
            return;
        }
        if (entry.Registered)
            UnregisterEntryWords(entry.Key, entry);
        entry.Unsupported = true;
        entry.FallbackPlan = null;
        entry.RangeStart = key.NormalizedAddress;
        entry.RangeEndExclusive = key.NormalizedAddress + 1;
        entry.Fingerprint = TryComputeRange(memory, entry.RangeStart, entry.RangeEndExclusive);
        Stats.Unsupported++;
        // Memory profiles whose code can change without a CoreMemory write observer
        // are revalidated by fingerprint on use; keep them unregistered so a negative
        // entry is never trusted past a silent code change.
        if (IsDefaultProfile(key) && !memory.RequiresFingerprintValidation)
            RegisterEntryWords(entry.Key, entry);
    }

    /// <summary>
    /// Returns (or builds and caches) the decoded straight-line plan used by the
    /// hook's fallback interpreter. Cached plans participate in write invalidation.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal JitBlockPlan? GetFallbackPlan(JitBlockKey key, IJitMemory memory)
    {
        Entry? entry = GetEntry(key);
        if (entry?.FallbackPlan is { } existing)
            return existing;
        JitBlockPlan? plan = _builder.Build(key, memory);
        if (plan is null)
            return null;
        if (entry is null)
        {
            entry = NewEntry(key, plan.WordStart, plan.WordEndExclusive);
            entry.FallbackPlan = plan;
            SetEntry(key, entry);
        }
        else
        {
            if (entry.Registered)
                UnregisterEntryWords(entry.Key, entry);
            entry.RangeStart = plan.WordStart;
            entry.RangeEndExclusive = plan.WordEndExclusive;
            entry.FallbackPlan = plan;
        }
        if (IsDefaultProfile(key))
            RegisterEntryWords(entry.Key, entry);
        return plan;
    }

    /// <summary>
    /// Combined observe + decoded-fallback lookup for the hook's hot miss path.
    /// Avoids a second key lookup and profile string comparison on warming blocks.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal JitObserveOutcome ObserveWithFallbackPlan(
        JitBlockKey key, IJitMemory memory, out JitBlockPlan? fallbackPlan,
        bool registerFallbackPlan = true)
    {
        ArgumentNullException.ThrowIfNull(memory);
        fallbackPlan = null;
        if (!IsDefaultProfile(key))
        {
            JitObserveOutcome other = Observe(key, memory);
            if (other == JitObserveOutcome.Warming)
                fallbackPlan = GetFallbackPlan(key, memory);
            return other;
        }

        Stats.Observations++;
        int slot = SlotOf(key);
        Entry? entry = _slotEntries[slot];
        if (entry is null)
        {
            uint start = key.NormalizedAddress;
            entry = NewEntry(key, start, start + 1);
            SetEntry(key, entry);
        }
        else if (entry.Compiled is not null || entry.Unsupported)
        {
            Stats.Observations--;
            JitObserveOutcome existing = Observe(key, memory);
            if (existing == JitObserveOutcome.Warming)
                fallbackPlan = entry.FallbackPlan;
            return existing;
        }

        entry.Observations++;
        if (entry.Observations < RequiredObservations(slot))
        {
            if (entry.FallbackPlan is { } plan)
            {
                fallbackPlan = plan;
                return JitObserveOutcome.Warming;
            }
            JitBlockPlan? built = _builder.Build(key, memory);
            if (built is null)
                return JitObserveOutcome.Warming;
            if (entry.Registered)
                UnregisterEntryWords(entry.Key, entry);
            entry.RangeStart = built.WordStart;
            entry.RangeEndExclusive = built.WordEndExclusive;
            entry.FallbackPlan = built;
            if (registerFallbackPlan) RegisterEntryWords(entry.Key, entry);
            fallbackPlan = built;
            return JitObserveOutcome.Warming;
        }

        Stats.Observations--;
        return Observe(key, memory);
    }

    /// <summary>Fast JIT store notification: one bitmap check for ordinary data words.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal void InvalidateWordFast(uint word)
    {
        if (word < GuestWordCount && (_codeWordBits[word >> 6] & (1UL << (int)(word & 63))) != 0)
            InvalidateRange(word, 1);
    }

    /// <summary>
    /// Trusted fast lookup for the default profile: one indexed slot access without
    /// constructing a key or comparing profile strings.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public CompiledJitBlock? TryGetCompiledFast(int slot)
    {
        Stats.Lookups++;
        Entry? entry = _slotEntries[slot];
        CompiledJitBlock? compiled = entry?.Compiled;
        if (compiled is null)
        {
            Stats.Misses++;
            return null;
        }
        entry!.LastUsed = ++_useSequence;
        Stats.Hits++;
        return compiled;
    }

    /// <summary>Hot lookup without bookkeeping; the hook aggregates cache counters.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal CompiledJitBlock? TryGetCompiledSilent(int slot) => _slotEntries[slot]?.Compiled;

    /// <summary>
    /// Fast path for callers that maintain an external write notification source
    /// (for example CoreMemory.WriteObserver + InvalidateRange). No content hash
    /// is computed per lookup.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public bool TryGetCompiledTrusted(JitBlockKey key, [NotNullWhen(true)] out CompiledJitBlock? block)
    {
        block = null;
        Stats.Lookups++;
        Entry? entry = GetEntry(key);
        if (entry?.Compiled is null)
        {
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
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public JitObserveOutcome Observe(JitBlockKey key, IJitMemory memory)
    {
        ArgumentNullException.ThrowIfNull(memory);
        Stats.Observations++;

        Entry? entry = GetEntry(key);
        if (entry is null)
        {
            uint start = key.NormalizedAddress;
            entry = NewEntry(key, start, start + 1);
            SetEntry(key, entry);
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
            uint oldStart = existingPlan.WordStart;
            uint oldEnd = existingPlan.WordEndExclusive;
            RemoveEntry(key);
            entry = NewEntry(key, oldStart, oldEnd);
            SetEntry(key, entry);
        }
        else if (entry.Unsupported)
        {
            if (entry.Registered)
                return JitObserveOutcome.Unsupported;
            ulong current = TryComputeRange(memory, entry.RangeStart, entry.RangeEndExclusive);
            if (current == entry.Fingerprint)
                return JitObserveOutcome.Unsupported;
            uint oldStart = entry.RangeStart;
            uint oldEnd = entry.RangeEndExclusive;
            RemoveEntry(key);
            entry = NewEntry(key, oldStart, oldEnd);
            SetEntry(key, entry);
        }

        entry.Observations++;
        if (entry.Observations < RequiredObservations(IsDefaultProfile(key) ? SlotOf(key) : -1))
            return JitObserveOutcome.Warming;

        if (_compiledCount >= _options.MaxCachedBlocks)
            EvictLeastRecentlyUsedCompiled();

        JitBlockPlan? plan = entry.FallbackPlan ?? _builder.Build(key, memory);
        if (plan is null)
        {
            entry.Unsupported = true;
            entry.RangeStart = key.NormalizedAddress;
            entry.RangeEndExclusive = key.NormalizedAddress + 1;
            entry.Fingerprint = TryComputeRange(memory, entry.RangeStart, entry.RangeEndExclusive);
            Stats.Unsupported++;
            return JitObserveOutcome.Unsupported;
        }

        long started = Stopwatch.GetTimestamp();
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
        Stats.CompileTicks += Stopwatch.GetTimestamp() - started;

        if (compiled is null)
        {
            entry.Unsupported = true;
            entry.RangeStart = plan.WordStart;
            entry.RangeEndExclusive = plan.WordEndExclusive;
            entry.Fingerprint = plan.Fingerprint;
            Stats.CompilationFailures++;
            return JitObserveOutcome.CompilationFailed;
        }

        if (entry.Registered)
            UnregisterEntryWords(key, entry);
        entry.Compiled = compiled;
        entry.Unsupported = false;
        entry.RangeStart = plan.WordStart;
        entry.RangeEndExclusive = plan.WordEndExclusive;
        entry.Fingerprint = plan.Fingerprint;
        entry.LastUsed = ++_useSequence;
        RegisterEntryWords(key, entry);
        _compiledCount++;
        Stats.Compilations++;
        return JitObserveOutcome.Compiled;
    }

    /// <summary>Removes one entry, returning true when it existed.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public bool Invalidate(JitBlockKey key)
    {
        if (!RemoveEntry(key))
            return false;
        Stats.Invalidations++;
        return true;
    }

    /// <summary>
    /// Explicit write notification: drops entries whose code range intersects the
    /// written word range. A 32K-word bitmap makes ordinary data writes one branch.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public int InvalidateRange(uint address, int wordCount = 1)
    {
        if (wordCount <= 0)
            wordCount = 1;
        uint start = address & 0x7FFF;
        ulong end = (ulong)start + (ulong)wordCount;
        List<JitBlockKey>? stale = null;
        for (uint word = start; word < end && word < GuestWordCount; word++)
        {
            if ((_codeWordBits[word >> 6] & (1UL << (int)(word & 63))) == 0)
                continue;
            List<JitBlockKey>? blocks = _wordBlocks[word];
            if (blocks is null)
                continue;
            foreach (JitBlockKey key in blocks)
            {
                if (stale is not null && stale.Contains(key))
                    continue;
                Entry? entry = GetEntry(key);
                if (entry is null)
                    continue;
                // The key is registered under this word only when the word belongs
                // to cached code (fallback plan or compiled block).
                (stale ??= new List<JitBlockKey>()).Add(key);
            }
        }
        if (stale is null)
            return 0;
        int count = 0;
        foreach (JitBlockKey key in stale)
        {
            Entry? staleEntry = GetEntry(key);
            bool wasCompiled = staleEntry?.Compiled is not null;
            if (RemoveEntry(key))
            {
                if (wasCompiled && IsDefaultProfile(key))
                {
                    int slot = SlotOf(key);
                    if (_invalidationPenalty[slot] < MaxInvalidationPenalty)
                        _invalidationPenalty[slot]++;
                }
                Stats.Invalidations++;
                count++;
            }
        }
        return count;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public int InvalidateAll()
    {
        int count = _entryCount;
        Array.Clear(_slotEntries);
        Array.Clear(_invalidationPenalty);
        _otherProfileEntries.Clear();
        Array.Clear(_codeWordBits);
        Array.Clear(_wordBlocks);
        _entryCount = 0;
        _compiledCount = 0;
        Stats.Invalidations += count;
        return count;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private int RequiredObservations(int slot)
    {
        int threshold = _options.CompileThreshold;
        if (slot < 0) return threshold;
        int penalty = _invalidationPenalty[slot];
        if (penalty == 0) return threshold;
        int shift = Math.Min(penalty, MaxInvalidationPenalty);
        long scaled = (long)threshold << shift;
        return scaled >= int.MaxValue ? int.MaxValue : (int)scaled;
    }

    private bool IsDefaultProfile(JitBlockKey key) => key.Profile == _options.Profile;

    private static int SlotOf(JitBlockKey key) =>
        (int)((key.NormalizedAddress << 1) | (key.RightHalf ? 1u : 0u));

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private Entry? GetEntry(JitBlockKey key)
    {
        if (IsDefaultProfile(key))
            return _slotEntries[SlotOf(key)];
        return _otherProfileEntries.TryGetValue(key, out Entry? entry) ? entry : null;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void SetEntry(JitBlockKey key, Entry entry)
    {
        entry.Key = key;
        if (IsDefaultProfile(key))
            _slotEntries[SlotOf(key)] = entry;
        else
            _otherProfileEntries[key] = entry;
        _entryCount++;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool RemoveEntry(JitBlockKey key)
    {
        Entry? entry;
        if (IsDefaultProfile(key))
        {
            int slot = SlotOf(key);
            entry = _slotEntries[slot];
            if (entry is null)
                return false;
            _slotEntries[slot] = null;
        }
        else
        {
            if (!_otherProfileEntries.Remove(key, out entry))
                return false;
        }
        _entryCount--;
        UnregisterEntryWords(entry.Key, entry);
        if (entry.Compiled is not null)
            _compiledCount--;
        return true;
    }

    private static Entry NewEntry(JitBlockKey key, uint rangeStart, uint rangeEndExclusive) =>
        new() { Key = key, RangeStart = rangeStart, RangeEndExclusive = rangeEndExclusive };

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void RegisterEntryWords(JitBlockKey key, Entry entry)
    {
        if (entry.Registered || entry.RangeEndExclusive <= entry.RangeStart)
            return;
        RegisterWordRange(key, entry.RangeStart, entry.RangeEndExclusive);
        entry.Registered = true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void RegisterWordRange(JitBlockKey key, uint rangeStart, uint rangeEndExclusive)
    {
        if (rangeEndExclusive <= rangeStart)
            return;
        uint end = Math.Min(rangeEndExclusive, (uint)GuestWordCount);
        for (uint word = rangeStart; word < end; word++)
        {
            List<JitBlockKey>? blocks = _wordBlocks[word];
            if (blocks is null)
            {
                _wordBlocks[word] = blocks = new List<JitBlockKey>(1);
                _codeWordBits[word >> 6] |= 1UL << (int)(word & 63);
            }
            if (!blocks.Contains(key))
                blocks.Add(key);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void UnregisterEntryWords(JitBlockKey key, Entry entry)
    {
        if (!entry.Registered)
            return;
        UnregisterWordRange(key, entry.RangeStart, entry.RangeEndExclusive);
        entry.Registered = false;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void UnregisterWordRange(JitBlockKey key, uint rangeStart, uint rangeEndExclusive)
    {
        if (rangeEndExclusive <= rangeStart)
            return;
        uint end = Math.Min(rangeEndExclusive, (uint)GuestWordCount);
        for (uint word = rangeStart; word < end; word++)
        {
            List<JitBlockKey>? blocks = _wordBlocks[word];
            if (blocks is null)
                continue;
            blocks.RemoveAll(existing => existing.Equals(key));
            if (blocks.Count == 0)
            {
                _wordBlocks[word] = null;
                _codeWordBits[word >> 6] &= ~(1UL << (int)(word & 63));
            }
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void EvictLeastRecentlyUsedCompiled()
    {
        JitBlockKey? victim = null;
        long oldest = long.MaxValue;
        for (int slot = 0; slot < SlotCount; slot++)
        {
            Entry? entry = _slotEntries[slot];
            if (entry?.Compiled is null)
                continue;
            if (entry.LastUsed < oldest)
            {
                oldest = entry.LastUsed;
                victim = entry.Key;
            }
        }
        foreach (KeyValuePair<JitBlockKey, Entry> pair in _otherProfileEntries)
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
