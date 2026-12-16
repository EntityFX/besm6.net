using Besm6.Runtime.Timing.Memory;
using System.Diagnostics;
using Besm6.Architecture.Machine;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Runtime.Modeling;
using Besm6.Runtime.Timing;
using Besm6.Architecture.Isa;
using Besm6.Architecture.Supervisor;
using Besm6.Jit.Integration;

namespace Besm6.Runtime;

public partial class MachineCore
{
    public MachineExecutionModel ExecutionModel { get; private set; }
    private HardwareMachineConfiguration? _hardwareConfiguration;
    private bool _publicHardwareRunning;

    private void EnsureOwnerSwitchAllowed()
    {
        if (_publicHardwareRunning || Cpu.ExecutionProhibited || Cpu.HasPreparedInstruction ||
            ExistingHardwareModel is { IsDriving: true } || HardwareEventsPending ||
            _simulation.Scheduler.NextEventTick.HasValue)
            throw new InvalidOperationException("Select the execution owner at an idle CPU and calendar boundary.");
    }

    private bool HardwareEventsPending => ExistingHardwareModel?.Timeline.NextEventTime.HasValue == true;

    /// <summary>Select hardware execution of the shared supervisor CPU. Configuration is fixed
    /// for this machine; switching owners preserves registers, memory and both clock values.</summary>
    public void UseHardwareExecution(HardwareMachineConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        EnsureOwnerSwitchAllowed();
        if (Cpu.Profile != ProcessorProfile.Supervisor || MappedMemory is null || SupervisorIo is null)
            throw new InvalidOperationException("Hardware execution requires the supervisor machine profile.");
        if (UsesHostedSupervisorServices)
            throw new InvalidOperationException("Hosted supervisor services support functional execution only; use a native machine JSON for hardware execution.");
        if (_hardwareConfiguration is not null && !ReferenceEquals(_hardwareConfiguration, configuration))
            throw new InvalidOperationException("Reuse this machine's selected hardware configuration.");
        SupervisorIo.EnsureCalendarSwitchAllowed();
        // Validate storage bounds/timing without changing the live machine or allocating events.
        _ = new MramMemoryPort(MappedMemory.PhysicalMemory, new HardwareTimeline(), configuration.Memory);
        HardwareModel.ConfigureAutomaticExecution(configuration.Execution);
        SupervisorIo.UseHardwareTiming(HardwareTimeline, HardwareModel.CreateMemoryPort(configuration.Memory), configuration.Devices);
        if (_hardwareConfiguration is null)
        {
            Action<HardwareInstructionOutcome> diagnostics = outcome =>
            {
                if (outcome.Status == HardwareInstructionStatus.Completed) _simulation.EmitCompletedDiagnostics();
            };
            HardwareModel.DiagnosticInstructionObserver = diagnostics;
            HardwareModel.InstructionCompleted += diagnostics;
        }
        _hardwareConfiguration = configuration;
        Cpu.PreparedExecutionOnly = true;
        ExecutionModel = MachineExecutionModel.Hardware;
    }

    public void UseFunctionalExecution()
    {
        EnsureOwnerSwitchAllowed();
        SupervisorIo?.UseFunctionalTiming();
        Cpu.PreparedExecutionOnly = false;
        ExecutionModel = MachineExecutionModel.Functional;
    }

    private const uint DispatcherIdleAddress = 0x920;

    private bool IsHardwareDubnaIdleReturn(Opcode opcode, in HardwareInstructionHandle executed)
    {
        if (!_simulation.EnableDubnaIdleSkip || Cpu.Profile != ProcessorProfile.Supervisor)
            return false;
        if (Cpu.RightInstruction) return false;
        if (opcode == Opcode.Vlm && !Cpu.CActive &&
            Cpu.Supervisor is { Mode: SupervisorMode.Extracode, ArithmeticStopBlocked: true } &&
            Cpu.K == DispatcherIdleAddress)
            return true;
        if (opcode != Opcode.U1a || executed.RightHalf) return false;
        uint target = Cpu.K;
        if (executed.Address != ((target + 2) & ArchitectureConstants.AddrMask)) return false;
        ulong w0 = Memory.Read(target).Value;
        ulong w1 = Memory.Read((target + 1) & ArchitectureConstants.AddrMask).Value;
        ulong w2 = Memory.Read((target + 2) & ArchitectureConstants.AddrMask).Value;
        var a = InstructionCodec.DecodeHalf((uint)(w0 >> 24));
        var b = InstructionCodec.DecodeHalf((uint)w0);
        var c = InstructionCodec.DecodeHalf((uint)(w1 >> 24));
        var d = InstructionCodec.DecodeHalf((uint)w1);
        var branch = InstructionCodec.DecodeHalf((uint)(w2 >> 24));
        if (a.Opcode != Opcode.Xta || b.Opcode != Opcode.Arx ||
            c.Opcode != Opcode.Atx || d.Opcode != Opcode.Aex ||
            branch.Opcode != Opcode.U1a)
            return false;
        if (b.Address != 0x1EF || a.Address != c.Address ||
            (a.Register | b.Register | c.Register | d.Register) != 0)
            return false;
        return ArchitectureConstants.NormalizeAddress(branch.Address + Cpu.M[branch.Register & 0xF]) == target;
    }

    private HardwareRunOutcome HardwareStep()
    {
        if (Cpu.ExecutionProhibited || _publicHardwareRunning)
            throw new InvalidOperationException("Nested machine execution is not allowed.");
        return HardwareModel.AdvanceAutomaticTo(new(ulong.MaxValue), 1);
    }

    private bool HardwarePendingInterruptBlocksIdleSkip()
    {
        if (SupervisorIo is not { } io || Cpu.Supervisor is not { } supervisor) return false;
        return (io.PendingExternalInterrupts != 0 || io.PendingPeripheralInterrupt) &&
            (supervisor.Status.Flags & Besm6.Architecture.State.ControlUnitFlags.ExternalInterruptsBlocked) == 0 &&
            supervisor.AcceptsExternalInterrupt;
    }

    internal MachineExecutionResult RunHardwareInstructions(long instructionLimit, ExecutionSpeed speed,
        bool collectStatistics, IExecutionTimeSource? suppliedTime = null, Action<long>? executionCheckpoint = null, long wallClockLimitMs = 0)
    {
        if (_publicHardwareRunning || Cpu.ExecutionProhibited)
            throw new InvalidOperationException("Nested machine execution is not allowed.");
        if (instructionLimit < 0) throw new ArgumentOutOfRangeException(nameof(instructionLimit));
        if (ExecutionModel != MachineExecutionModel.Hardware) throw new InvalidOperationException("Select hardware execution first.");
        if (!Enum.IsDefined(speed)) throw new ArgumentOutOfRangeException(nameof(speed));
        var model = HardwareModel; ulong started = model.Timeline.Now.Nanoseconds;
        bool hardwareJit = Cpu.GuestJitHook is JitProcessorHook;
        bool allowJitObservers = StepTrace is null && RegisterTrace is null;
        bool timed = collectStatistics || speed == ExecutionSpeed.Original;
        var watch = timed && suppliedTime is null ? Stopwatch.StartNew() : null;
        IExecutionTimeSource? time = timed && suppliedTime is not null ?
            new RelativeExecutionTimeSource(suppliedTime, suppliedTime.ElapsedSeconds) :
            watch is null ? null : new StopwatchExecutionTimeSource(watch);
        var pacer = speed == ExecutionSpeed.Original ? new ExecutionPacer(time!) : null;
        long allocated = collectStatistics ? GC.GetAllocatedBytesForCurrentThread() : 0;
        int gen0 = collectStatistics ? GC.CollectionCount(0) : 0;
        ulong checkpoint = 10_000_000, completed = 0;
        LoadResult? outcome = null;
        _publicHardwareRunning = true;
        var wallLimit = wallClockLimitMs > 0 ? Stopwatch.StartNew() : null;
        try
        {
            if (!hardwareJit && executionCheckpoint is null && wallLimit is null && pacer is null && !_simulation.EnableDubnaIdleSkip)
            {
                long attempts = 0;
                while (instructionLimit == 0 || attempts < instructionLimit)
                {
                    ulong batchLimit = instructionLimit == 0 ? 1_000_000UL :
                        (ulong)Math.Min(instructionLimit - attempts, 1_000_000_000L);
                    var step = model.AdvanceAutomaticTo(new(ulong.MaxValue), batchLimit);
                    completed += step.Completed;
                    if (step.Boundary == HardwareRunBoundary.InstructionLimit)
                    {
                        attempts += checked((long)step.Completed);
                        continue;
                    }
                    if (step.Boundary == HardwareRunBoundary.GuestFault)
                    {
                        attempts += checked((long)step.Completed) + 1;
                        continue;
                    }
                    if (step.Boundary == HardwareRunBoundary.Stop)
                    { outcome = LoadResult.Halt(Cpu.K, checked((long)completed)); break; }
                    outcome = LoadResult.Failed($"Hardware execution boundary: {step.Boundary}.", Cpu.K, checked((long)completed));
                    break;
                }
            }
            else
            // Bound failed attempts independently, just as the functional supervisor runner does.
            {
                long attempt = 0;
                while (instructionLimit == 0 || attempt < instructionLimit)
                {
                    executionCheckpoint?.Invoke(checked((long)completed));
                    if (wallLimit is not null && wallLimit.ElapsedMilliseconds >= wallClockLimitMs) break;
                    HardwareRunOutcome step;
                    if (hardwareJit)
                    {
                        long remaining = instructionLimit == 0 ? long.MaxValue : instructionLimit - attempt;
                        int maxBlockInstructions = executionCheckpoint is null && wallLimit is null
                            ? (int)Math.Min(remaining, int.MaxValue) : 1;
                        if (allowJitObservers &&
                            model.TryExecuteJitBlock(maxBlockInstructions, allowJitObservers,
                                out HardwareInstructionOutcome? jitOutcome, out int jitExecuted) &&
                            jitOutcome is { } completedOutcome)
                        {
                            completed += (ulong)jitExecuted;
                            attempt += jitExecuted;
                            step = new HardwareRunOutcome(
                                completedOutcome.Stopped ? HardwareRunBoundary.Stop : HardwareRunBoundary.InstructionLimit,
                                (ulong)jitExecuted, model.Timeline.Now, completedOutcome);
                        }
                        else
                        {
                            step = model.AdvanceAutomaticTo(new(ulong.MaxValue), 1);
                            completed += step.Completed;
                            attempt++;
                        }
                    }
                    else
                    {
                        step = model.AdvanceAutomaticTo(new(ulong.MaxValue), 1);
                        completed += step.Completed;
                        attempt++;
                    }
                    if (step.Completed > 0 && step.Instruction is { Instruction: { Instruction: { } decoded } handle } &&
                        IsHardwareDubnaIdleReturn(decoded.Opcode, handle))
                    {
                        // reference set cpu idle=2: at the exact Dubna dispatcher idle loop or
                        // guarded pre-planner shape loop, wait directly for the next
                        // hardware calendar event instead of spinning instruction by instruction.
                        SupervisorIo?.CheckInitialSetup();
                        // An event delivered while the idle-return instruction was retiring may
                        // have raised an acceptable interrupt. Do not jump over it to the next
                        // calendar event: that can coalesce two same-source interrupts and lose
                        // a card column/timer edge. Let the next fetch accept the interrupt.
                        if (!HardwarePendingInterruptBlocksIdleSkip() &&
                            model.Timeline.NextEventTime is { } next && next.Nanoseconds > model.Timeline.Now.Nanoseconds)
                            model.Timeline.AdvanceTo(next);
                    }
                    if (pacer is not null)
                    {
                        ulong elapsed = model.Timeline.Now.Nanoseconds - started;
                        if (elapsed >= checkpoint)
                        {
                            pacer.SynchronizeSeconds(elapsed / 1_000_000_000.0);
                            checkpoint = elapsed > ulong.MaxValue - 10_000_000 ? ulong.MaxValue : elapsed + 10_000_000;
                        }
                    }
                    if (step.Boundary == HardwareRunBoundary.Stop)
                    { outcome = LoadResult.Halt(Cpu.K, checked((long)completed)); break; }
                    if (step.Boundary is HardwareRunBoundary.Cancelled or HardwareRunBoundary.WaitingForSignal or HardwareRunBoundary.TimeLimit)
                    { outcome = LoadResult.Failed($"Hardware execution boundary: {step.Boundary}.", Cpu.K, checked((long)completed)); break; }
                }
            }
            outcome ??= LoadResult.StoppedByLimit(Cpu.K, checked((long)completed));
            pacer?.SynchronizeSeconds((model.Timeline.Now.Nanoseconds - started) / 1_000_000_000.0);
            var statistics = timed ? new ExecutionStatistics(speed, checked((long)completed), null,
                time!.ElapsedSeconds, collectStatistics ? GC.GetAllocatedBytesForCurrentThread() - allocated : 0,
                collectStatistics ? GC.CollectionCount(0) - gen0 : 0,
                (model.Timeline.Now.Nanoseconds - started) / 1_000_000_000.0) : null;
            return new(outcome, statistics);
        }
        finally { watch?.Stop(); _publicHardwareRunning = false; }
    }
}
