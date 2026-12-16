using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Diagnostics;
using Besm6.Processor.Execution;
using Besm6.Processor.Memory;
using CpuProcessor = global::Besm6.Processor.Cpu.Processor;
using Besm6.Jit.Contracts;
using Besm6.Jit.Emit;
using Besm6.Jit.Memory;
using Besm6.Processor.Contracts;

namespace Besm6.Jit.Integration;

public sealed class JitProcessorHookStats
{
    public long HookCalls { get; internal set; }
    public long JitBlocksExecuted { get; internal set; }
    public long JitInstructionsExecuted { get; internal set; }
    public long FallbackBlocksExecuted { get; internal set; }
    public long FallbackInstructionsExecuted { get; internal set; }
    public long FallbackAttempts { get; internal set; }
    public long WarmingFallbacks { get; internal set; }
    public long UnsupportedFallbacks { get; internal set; }
    public long FailedFallbackAttempts { get; internal set; }
    public long CodeModifiedExits { get; internal set; }
    public long StopExits { get; internal set; }
    public long WatchAborts { get; internal set; }
    public long PrivilegedFallbacks { get; internal set; }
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
    private readonly IJitMemory _memory;
    private readonly JitBlockCache _cache;
    private readonly JitBlockRunner _runner;
    private readonly JitExecutionContext _context;
    private readonly string _profile;
    private readonly ISupervisorControl? _supervisor;
    private readonly bool _fingerprintValidation;
    private readonly Action<uint, int>? _previousWriteObserver;
    private readonly Action<uint, int> _writeObserver;
    private bool _contextAuthoritative;
    private bool _disposed;
    private int _hardwareChainCooldown;

    private JitProcessorHook(CpuProcessor processor, IJitBackend backend, JitCacheOptions options)
    {
        _processor = processor;
        _profile = options.Profile;
        _supervisor = processor.Supervisor;
        _memory = CreateMemory(processor);
        _fingerprintValidation = _memory.RequiresFingerprintValidation;
        _cache = new JitBlockCache(backend, options);
        _runner = new JitBlockRunner(_cache);
        _context = new JitExecutionContext(_memory);
        _context.MemoryWatchCheck = CheckMemoryWatch;
        _context.Cache = _cache;
        _context.InstructionCompleted = _supervisor is null
            ? null : new Action(_supervisor.CompletedInstruction);
        if (processor.PlainCoreMemory is { } coreMemory)
        {
            _previousWriteObserver = coreMemory.WriteObserver;
            _writeObserver = OnMemoryWrite;
            coreMemory.WriteObserver = _writeObserver;
        }
        else
        {
            _writeObserver = OnMemoryWrite;
        }
    }

    private static IJitMemory CreateMemory(CpuProcessor processor)
    {
        if (processor.PlainCoreMemory is { } core)
            return new CoreMemoryJitMemory(core);
        IOperandMemory operand = processor.OperandMemory;
        if (operand is BufferedMemoryBackend buffered)
            return new BufferedMemoryJitMemory(buffered);
        if (operand is MappedMemoryBackend mapped)
            return new MappedMemoryJitMemory(mapped, processor.Supervisor is not null,
                processor.HostedSupervisorCommandPublication);
        return new ProcessorMemoryJitMemory(operand, processor.InstructionMemory);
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
        if (processor.GuestJitHook is not null)
            throw new InvalidOperationException("A guest JIT hook is already attached to this Processor.");
        var hook = new JitProcessorHook(
            processor,
            backend ?? new ReflectionEmitBackend(),
            options ?? new JitCacheOptions());
        processor.GuestJitHook = hook;
        return hook;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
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

        if (_supervisor is not null && SupervisorMustStep(processor))
        {
            if (_contextAuthoritative)
            {
                Apply(_context, processor);
                _contextAuthoritative = false;
            }
            return 0;
        }

        Stats.HookCalls++;
        var state = processor.MutableState;
        int executedTotal = 0;
        bool stopAfter = false;
        bool supervisorFailureHandled = false;
        bool stoppedByStop = false;
        bool captured = _contextAuthoritative;
        long blocksRun = 0;
        long instructionsRun = 0;
        long lookups = 0;
        long hits = 0;
        long misses = 0;
        var accountingSession = processor.InstructionAccounting;
        ProcessorInstructionAccounting? fastAccounting = accountingSession as ProcessorInstructionAccounting;
        bool checkCycleLimit = accountingSession is not null &&
            accountingSession.CycleLimit != long.MaxValue;
        var unobservedStop = processor.UnobservedBlockStop;

        while (executedTotal < maxInstructions)
        {
            uint address = (captured ? _context.K : state.K) & 0x7FFF;
            bool rightHalf = captured ? _context.IsRightHalf : state.IsRightHalf;
            if (address == 0)
                break;
            int slot = (int)((address << 1) | (rightHalf ? 1u : 0u));
            lookups++;
            CompiledJitBlock? block = _cache.TryGetCompiledSilent(slot);
            if (block is not null)
            {
                if (!ValidatePlan(block.Plan))
                    continue;
                hits++;
            }
            else
            {
                misses++;
                if (_cache.IsKnownUnsupported(slot))
                {
                    Stats.FallbackAttempts++;
                    Stats.UnsupportedFallbacks++;
                    break;
                }
                var key = new JitBlockKey(address, rightHalf, _profile);
                JitObserveOutcome observed = _cache.ObserveWithFallbackPlan(
                    key, _memory, out JitBlockPlan? fallbackPlan);
                if (observed == JitObserveOutcome.Compiled)
                {
                    lookups++;
                    block = _cache.TryGetCompiledSilent(slot);
                    if (block is not null && ValidatePlan(block.Plan))
                        hits++;
                    else if (block is null)
                        misses++;
                    else
                        continue;
                }
                if (block is null)
                {
                    if (observed == JitObserveOutcome.Warming)
                    {
                        if (fallbackPlan is not null)
                        {
                            if (!ValidatePlan(fallbackPlan))
                                continue;
                            Stats.FallbackAttempts++;
                            Stats.WarmingFallbacks++;
                            if (!captured)
                            {
                                Capture(processor, _context);
                                captured = true;
                                _contextAuthoritative = true;
                            }

                            int fallbackExitCode;
                            try
                            {
                                fallbackExitCode = ExecuteFallbackBlock(
                                    fallbackPlan, maxInstructions - executedTotal);
                            }
                            catch (DebugWatchAbortException)
                            {
                                int prefix = _context.CompletedInstructionsInBlock;
                                if (prefix > 0)
                                {
                                    Account(fallbackPlan, prefix);
                                    completed += prefix;
                                    tick += (ulong)prefix;
                                    executedTotal += prefix;
                                }
                                if (accountingSession is not null && prefix < fallbackPlan.InstructionCount &&
                                    (!fallbackPlan.ExplicitInstructionFetches || _context.InstructionStarted))
                                    accountingSession.Begin(fallbackPlan.Opcodes[prefix]);
                                Stats.WatchAborts++;
                                _contextAuthoritative = false;
                                throw;
                            }
                            catch (JitInstructionMismatchException)
                            {
                                int prefix = _context.CompletedInstructionsInBlock;
                                if (prefix > 0)
                                {
                                    Account(fallbackPlan, prefix);
                                    completed += prefix;
                                    tick += (ulong)prefix;
                                    executedTotal += prefix;
                                }
                                InvalidatePlan(fallbackPlan);
                                Apply(_context, processor);
                                _contextAuthoritative = false;
                                break;
                            }
                            catch (Exception exception)
                                when (_supervisor is not null &&
                                      CpuProcessor.IsSupervisorGuestFailureForJit(exception))
                            {
                                int prefix = _context.CompletedInstructionsInBlock;
                                if (prefix > 0)
                                {
                                    Account(fallbackPlan, prefix);
                                    completed += prefix;
                                    tick += (ulong)prefix;
                                    executedTotal += prefix;
                                }
                                if (prefix > 0)
                                {
                                    Stats.FallbackBlocksExecuted++;
                                    Stats.FallbackInstructionsExecuted += prefix;
                                }
                                HandleSupervisorFailure(processor, fallbackPlan, prefix, exception);
                                supervisorFailureHandled = true;
                                break;
                            }
                            catch (Exception)
                            {
                                int prefix = _context.CompletedInstructionsInBlock;
                                if (prefix > 0)
                                {
                                    Account(fallbackPlan, prefix);
                                    completed += prefix;
                                    tick += (ulong)prefix;
                                    executedTotal += prefix;
                                }
                                if (accountingSession is not null && prefix < fallbackPlan.InstructionCount &&
                                    (!fallbackPlan.ExplicitInstructionFetches || _context.InstructionStarted))
                                    accountingSession.Begin(fallbackPlan.Opcodes[prefix]);
                                Stats.Exceptions++;
                                Apply(_context, processor);
                                _contextAuthoritative = false;
                                throw;
                            }

                            int fallbackDone = _context.CompletedInstructionsInBlock;
                            if (fallbackDone <= 0)
                                break;
                            var fallbackOutcome = (JitBlockExit)fallbackExitCode;
                            if (fallbackOutcome == JitBlockExit.CodeModified)
                            {
                                _cache.InvalidateRange(
                                    fallbackPlan.WordStart,
                                    (int)(fallbackPlan.WordEndExclusive - fallbackPlan.WordStart));
                            }
                            if (fastAccounting is not null)
                            {
                                if (fallbackDone == fallbackPlan.InstructionCount)
                                {
                                    if (fallbackPlan.CachedAccountingSession != fastAccounting)
                                    {
                                        fallbackPlan.CachedTotalCycles = fastAccounting.ComputeCycles(fallbackPlan.Opcodes);
                                        fallbackPlan.CachedAccountingSession = fastAccounting;
                                    }
                                    fastAccounting.AccountBlock(fallbackDone, fallbackPlan.CachedTotalCycles);
                                }
                                else
                                {
                                    fastAccounting.AccountInstructions(fallbackPlan.Opcodes, fallbackDone);
                                }
                            }
                            else if (accountingSession is not null)
                            {
                                Account(fallbackPlan, fallbackDone);
                            }
                            executedTotal += fallbackDone;
                            completed += fallbackDone;
                            tick += (ulong)fallbackDone;
                            if (_supervisor is not null)
                                processor.LastStepCompleted = true;
                            Stats.FallbackBlocksExecuted++;
                            Stats.FallbackInstructionsExecuted += fallbackDone;

                            if (fallbackOutcome == JitBlockExit.Stopped)
                            {
                                stoppedByStop = true;
                                Stats.StopExits++;
                                break;
                            }
                            if (fallbackOutcome == JitBlockExit.CodeModified)
                            {
                                Stats.CodeModifiedExits++;
                                break;
                            }
                            if (fallbackOutcome != JitBlockExit.Exited)
                                break;
                            if (unobservedStop?.Invoke(tick) == true)
                            {
                                stopAfter = true;
                                break;
                            }
                            if (checkCycleLimit && accountingSession!.AtCycleLimit)
                            {
                                stopAfter = true;
                                break;
                            }
                            continue;
                        }
                        _cache.MarkFallbackUnsupported(key, _memory);
                        observed = JitObserveOutcome.Unsupported;
                    }
                    Stats.FallbackAttempts++;
                    if (observed == JitObserveOutcome.Warming) Stats.WarmingFallbacks++;
                    else if (observed == JitObserveOutcome.Unsupported) Stats.UnsupportedFallbacks++;
                    else Stats.FailedFallbackAttempts++;
                    break;
                }
            }

            int remaining = maxInstructions - executedTotal;
            JitBlockPlan plan = block.Plan;
            if (plan.InstructionCount > remaining)
            {
                // The remaining batch budget is shorter than this compiled block:
                // execute the prefix through the decoded fallback path so the batch
                // finishes without bouncing through the processor interpreter.
                if (!captured)
                {
                    Capture(processor, _context);
                    captured = true;
                    _contextAuthoritative = true;
                }
                int prefixExitCode;
                try
                {
                    prefixExitCode = ExecuteFallbackBlock(plan, remaining);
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
                    }
                    if (accountingSession is not null && prefix < plan.InstructionCount &&
                        (!plan.ExplicitInstructionFetches || _context.InstructionStarted))
                        accountingSession.Begin(plan.Opcodes[prefix]);
                    Stats.WatchAborts++;
                    _contextAuthoritative = false;
                    throw;
                }
                catch (JitInstructionMismatchException)
                {
                    int prefix = _context.CompletedInstructionsInBlock;
                    if (prefix > 0)
                    {
                        Account(plan, prefix);
                        completed += prefix;
                        tick += (ulong)prefix;
                        executedTotal += prefix;
                    }
                    InvalidatePlan(plan);
                    Apply(_context, processor);
                    _contextAuthoritative = false;
                    break;
                }
                catch (Exception exception)
                    when (_supervisor is not null &&
                          CpuProcessor.IsSupervisorGuestFailureForJit(exception))
                {
                    int prefix = _context.CompletedInstructionsInBlock;
                    if (prefix > 0)
                    {
                        Account(plan, prefix);
                        completed += prefix;
                        tick += (ulong)prefix;
                        executedTotal += prefix;
                    }
                    if (prefix > 0)
                    {
                        Stats.FallbackBlocksExecuted++;
                        Stats.FallbackInstructionsExecuted += prefix;
                    }
                    HandleSupervisorFailure(processor, plan, prefix, exception);
                    supervisorFailureHandled = true;
                    break;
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
                    }
                    if (accountingSession is not null && prefix < plan.InstructionCount &&
                        (!plan.ExplicitInstructionFetches || _context.InstructionStarted))
                        accountingSession.Begin(plan.Opcodes[prefix]);
                    Stats.Exceptions++;
                    Apply(_context, processor);
                    _contextAuthoritative = false;
                    throw;
                }
                int prefixDone = _context.CompletedInstructionsInBlock;
                if (prefixDone <= 0)
                    break;
                var prefixOutcome = (JitBlockExit)prefixExitCode;
                if (prefixOutcome == JitBlockExit.CodeModified)
                {
                    _cache.InvalidateRange(plan.WordStart, (int)(plan.WordEndExclusive - plan.WordStart));
                }
                Account(plan, prefixDone);
                executedTotal += prefixDone;
                completed += prefixDone;
                tick += (ulong)prefixDone;
                if (_supervisor is not null)
                    processor.LastStepCompleted = true;
                Stats.FallbackBlocksExecuted++;
                Stats.FallbackInstructionsExecuted += prefixDone;
                if (prefixOutcome == JitBlockExit.Stopped)
                {
                    stoppedByStop = true;
                    Stats.StopExits++;
                    break;
                }
                if (prefixOutcome == JitBlockExit.CodeModified)
                {
                    Stats.CodeModifiedExits++;
                    break;
                }
                if (prefixOutcome != JitBlockExit.Exited)
                    break;
                continue;
            }

            if (!captured)
            {
                Capture(processor, _context);
                captured = true;
                _contextAuthoritative = true;
            }

            _context.PrepareHookBlock(plan);
            int exitCode;
            try
            {
                exitCode = block.Delegate(_context, remaining);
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
                _contextAuthoritative = false;
                throw;
            }
            catch (JitInstructionMismatchException)
            {
                int prefix = _context.CompletedInstructionsInBlock;
                if (prefix > 0)
                {
                    Account(plan, prefix);
                    completed += prefix;
                    tick += (ulong)prefix;
                    executedTotal += prefix;
                    instructionsRun += prefix;
                    blocksRun++;
                }
                InvalidatePlan(plan);
                Apply(_context, processor);
                _contextAuthoritative = false;
                break;
            }
            catch (Exception exception)
                when (_supervisor is not null &&
                      CpuProcessor.IsSupervisorGuestFailureForJit(exception))
            {
                int prefix = _context.CompletedInstructionsInBlock;
                if (prefix > 0)
                {
                    Account(plan, prefix);
                    completed += prefix;
                    tick += (ulong)prefix;
                    executedTotal += prefix;
                    instructionsRun += prefix;
                    blocksRun++;
                }
                HandleSupervisorFailure(processor, plan, prefix, exception);
                supervisorFailureHandled = true;
                break;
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
                if (accountingSession is not null && prefix < plan.InstructionCount &&
                    (!plan.ExplicitInstructionFetches || _context.InstructionStarted))
                    accountingSession.Begin(plan.Opcodes[prefix]);
                Stats.Exceptions++;
                Stats.JitBlocksExecuted += blocksRun;
                Stats.JitInstructionsExecuted += instructionsRun;
                Apply(_context, processor);
                _contextAuthoritative = false;
                throw;
            }

            int done = _context.CompletedInstructionsInBlock;
            if (done <= 0)
                break;

            var outcome = (JitBlockExit)exitCode;
            if (outcome == JitBlockExit.CodeModified)
                _cache.InvalidateRange(plan.WordStart, (int)(plan.WordEndExclusive - plan.WordStart));

            if (fastAccounting is not null)
            {
                if (done == plan.InstructionCount)
                {
                    if (plan.CachedAccountingSession != fastAccounting)
                    {
                        plan.CachedTotalCycles = fastAccounting.ComputeCycles(plan.Opcodes);
                        plan.CachedAccountingSession = fastAccounting;
                    }
                    fastAccounting.AccountBlock(done, plan.CachedTotalCycles);
                }
                else
                {
                    fastAccounting.AccountInstructions(plan.Opcodes, done);
                }
            }
            else if (accountingSession is not null)
            {
                Account(plan, done);
            }
            executedTotal += done;
            completed += done;
            tick += (ulong)done;
            if (_supervisor is not null)
                processor.LastStepCompleted = true;
            blocksRun++;
            instructionsRun += done;

            if (outcome == JitBlockExit.Stopped)
            {
                stoppedByStop = true;
                Stats.StopExits++;
                break;
            }
            if (outcome == JitBlockExit.CodeModified)
            {
                Stats.CodeModifiedExits++;
                break;
            }
            if (outcome != JitBlockExit.Exited)
                break;

            if (unobservedStop?.Invoke(tick) == true)
            {
                stopAfter = true;
                break;
            }
            if (checkCycleLimit && accountingSession!.AtCycleLimit)
            {
                stopAfter = true;
                break;
            }
        }

        CacheStats.Lookups += lookups;
        CacheStats.Hits += hits;
        CacheStats.Misses += misses;
        Stats.JitBlocksExecuted += blocksRun;
        Stats.JitInstructionsExecuted += instructionsRun;
        bool continueInHook = executedTotal > 0 && executedTotal < maxInstructions &&
            !stoppedByStop && !stopAfter && !supervisorFailureHandled;
        if (continueInHook)
        {
            // The instruction executor immediately re-enters the hook; keep the
            // authoritative state in the context and avoid a copy round-trip.
            _contextAuthoritative = true;
        }
        else
        {
            if (_contextAuthoritative)
                Apply(_context, processor);
            _contextAuthoritative = false;
        }
        stopped = stoppedByStop;
        stopRequested = stopAfter || supervisorFailureHandled;
        return executedTotal;
    }


    private static bool SupervisorMustStep(CpuProcessor processor)
    {
        ISupervisorControl supervisor = processor.Supervisor!;
        if (supervisor.Mode != SupervisorMode.Mathematical)
            return true;
        return supervisor.Io is { } io &&
            (io.PendingExternalInterrupts != 0 || io.PendingPeripheralInterrupt) &&
            (supervisor.Status.Flags & ControlUnitFlags.ExternalInterruptsBlocked) == 0;
    }

    private bool ValidatePlan(JitBlockPlan plan)
    {
        if (!_fingerprintValidation)
            return true;
        if (JitCodeFingerprint.Compute(_memory, plan.WordStart, plan.WordEndExclusive) == plan.Fingerprint)
            return true;
        InvalidatePlan(plan);
        return false;
    }

    private void InvalidatePlan(JitBlockPlan plan) =>
        _cache.InvalidateRange(plan.WordStart, (int)(plan.WordEndExclusive - plan.WordStart));

    private void HandleSupervisorFailure(
        CpuProcessor processor, JitBlockPlan plan, int prefix, Exception exception)
    {
        int index = prefix < plan.InstructionCount ? prefix : plan.InstructionCount - 1;
        JitInstruction failing = plan.Instructions[index];
        Apply(_context, processor);
        processor.MutableState.RawInstruction = failing.RawHalf;
        _contextAuthoritative = false;
        processor.HandleSupervisorFailureForJit(exception, failing.WordAddress, failing.RightHalf);
    }

    public void SyncState(CpuProcessor processor)
    {
        if (_disposed || !ReferenceEquals(processor, _processor) || !_contextAuthoritative)
            return;
        Apply(_context, _processor);
        _contextAuthoritative = false;
    }

    /// <summary>
    /// Hardware timing models keep their own staged calendar; this lookup resolves
    /// either a validated compiled block or the decoded block plan used by the
    /// non-exception transaction fallback before native compilation.
    /// </summary>
    public bool TryGetHardwareBlock(CpuProcessor processor, out CompiledJitBlock? block) =>
        TryGetHardwareBlock(processor, out block, out _);

    /// <summary>Resolves a compiled block or a validated decoded fallback plan.</summary>
    public bool TryGetHardwareBlock(CpuProcessor processor, out CompiledJitBlock? block,
        out JitBlockPlan? fallbackPlan)
    {
        block = null;
        fallbackPlan = null;
        if (_disposed || !ReferenceEquals(processor, _processor))
            return false;
        SyncState(processor);
        Stats.HookCalls++;
        var state = processor.MutableState;
        uint address = state.K & 0x7FFF;
        if (address == 0)
            return false;
        return TryResolveHardwareBlock(address, state.IsRightHalf, out block, out fallbackPlan);
    }

    private bool TryResolveHardwareBlock(uint address, bool rightHalf,
        out CompiledJitBlock? block, out JitBlockPlan? fallbackPlan)
    {
        block = null;
        fallbackPlan = null;
        if (address == 0)
            return false;
        int slot = (int)((address << 1) | (rightHalf ? 1u : 0u));
        CompiledJitBlock? existing = _cache.TryGetCompiledSilent(slot);
        if (existing is not null)
        {
            if (!ValidatePlan(existing.Plan))
                return false;
            block = existing;
            return true;
        }
        var key = new JitBlockKey(address, rightHalf, _profile);
        JitObserveOutcome observed = _cache.ObserveWithFallbackPlan(
            key, _memory, out JitBlockPlan? plan, registerFallbackPlan: false);
        if (observed == JitObserveOutcome.Compiled)
        {
            CompiledJitBlock? compiled = _cache.TryGetCompiledSilent(slot);
            if (compiled is null || !ValidatePlan(compiled.Plan))
                return false;
            block = compiled;
            return true;
        }
        if (plan is not null)
        {
            if (!_fingerprintValidation ||
                JitCodeFingerprint.Compute(_memory, plan.WordStart, plan.WordEndExclusive) == plan.Fingerprint)
            {
                fallbackPlan = plan;
                return true;
            }
            _cache.Invalidate(key);
            return false;
        }
        return false;
    }

    private const int MaxHardwareChainBlocks = 128;

    /// <summary>
    /// Executes a bounded chain of compiled or decoded blocks over one hardware
    /// timing transaction. The context remains authoritative between blocks and
    /// is applied to the Processor only when the whole chain succeeds.
    /// </summary>
    public bool TryExecuteHardwareChain(
        CpuProcessor processor,
        IJitMemory hardwareMemory,
        int maxInstructions,
        Func<JitBlockPlan, bool> approvePlan,
        Func<JitExecutionContext, JitInstruction, bool> stopAfterBlock,
        out int executedInstructions,
        out JitInstruction lastInstruction,
        out bool stopped)
    {
        executedInstructions = 0;
        lastInstruction = default;
        stopped = false;
        ArgumentNullException.ThrowIfNull(hardwareMemory);
        ArgumentNullException.ThrowIfNull(approvePlan);
        ArgumentNullException.ThrowIfNull(stopAfterBlock);
        if (maxInstructions <= 0 || _disposed || !ReferenceEquals(processor, _processor))
            return false;
        SyncState(processor);
        Capture(processor, _context);
        IJitMemory previousMemory = _context.Memory;
        Action? previousHardwareCallback = _context.HardwareInstructionCompleted;
        Action? previousSupervisorCallback = _context.InstructionCompleted;
        bool previousPrivileged = _context.SupervisorPrivileged;
        _context.Memory = hardwareMemory;
        _context.HardwareInstructionCompleted =
            (hardwareMemory as IHardwareJitMemory)?.HardwareInstructionCompleted;
        _context.SupervisorPrivileged = _supervisor is not null &&
            _supervisor.Mode != SupervisorMode.Mathematical;
        _context.InstructionCompleted = null;
        int total = 0;
        long blocksRun = 0, instructionsRun = 0, fallbackBlocksRun = 0, fallbackInstructionsRun = 0;
        long stopExits = 0, codeModifiedExits = 0;
        bool stoppedByStop = false;
        int chainLimit = MaxHardwareChainBlocks;
        if (_hardwareChainCooldown > 0)
        {
            _hardwareChainCooldown--;
            chainLimit = 1;
        }
        try
        {
            for (int chainBlock = 0; chainBlock < chainLimit && total < maxInstructions; chainBlock++)
            {
                uint address = _context.K & 0x7FFF;
                if (address == 0)
                    break;
                if (!TryResolveHardwareBlock(address, _context.IsRightHalf,
                        out CompiledJitBlock? block, out JitBlockPlan? fallbackPlan))
                    break;
                JitBlockPlan plan = block?.Plan ?? fallbackPlan!;
                if (plan.InstructionCount == 0 || plan.InstructionCount > maxInstructions - total)
                    break;
                if (!approvePlan(plan))
                    break;
                int exitCode;
                int done;
                try
                {
                    if (block is not null)
                    {
                        _context.PrepareHookBlock(plan);
                        exitCode = block.Delegate(_context, plan.InstructionCount);
                    }
                    else
                    {
                        exitCode = ExecuteFallbackBlock(plan, plan.InstructionCount);
                    }
                    done = _context.CompletedInstructionsInBlock;
                }
                catch (JitInstructionMismatchException)
                {
                    _cache.InvalidateRange(plan.WordStart, (int)(plan.WordEndExclusive - plan.WordStart));
                    Stats.Exceptions++;
                    _hardwareChainCooldown = 256;
                    return false;
                }
                catch (Exception)
                {
                    Stats.Exceptions++;
                    _hardwareChainCooldown = 256;
                    return false;
                }
                var outcome = (JitBlockExit)exitCode;
                bool blockEnded = _context.BlockEnded;
                if (outcome == JitBlockExit.Aborted)
                {
                    Stats.PrivilegedFallbacks++;
                    _hardwareChainCooldown = 256;
                    return false;
                }
                if (done <= 0)
                    return false;
                if (outcome == JitBlockExit.CodeModified)
                    _cache.InvalidateRange(plan.WordStart, (int)(plan.WordEndExclusive - plan.WordStart));
                total += done;
                lastInstruction = plan.Instructions[done - 1];
                if (block is not null)
                {
                    blocksRun++;
                    instructionsRun += done;
                }
                else
                {
                    fallbackBlocksRun++;
                    fallbackInstructionsRun += done;
                }
                if (outcome == JitBlockExit.Stopped)
                {
                    stoppedByStop = true;
                    stopExits++;
                    break;
                }
                if (outcome == JitBlockExit.CodeModified)
                {
                    codeModifiedExits++;
                    break;
                }
                if (outcome != JitBlockExit.Exited)
                    break;
                if (blockEnded || stopAfterBlock(_context, lastInstruction))
                    break;
            }
            if (total <= 0)
                return false;
            Apply(_context, processor);
            processor.LastStepCompleted = true;
            _contextAuthoritative = false;
            if (previousSupervisorCallback is not null)
            {
                for (int index = 0; index < total; index++)
                    previousSupervisorCallback();
            }
            Stats.JitBlocksExecuted += blocksRun;
            Stats.JitInstructionsExecuted += instructionsRun;
            Stats.FallbackBlocksExecuted += fallbackBlocksRun;
            Stats.FallbackInstructionsExecuted += fallbackInstructionsRun;
            Stats.StopExits += stopExits;
            Stats.CodeModifiedExits += codeModifiedExits;
            executedInstructions = total;
            stopped = stoppedByStop;
            return true;
        }
        finally
        {
            _context.Memory = previousMemory;
            _context.HardwareInstructionCompleted = previousHardwareCallback;
            _context.InstructionCompleted = previousSupervisorCallback;
            _context.SupervisorPrivileged = previousPrivileged;
        }
    }

    /// <summary>
    /// Runs one compiled block over a hardware timing adapter. On any guest or
    /// memory exception the context is discarded; the caller restores its shadow
    /// buffers/time and lets the reference hardware step handle the instruction.
    /// </summary>
    public bool TryExecuteHardwareBlock(
        CpuProcessor processor,
        CompiledJitBlock block,
        IJitMemory hardwareMemory,
        out int executedInstructions,
        out JitInstruction lastInstruction,
        out bool stopped)
    {
        executedInstructions = 0;
        lastInstruction = default;
        stopped = false;
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(hardwareMemory);
        if (_disposed || !ReferenceEquals(processor, _processor))
            return false;
        SyncState(processor);
        Capture(processor, _context);
        JitBlockPlan plan = block.Plan;
        IJitMemory previousMemory = _context.Memory;
        Action? previousHardwareCallback = _context.HardwareInstructionCompleted;
        Action? previousSupervisorCallback = _context.InstructionCompleted;
        bool previousPrivileged = _context.SupervisorPrivileged;
        _context.Memory = hardwareMemory;
        _context.HardwareInstructionCompleted =
            (hardwareMemory as IHardwareJitMemory)?.HardwareInstructionCompleted;
        _context.SupervisorPrivileged = _supervisor is not null &&
            _supervisor.Mode != SupervisorMode.Mathematical;
        // Keep the real supervisor untouched until the shadow block commits.
        _context.InstructionCompleted = null;
        try
        {
            _context.PrepareHookBlock(plan);
            int exitCode;
            try
            {
                exitCode = block.Delegate(_context, plan.InstructionCount);
            }
            catch (JitInstructionMismatchException)
            {
                _cache.InvalidateRange(plan.WordStart, (int)(plan.WordEndExclusive - plan.WordStart));
                Stats.Exceptions++;
                return false;
            }
            catch (Exception)
            {
                Stats.Exceptions++;
                return false;
            }
            var outcome = (JitBlockExit)exitCode;
            if (outcome == JitBlockExit.Aborted)
            {
                Stats.PrivilegedFallbacks++;
                return false;
            }
            int done = _context.CompletedInstructionsInBlock;
            if (done <= 0)
                return false;
            if (outcome == JitBlockExit.CodeModified)
                _cache.InvalidateRange(plan.WordStart, (int)(plan.WordEndExclusive - plan.WordStart));
            Apply(_context, processor);
            processor.LastStepCompleted = true;
            _contextAuthoritative = false;
            if (previousSupervisorCallback is not null)
            {
                for (int index = 0; index < done; index++)
                    previousSupervisorCallback();
            }
            executedInstructions = done;
            lastInstruction = plan.Instructions[done - 1];
            stopped = outcome == JitBlockExit.Stopped;
            Stats.JitBlocksExecuted++;
            Stats.JitInstructionsExecuted += done;
            if (outcome == JitBlockExit.Stopped) Stats.StopExits++;
            else if (outcome == JitBlockExit.CodeModified) Stats.CodeModifiedExits++;
            return true;
        }
        finally
        {
            _context.Memory = previousMemory;
            _context.HardwareInstructionCompleted = previousHardwareCallback;
            _context.InstructionCompleted = previousSupervisorCallback;
            _context.SupervisorPrivileged = previousPrivileged;
        }
    }

    /// <summary>
    /// Runs a decoded (not yet natively compiled) block over the hardware timing
    /// adapter with the same transactional semantics as a compiled block.
    /// </summary>
    public bool TryExecuteHardwareFallbackBlock(
        CpuProcessor processor,
        JitBlockPlan plan,
        IJitMemory hardwareMemory,
        out int executedInstructions,
        out JitInstruction lastInstruction,
        out bool stopped)
    {
        executedInstructions = 0;
        lastInstruction = default;
        stopped = false;
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(hardwareMemory);
        if (_disposed || !ReferenceEquals(processor, _processor))
            return false;
        SyncState(processor);
        Capture(processor, _context);
        IJitMemory previousMemory = _context.Memory;
        Action? previousHardwareCallback = _context.HardwareInstructionCompleted;
        Action? previousSupervisorCallback = _context.InstructionCompleted;
        bool previousPrivileged = _context.SupervisorPrivileged;
        _context.Memory = hardwareMemory;
        _context.HardwareInstructionCompleted =
            (hardwareMemory as IHardwareJitMemory)?.HardwareInstructionCompleted;
        _context.SupervisorPrivileged = _supervisor is not null &&
            _supervisor.Mode != SupervisorMode.Mathematical;
        _context.InstructionCompleted = null;
        try
        {
            int exitCode;
            try
            {
                exitCode = ExecuteFallbackBlock(plan, plan.InstructionCount);
            }
            catch (JitInstructionMismatchException)
            {
                _cache.InvalidateRange(plan.WordStart, (int)(plan.WordEndExclusive - plan.WordStart));
                Stats.Exceptions++;
                return false;
            }
            catch (Exception)
            {
                Stats.Exceptions++;
                return false;
            }
            var outcome = (JitBlockExit)exitCode;
            if (outcome == JitBlockExit.Aborted)
            {
                Stats.PrivilegedFallbacks++;
                return false;
            }
            int done = _context.CompletedInstructionsInBlock;
            if (done <= 0)
                return false;
            if (outcome == JitBlockExit.CodeModified)
                _cache.InvalidateRange(plan.WordStart, (int)(plan.WordEndExclusive - plan.WordStart));
            Apply(_context, processor);
            processor.LastStepCompleted = true;
            _contextAuthoritative = false;
            if (previousSupervisorCallback is not null)
            {
                for (int index = 0; index < done; index++)
                    previousSupervisorCallback();
            }
            executedInstructions = done;
            lastInstruction = plan.Instructions[done - 1];
            stopped = outcome == JitBlockExit.Stopped;
            Stats.FallbackBlocksExecuted++;
            Stats.FallbackInstructionsExecuted += done;
            if (outcome == JitBlockExit.Stopped) Stats.StopExits++;
            else if (outcome == JitBlockExit.CodeModified) Stats.CodeModifiedExits++;
            return true;
        }
        finally
        {
            _context.Memory = previousMemory;
            _context.HardwareInstructionCompleted = previousHardwareCallback;
            _context.InstructionCompleted = previousSupervisorCallback;
            _context.SupervisorPrivileged = previousPrivileged;
        }
    }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private int ExecuteFallbackBlock(JitBlockPlan plan, int maxInstructions)
    {
        JitExecutionContext context = _context;
        context.PrepareHookFallback(plan);
        JitInstruction[] instructions = plan.InstructionArray;
        int count = Math.Min(instructions.Length, maxInstructions);
        for (int index = 0; index < count; index++)
        {
            ref JitInstruction instruction = ref instructions[index];
            context.StackCorrection = 0;
            if (plan.ExplicitInstructionFetches)
                JitRuntime.FetchInstructionForBlock(
                    context, instruction.WordAddress, instruction.RightHalf, instruction.RawHalf);
            else
            {
                context.InstructionStarted = true;
                context.RawInstruction = instruction.RawHalf;
            }
            if (instruction.RightHalf)
            {
                context.K = (instruction.WordAddress + 1) & 0x7FFF;
                context.IsRightHalf = false;
            }
            else
            {
                context.IsRightHalf = true;
            }
            uint c = context.CActive ? context.C : 0u;
            uint baseAddress = ((uint)instruction.OperandAddress + c) & 0x7FFF;
            Invoke(context, instruction.Opcode, baseAddress, instruction.Register);
            if (context.AbortBlock)
                return (int)JitBlockExit.Aborted;
            if (plan.NotifyInstructionCompletion)
                JitRuntime.NotifyInstructionCompleted(context);
            context.CompletedInstructionsInBlock = index + 1;
            if (context.BlockEnded)
                return (int)JitBlockExit.Exited;
            if (instruction.Opcode == Opcode.Stop)
                return (int)JitBlockExit.Stopped;
            if ((instruction.Opcode is Opcode.Atx or Opcode.Stx or Opcode.Xts or Opcode.Its or Opcode.Sti) &&
                context.CodeModified)
                return (int)JitBlockExit.CodeModified;
        }
        return (int)JitBlockExit.Exited;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void Invoke(JitExecutionContext context, Opcode opcode, uint baseAddress, int register)
    {
        switch (opcode)
        {
            case Opcode.Xta: JitRuntime.Xta(context, baseAddress, register); break;
            case Opcode.Atx: JitRuntime.Atx(context, baseAddress, register); break;
            case Opcode.Stx: JitRuntime.Stx(context, baseAddress, register); break;
            case Opcode.Xts: JitRuntime.Xts(context, baseAddress, register); break;
            case Opcode.Its: JitRuntime.Its(context, baseAddress, register); break;
            case Opcode.Sti: JitRuntime.Sti(context, baseAddress, register); break;
            case Opcode.Wtc: JitRuntime.Wtc(context, baseAddress, register); break;
            case Opcode.Utc: JitRuntime.Utc(context, baseAddress, register); break;
            case Opcode.Vtm: JitRuntime.Vtm(context, baseAddress, register); break;
            case Opcode.Utm: JitRuntime.Utm(context, baseAddress, register); break;
            case Opcode.Ati: JitRuntime.Ati(context, baseAddress, register); break;
            case Opcode.Ita: JitRuntime.Ita(context, baseAddress, register); break;
            case Opcode.Mtj: JitRuntime.Mtj(context, baseAddress, register); break;
            case Opcode.JPlusM: JitRuntime.JPlusM(context, baseAddress, register); break;
            case Opcode.APlusX: JitRuntime.APlusX(context, baseAddress, register); break;
            case Opcode.AMinusX: JitRuntime.AMinusX(context, baseAddress, register); break;
            case Opcode.XMinusA: JitRuntime.XMinusA(context, baseAddress, register); break;
            case Opcode.Amx: JitRuntime.Amx(context, baseAddress, register); break;
            case Opcode.AMulX: JitRuntime.AMulX(context, baseAddress, register); break;
            case Opcode.ADivX: JitRuntime.ADivX(context, baseAddress, register); break;
            case Opcode.Avx: JitRuntime.Avx(context, baseAddress, register); break;
            case Opcode.Aax: JitRuntime.Aax(context, baseAddress, register); break;
            case Opcode.Aex: JitRuntime.Aex(context, baseAddress, register); break;
            case Opcode.Aox: JitRuntime.Aox(context, baseAddress, register); break;
            case Opcode.Apx: JitRuntime.Apx(context, baseAddress, register); break;
            case Opcode.Aux: JitRuntime.Aux(context, baseAddress, register); break;
            case Opcode.Arx: JitRuntime.Arx(context, baseAddress, register); break;
            case Opcode.Acx: JitRuntime.Acx(context, baseAddress, register); break;
            case Opcode.Anx: JitRuntime.Anx(context, baseAddress, register); break;
            case Opcode.EPlusX: JitRuntime.EPlusX(context, baseAddress, register); break;
            case Opcode.EMinusX: JitRuntime.EMinusX(context, baseAddress, register); break;
            case Opcode.EPlusN: JitRuntime.EPlusN(context, baseAddress, register); break;
            case Opcode.EMinusN: JitRuntime.EMinusN(context, baseAddress, register); break;
            case Opcode.Asx: JitRuntime.Asx(context, baseAddress, register); break;
            case Opcode.Asn: JitRuntime.Asn(context, baseAddress, register); break;
            case Opcode.Xtr: JitRuntime.Xtr(context, baseAddress, register); break;
            case Opcode.Ntr: JitRuntime.Ntr(context, baseAddress, register); break;
            case Opcode.Rte: JitRuntime.Rte(context, baseAddress, register); break;
            case Opcode.Yta: JitRuntime.Yta(context, baseAddress, register); break;
            case Opcode.Uza: JitRuntime.Uza(context, baseAddress, register); break;
            case Opcode.U1a: JitRuntime.U1a(context, baseAddress, register); break;
            case Opcode.Uj: JitRuntime.Uj(context, baseAddress, register); break;
            case Opcode.Vjm: JitRuntime.Vjm(context, baseAddress, register); break;
            case Opcode.Stop: JitRuntime.Stop(context, baseAddress, register); break;
            case Opcode.Vzm: JitRuntime.Vzm(context, baseAddress, register); break;
            case Opcode.V1m: JitRuntime.V1m(context, baseAddress, register); break;
            case Opcode.Op36: JitRuntime.Op36(context, baseAddress, register); break;
            case Opcode.Vlm: JitRuntime.Vlm(context, baseAddress, register); break;
            default:
                throw new InvalidOperationException($"Unsupported fallback opcode {opcode}.");
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void Account(JitBlockPlan plan, int done)
    {
        var session = _processor.InstructionAccounting;
        if (session is null)
            return;
        if (session is ProcessorInstructionAccounting processorAccounting)
        {
            if (done == plan.InstructionCount)
            {
                if (!ReferenceEquals(plan.CachedAccountingSession, processorAccounting))
                {
                    plan.CachedTotalCycles = processorAccounting.ComputeCycles(plan.Opcodes);
                    plan.CachedAccountingSession = processorAccounting;
                }
                processorAccounting.AccountBlock(done, plan.CachedTotalCycles);
            }
            else
            {
                processorAccounting.AccountInstructions(plan.Opcodes, done);
            }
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

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void CheckMemoryWatch(uint address, int mode)
    {
        Apply(_context, _processor);
        if (_processor.DebugCheckMemory(address, (uint)mode))
            throw new DebugWatchAbortException();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void Capture(CpuProcessor processor, JitExecutionContext context)
    {
        var state = processor.MutableState;
        context.K = state.K;
        context.A = state.A.Value;
        context.Y = state.Y.Value;
        state.M.AsSpan(0, context.M.Length).CopyTo(context.M);
        context.R = state.R;
        context.C = state.C;
        context.CActive = state.CActive;
        context.IsRightHalf = state.IsRightHalf;
        context.EffectiveAddress = state.EffectiveAddress;
        context.RawInstruction = state.RawInstruction;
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

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void Apply(JitExecutionContext context, CpuProcessor processor)
    {
        var state = processor.MutableState;
        state.K = context.K;
        state.A = Word48.FromInt48(context.A);
        state.Y = Word48.FromInt48(context.Y);
        context.M.AsSpan().CopyTo(state.M);
        state.R = context.R;
        state.C = context.C;
        state.CActive = context.CActive;
        state.IsRightHalf = context.IsRightHalf;
        state.EffectiveAddress = context.EffectiveAddress;
        state.RawInstruction = context.RawInstruction;
        state.StackCorrection = context.StackCorrection;
        state.InterceptCount = context.InterceptCount;
        state.InterceptAddress = context.InterceptAddress;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_contextAuthoritative)
        {
            Apply(_context, _processor);
            _contextAuthoritative = false;
        }
        if (ReferenceEquals(_processor.GuestJitHook, this))
            _processor.GuestJitHook = null;
        if (_processor.PlainCoreMemory is { } memory &&
            ReferenceEquals(memory.WriteObserver, _writeObserver))
            memory.WriteObserver = _previousWriteObserver;
    }
}
