using Besm6.Architecture.Numerics;
using Besm6.Processor.Diagnostics;
using Besm6.Processor.Execution;
using Besm6.Processor.Memory;
using CpuProcessor = global::Besm6.Processor.Cpu.Processor;

namespace Besm6.Jit.Integration;

public sealed class JitProcessorHookStats
{
    public long HookCalls { get; internal set; }
    public long JitBlocksExecuted { get; internal set; }
    public long JitInstructionsExecuted { get; internal set; }
    public long FallbackAttempts { get; internal set; }
    public long WarmingFallbacks { get; internal set; }
    public long UnsupportedFallbacks { get; internal set; }
    public long FailedFallbackAttempts { get; internal set; }
    public long CodeModifiedExits { get; internal set; }
    public long StopExits { get; internal set; }
    public long WatchAborts { get; internal set; }
    public long Exceptions { get; internal set; }
}

/// <summary>
/// Opt-in bridge between Processor's unobserved fast path and the side JIT engine.
/// It exists only when explicitly attached to a hosted Dubna/CoreMemory Processor;
/// the default null hook preserves the reference interpreter path untouched.
/// </summary>
public sealed class JitProcessorHook : IGuestJitHook, IDisposable
{
    private readonly CpuProcessor _processor;
    private readonly CoreMemoryJitMemory _memory;
    private readonly JitBlockCache _cache;
    private readonly JitBlockRunner _runner;
    private readonly JitExecutionContext _context;
    private readonly string _profile;
    private readonly Action<uint, int>? _previousWriteObserver;
    private readonly Action<uint, int> _writeObserver;
    private bool _disposed;

    private JitProcessorHook(CpuProcessor processor, IJitBackend backend, JitCacheOptions options)
    {
        _processor = processor;
        _profile = options.Profile;
        CoreMemory memory = processor.PlainCoreMemory
            ?? throw new InvalidOperationException("Guest JIT requires plain CoreMemory.");
        _memory = new CoreMemoryJitMemory(memory);
        _cache = new JitBlockCache(backend, options);
        _runner = new JitBlockRunner(_cache);
        _context = new JitExecutionContext(_memory);
        _context.MemoryWatchCheck = CheckMemoryWatch;
        _previousWriteObserver = memory.WriteObserver;
        _writeObserver = OnMemoryWrite;
        memory.WriteObserver = _writeObserver;
    }

    public JitProcessorHookStats Stats { get; } = new();
    public JitBlockCache Cache => _cache;
    public JitCacheStats CacheStats => _cache.Stats;
    public JitBlockRunner Runner => _runner;
    public int CacheEntryCount => _cache.EntryCount;

    /// <summary>Attaches a JIT hook to a Processor; caller owns the returned hook and should Dispose it.</summary>
    public static JitProcessorHook Attach(
        CpuProcessor processor,
        JitCacheOptions? options = null,
        IJitBackend? backend = null)
    {
        ArgumentNullException.ThrowIfNull(processor);
        if (processor.Profile != Besm6.Architecture.Machine.ProcessorProfile.Dubna ||
            processor.PlainCoreMemory is null)
            throw new InvalidOperationException("Guest JIT PoC supports the hosted Dubna/CoreMemory profile only.");
        if (processor.GuestJitHook is not null)
            throw new InvalidOperationException("A guest JIT hook is already attached to this Processor.");
        var hook = new JitProcessorHook(
            processor,
            backend ?? new ReflectionEmitBackend(),
            options ?? new JitCacheOptions());
        processor.GuestJitHook = hook;
        return hook;
    }

    public int TryExecute(
        CpuProcessor processor,
        int maxInstructions,
        ref long completed,
        ref ulong tick,
        out bool stopped,
        out bool stopRequested)
    {
        stopped = false;
        stopRequested = false;
        if (_disposed || !ReferenceEquals(processor, _processor) || maxInstructions <= 0)
            return 0;

        Stats.HookCalls++;
        var state = processor.MutableState;
        int executedTotal = 0;
        bool stopAfter = false;
        bool stoppedByStop = false;
        bool captured = false;
        long blocksRun = 0;
        long instructionsRun = 0;
        var accountingSession = processor.InstructionAccounting;
        ProcessorInstructionAccounting? fastAccounting = accountingSession as ProcessorInstructionAccounting;

        while (executedTotal < maxInstructions)
        {
            uint address = (captured ? _context.K : state.K) & 0x7FFF;
            bool rightHalf = captured ? _context.IsRightHalf : state.IsRightHalf;
            if (address == 0)
                break;
            var key = new JitBlockKey(address, rightHalf, _profile);
            if (!_cache.TryGetCompiledTrusted(key, out CompiledJitBlock? block))
            {
                JitObserveOutcome observed = _cache.Observe(key, _memory);
                if (observed != JitObserveOutcome.Compiled ||
                    !_cache.TryGetCompiledTrusted(key, out block))
                {
                    Stats.FallbackAttempts++;
                    if (observed == JitObserveOutcome.Warming) Stats.WarmingFallbacks++;
                    else if (observed == JitObserveOutcome.Unsupported) Stats.UnsupportedFallbacks++;
                    else Stats.FailedFallbackAttempts++;
                    break;
                }
            }

            JitBlockPlan plan = block.Plan;
            int remaining = maxInstructions - executedTotal;
            if (plan.InstructionCount > remaining)
                break;

            if (!captured)
            {
                Capture(processor, _context);
                captured = true;
            }

            JitRunResult result;
            try
            {
                result = _runner.TryRunCompiled(key, block, _context, _memory, remaining);
            }
            catch (DebugWatchAbortException)
            {
                int prefix = _context.CompletedInstructionsInBlock;
                if (prefix > 0)
                {
                    Account(plan, prefix);
                    completed += prefix;
                    tick += (ulong)prefix;
                    executedTotal += prefix;
                    instructionsRun += prefix;
                }
                if (accountingSession is not null && prefix < plan.InstructionCount)
                    accountingSession.Begin(plan.Opcodes[prefix]);
                Stats.WatchAborts++;
                Stats.JitBlocksExecuted += blocksRun;
                Stats.JitInstructionsExecuted += instructionsRun;
                // State was already applied by CheckMemoryWatch before DebugFire.
                throw;
            }
            catch (Exception)
            {
                int prefix = _context.CompletedInstructionsInBlock;
                if (prefix > 0)
                {
                    Account(plan, prefix);
                    completed += prefix;
                    tick += (ulong)prefix;
                    executedTotal += prefix;
                    instructionsRun += prefix;
                }
                if (accountingSession is not null && prefix < plan.InstructionCount)
                    accountingSession.Begin(plan.Opcodes[prefix]);
                Stats.Exceptions++;
                Stats.JitBlocksExecuted += blocksRun;
                Stats.JitInstructionsExecuted += instructionsRun;
                Apply(_context, processor);
                throw;
            }

            int done = result.InstructionsCompleted;
            if (done <= 0)
                break;

            Account(plan, done);
            executedTotal += done;
            completed += done;
            tick += (ulong)done;
            blocksRun++;
            instructionsRun += done;

            if (result.Outcome == JitRunOutcome.Stopped)
            {
                stoppedByStop = true;
                Stats.StopExits++;
                break;
            }
            if (result.Outcome == JitRunOutcome.CodeModified)
            {
                Stats.CodeModifiedExits++;
                break;
            }
            if (result.Outcome != JitRunOutcome.Exited)
                break;

            if (processor.UnobservedBlockStop?.Invoke(tick) == true)
            {
                stopAfter = true;
                break;
            }
            if (fastAccounting is not null ? fastAccounting.AtCycleLimit
                : accountingSession?.AtCycleLimit == true)
            {
                stopAfter = true;
                break;
            }
        }

        Stats.JitBlocksExecuted += blocksRun;
        Stats.JitInstructionsExecuted += instructionsRun;
        if (captured && (executedTotal > 0 || stoppedByStop))
            Apply(_context, processor);
        stopped = stoppedByStop;
        stopRequested = stopAfter;
        return executedTotal;
    }

    private void Account(JitBlockPlan plan, int done)
    {
        var session = _processor.InstructionAccounting;
        if (session is null)
            return;
        if (session is ProcessorInstructionAccounting processorAccounting)
        {
            processorAccounting.AccountInstructions(plan.Opcodes, done);
            return;
        }
        for (int index = 0; index < done; index++)
        {
            session.Begin(plan.Opcodes[index]);
            session.Complete();
        }
    }

    private void OnMemoryWrite(uint address, int wordCount)
    {
        _cache.InvalidateRange(address, wordCount);
    }

    private void CheckMemoryWatch(uint address, int mode)
    {
        Apply(_context, _processor);
        if (_processor.DebugCheckMemory(address, (uint)mode))
            throw new DebugWatchAbortException();
    }

    private static void Capture(CpuProcessor processor, JitExecutionContext context)
    {
        var state = processor.MutableState;
        context.K = state.K;
        context.A = state.A.Value;
        context.Y = state.Y.Value;
        for (int index = 0; index < 16; index++)
            context.M[index] = state.M[index];
        context.R = state.R;
        context.C = state.C;
        context.CActive = state.CActive;
        context.IsRightHalf = state.IsRightHalf;
        context.EffectiveAddress = state.EffectiveAddress;
        context.StackCorrection = state.StackCorrection;
        context.InterceptCount = state.InterceptCount;
        context.InterceptAddress = state.InterceptAddress;
        var debug = state.DebugState;
        bool watchActive = debug.DebugMemoryArmed && !debug.DebugWatchSuppressed;
        context.WatchedLoadAddress = watchActive && debug.DebugMemoryMode == 2
            ? debug.DebugMemoryAddress & 0x7FFF : uint.MaxValue;
        context.WatchedStoreAddress = watchActive && debug.DebugMemoryMode == 1
            ? debug.DebugMemoryAddress & 0x7FFF : uint.MaxValue;
        context.CompletedInstructionsInBlock = 0;
        context.Stopped = false;
        context.CodeModified = false;
    }

    private static void Apply(JitExecutionContext context, CpuProcessor processor)
    {
        var state = processor.MutableState;
        state.K = context.K;
        state.A = Word48.FromInt48(context.A);
        state.Y = Word48.FromInt48(context.Y);
        for (int index = 0; index < 16; index++)
            state.M[index] = context.M[index];
        state.R = context.R;
        state.C = context.C;
        state.CActive = context.CActive;
        state.IsRightHalf = context.IsRightHalf;
        state.EffectiveAddress = context.EffectiveAddress;
        state.StackCorrection = context.StackCorrection;
        state.InterceptCount = context.InterceptCount;
        state.InterceptAddress = context.InterceptAddress;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (ReferenceEquals(_processor.GuestJitHook, this))
            _processor.GuestJitHook = null;
        if (_processor.PlainCoreMemory is { } memory &&
            ReferenceEquals(memory.WriteObserver, _writeObserver))
            memory.WriteObserver = _previousWriteObserver;
    }
}
