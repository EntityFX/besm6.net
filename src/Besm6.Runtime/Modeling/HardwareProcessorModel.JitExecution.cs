using Besm6.Architecture.Isa;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Architecture.Supervisor;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Processor.Cpu;
using Besm6.Processor.Execution;
using Besm6.Processor.Memory;
using Besm6.Processor.Supervisor;
using Besm6.Architecture.Machine;
using Besm6.Runtime.Timing;
using Besm6.Runtime.Timing.Calendar;
using Besm6.Runtime.Timing.Memory;
using Besm6.Jit.Contracts;

namespace Besm6.Runtime.Modeling;

internal sealed partial class HardwareProcessorModel
{
    private sealed class HardwareBlockPlanInfo
    {
        internal bool Eligible;
        internal bool PrivilegedSafe;
        internal bool BoundComputed;
        internal ulong UpperBound;
    }

    private readonly Dictionary<JitBlockPlan, HardwareBlockPlanInfo> _hardwarePlanCache = new();
    private MappedMemoryBackend.HardwareBufferSnapshot? _hardwareBufferSnapshot;
    private readonly HardwareInstant[] _hardwareBankSnapshot = new HardwareInstant[8];
    private readonly Dictionary<uint, MemoryWord50> _hardwareOverlay = new();
    private HardwareJitMemory? _hardwareJitMemory;
    private Func<JitBlockPlan, bool>? _hardwareChainApprover;
    private Func<JitExecutionContext, JitInstruction, bool>? _hardwareChainStopPredicate;
    private const uint DispatcherIdleAddress = 0x920;
    internal bool DubnaIdleSkipEnabled { get; set; }
    private ControlUnitStatus _hardwareSupervisorStatus;
    private uint _hardwareSavedFlags, _hardwareSpecial26, _hardwareSpecial27;

    /// <summary>
    /// Opt-in hardware JIT fast path. The reference staged timeline remains the
    /// authority; this path executes a compiled semantic block only when the
    /// CPU-only timing pipeline can be reproduced exactly up to the next external
    /// calendar event. Any guest/memory fault or unsupported state falls back to
    /// <see cref="AdvanceAutomaticTo"/> from the untouched reference state.
    /// </summary>
    internal bool TryExecuteJitBlock(
        int maxInstructions,
        bool allowObservers,
        out HardwareInstructionOutcome? outcome,
        out int executed)
    {
        outcome = null;
        executed = 0;
        if (maxInstructions <= 0 || !allowObservers)
            return false;
        if (_automaticConfiguration is not { } configuration ||
            _bufferedMemory is null || _memoryPort is null || _mappedMemory is null ||
            !_mappedMemory.PersistentOperandCache)
            return false;
        if (_automaticRunning || IsDriving || Timeline.IsAdvancing || Timeline.AdvancementProhibited ||
            _processor.ExecutionProhibited || _processor.HasPreparedInstruction ||
            _pendingInstruction.HasValue || _capturingOperand || _publishingInstruction)
            return false;
        if (_bufferedMemory.PendingRequests != 0 || _memoryPort.PendingRequests != 0 ||
            PendingArithmeticInterruption != 0)
            return false;
        if (_arithmeticController is { } arithmeticController &&
            (arithmeticController.ActiveCommand is not null ||
             arithmeticController.PreparedCommand is not null ||
             arithmeticController.QueuedCommands != 0 ||
             arithmeticController.Transitioned is not null))
            return false;
        if (!_onlyDiagnosticInstructionObserver)
            return false;
        if (!ReferenceEquals(_mappedMemory.PhysicalMemory, _physicalMemory))
            return false;
        if (_processor.GuestJitHook is not JitProcessorHook jitHook)
            return false;

        var state = _processor.MutableState;
        if (state.DebugState.DebugFetchArmed || state.DebugState.DebugMemoryArmed)
            return false;
        if (_processor.TraceInstruction is not null ||
            _processor.InstructionTrace is not null ||
            _processor.InstructionExecuted is not null ||
            _processor.RegisterTrace is not null ||
            _processor.InstructionAccounting is not null)
            return false;

        bool privilegedSupervisor = false;
        if (_processor.Supervisor is { } supervisor)
        {
            if (supervisor is SupervisorControl fastSupervisor)
            {
                // Active instruction/operand watchpoints are checked by the
                // backend admission callbacks during the block. Only a pending
                // watch delay needs per-instruction CompletedInstruction ticks.
                if (fastSupervisor.FastInstructionWatchDelay != 0 || !supervisor.AcceptsExternalInterrupt)
                    return false;
            }
            else
            {
                var snapshot = supervisor.Snapshot();
                if (snapshot.InstructionWatchDelay != 0 || !supervisor.AcceptsExternalInterrupt)
                    return false;
            }
            privilegedSupervisor = supervisor.Mode != SupervisorMode.Mathematical;
            if (supervisor.Io is { } io &&
                (io.PendingExternalInterrupts != 0 || io.PendingPeripheralInterrupt) &&
                (supervisor.Status.Flags & ControlUnitFlags.ExternalInterruptsBlocked) == 0)
                return false;
        }

        if (!jitHook.TryGetHardwareBlock(_processor, out CompiledJitBlock? block,
                out JitBlockPlan? fallbackPlan) || (block is null && fallbackPlan is null))
            return false;
        JitBlockPlan plan = block?.Plan ?? fallbackPlan!;
        if (plan.InstructionCount == 0 || plan.InstructionCount > maxInstructions)
            return false;
        if (!_hardwarePlanCache.TryGetValue(plan, out HardwareBlockPlanInfo? info))
        {
            info = AnalyzeHardwarePlan(configuration, plan);
            if (_hardwarePlanCache.Count > 65536)
                _hardwarePlanCache.Clear();
            _hardwarePlanCache[plan] = info;
        }
        if (!info.Eligible || (privilegedSupervisor && !info.PrivilegedSafe))
            return false;
        if (privilegedSupervisor && IsPrivilegedTargetInstruction(plan.Instructions[0]) &&
            !PrivilegedTargetSafe(plan.Instructions[0], state))
            return false;
        if (Timeline.NextEventTime is { } nextEvent)
        {
            if (!info.BoundComputed)
                return false;
            ulong available = nextEvent.Nanoseconds > Timeline.Now.Nanoseconds
                ? nextEvent.Nanoseconds - Timeline.Now.Nanoseconds : 0;
            // Strict inequality keeps any external event at the same instant out
            // of the batched interval and preserves same-time event ordering.
            if (available <= info.UpperBound)
                return false;
        }

        if (_processor.Supervisor is { } statusSupervisor)
        {
            _hardwareSupervisorStatus = statusSupervisor.Status;
            if (statusSupervisor is SupervisorControl fastSupervisor)
            {
                _hardwareSavedFlags = fastSupervisor.JitSavedFlags;
                _hardwareSpecial26 = fastSupervisor.JitSpecial26;
                _hardwareSpecial27 = fastSupervisor.JitSpecial27;
            }
        }
        var bufferSnapshot = _mappedMemory.CaptureHardwareBufferSnapshot(_hardwareBufferSnapshot);
        _hardwareBufferSnapshot = bufferSnapshot;
        _memoryPort.SnapshotBankAvailability(_hardwareBankSnapshot);
        _hardwareOverlay.Clear();
        HardwareJitMemory hardwareMemory = _hardwareJitMemory ??= new HardwareJitMemory(
            this, _mappedMemory, configuration, _memoryPort, _hardwareOverlay);
        hardwareMemory.Reset(Timeline.Now);
        bool ok;
        int done;
        JitInstruction lastInstruction;
        bool stopped;
        Func<JitBlockPlan, bool> approver = _hardwareChainApprover ??= ApproveHardwareChainPlan;
        Func<JitExecutionContext, JitInstruction, bool> stopPredicate =
            _hardwareChainStopPredicate ??= StopHardwareChain;
        try
        {
            ok = jitHook.TryExecuteHardwareChain(_processor, hardwareMemory, maxInstructions,
                approver, stopPredicate, out done, out lastInstruction, out stopped);
        }
        catch
        {
            ok = false;
            done = 0;
            lastInstruction = default;
            stopped = false;
        }
        if (!ok || done <= 0)
        {
            _mappedMemory.RestoreHardwareBufferSnapshot(bufferSnapshot);
            _memoryPort.RestoreBankAvailability(_hardwareBankSnapshot);
            RestoreHardwareSupervisorState();
            return false;
        }

        HardwareInstant finalTime = hardwareMemory.CurrentTime;
        if (finalTime.Nanoseconds < Timeline.Now.Nanoseconds)
        {
            _mappedMemory.RestoreHardwareBufferSnapshot(bufferSnapshot);
            _memoryPort.RestoreBankAvailability(_hardwareBankSnapshot);
            RestoreHardwareSupervisorState();
            return false;
        }
        foreach (var pair in _hardwareOverlay)
            _mappedMemory.PhysicalMemory.WriteRaw(pair.Key, pair.Value);
        Timeline.AdvanceTo(finalTime);

        _sequence += (ulong)done;
        IssuedInstructions += (ulong)done;
        CompletedInstructions += (ulong)done;
        var decoded = new DecodedInstruction(lastInstruction.Register, lastInstruction.Opcode,
            lastInstruction.OperandAddress, lastInstruction.Format);
        var lease = new PreparedInstruction(this, _sequence, lastInstruction.WordAddress,
            lastInstruction.RightHalf, decoded);
        var handle = new HardwareInstructionHandle(this, _sequence, in lease, finalTime);
        outcome = new HardwareInstructionOutcome(handle, finalTime,
            HardwareInstructionStatus.Completed, stopped);
        LastOutcome = outcome;
        executed = done;
        return true;
    }

    private void RestoreHardwareSupervisorState()
    {
        if (_processor.Supervisor is not { } supervisor)
            return;
        supervisor.Status = _hardwareSupervisorStatus;
        if (supervisor is SupervisorControl fastSupervisor)
        {
            fastSupervisor.JitSavedFlags = _hardwareSavedFlags;
            fastSupervisor.JitSpecial26 = _hardwareSpecial26;
            fastSupervisor.JitSpecial27 = _hardwareSpecial27;
        }
    }

        private bool StopHardwareChain(JitExecutionContext context, JitInstruction lastInstruction)
    {
        if (!DubnaIdleSkipEnabled || _processor.Profile != Architecture.Machine.ProcessorProfile.Supervisor)
            return false;
        if (context.IsRightHalf) return false;
        return IsDubnaIdleReturn(lastInstruction.Opcode, lastInstruction.WordAddress,
            lastInstruction.RightHalf, context.K, context.IsRightHalf, context.CActive, context.M);
    }

    internal bool IsDubnaIdleReturn(Opcode opcode, uint executedAddress, bool executedRightHalf) =>
        IsDubnaIdleReturn(opcode, executedAddress, executedRightHalf, _processor.K,
            _processor.RightInstruction, _processor.CActive, _processor.MutableState.M);

    private bool IsDubnaIdleReturn(Opcode opcode, uint executedAddress, bool executedRightHalf,
        uint k, bool nextRightHalf, bool cActive, uint[] m)
    {
        if (!DubnaIdleSkipEnabled || _processor.Profile != Architecture.Machine.ProcessorProfile.Supervisor)
            return false;
        if (nextRightHalf) return false;
        if (opcode == Opcode.Vlm && !cActive &&
            _processor.Supervisor is { Mode: SupervisorMode.Extracode, ArithmeticStopBlocked: true } &&
            k == DispatcherIdleAddress)
            return true;
        if (opcode != Opcode.U1a || executedRightHalf) return false;
        uint target = k;
        if (executedAddress != ((target + 2) & ArchitectureConstants.AddrMask)) return false;
        if (_mappedMemory is not { } mapped) return false;
        ulong w0 = mapped.HostMemory.Read(target).Value;
        ulong w1 = mapped.HostMemory.Read((target + 1) & ArchitectureConstants.AddrMask).Value;
        ulong w2 = mapped.HostMemory.Read((target + 2) & ArchitectureConstants.AddrMask).Value;
        var a = InstructionCodec.DecodeHalf((uint)(w0 >> 24));
        var b = InstructionCodec.DecodeHalf((uint)w0);
        var c = InstructionCodec.DecodeHalf((uint)(w1 >> 24));
        var d = InstructionCodec.DecodeHalf((uint)w1);
        var branch = InstructionCodec.DecodeHalf((uint)(w2 >> 24));
        if (a.Opcode != Opcode.Xta || b.Opcode != Opcode.Arx ||
            c.Opcode != Opcode.Atx || d.Opcode != Opcode.Aex || branch.Opcode != Opcode.U1a)
            return false;
        if (b.Address != 0x1EF || a.Address != c.Address ||
            (a.Register | b.Register | c.Register | d.Register) != 0)
            return false;
        return ArchitectureConstants.NormalizeAddress(branch.Address + m[branch.Register & 0xF]) == target;
    }

    private bool ApproveHardwareChainPlan(JitBlockPlan plan)
    {
        if (_automaticConfiguration is not { } configuration || _hardwareJitMemory is not { } memory)
            return false;
        if (!_hardwarePlanCache.TryGetValue(plan, out HardwareBlockPlanInfo? info))
        {
            info = AnalyzeHardwarePlan(configuration, plan);
            if (_hardwarePlanCache.Count > 65536)
                _hardwarePlanCache.Clear();
            _hardwarePlanCache[plan] = info;
        }
        bool privilegedSupervisor = _processor.Supervisor is { Mode: not SupervisorMode.Mathematical };
        if (!info.Eligible || (privilegedSupervisor && !info.PrivilegedSafe))
            return false;
        if (Timeline.NextEventTime is { } nextEvent)
        {
            if (!info.BoundComputed)
                return false;
            ulong now = memory.CurrentTime.Nanoseconds;
            ulong available = nextEvent.Nanoseconds > now ? nextEvent.Nanoseconds - now : 0;
            if (available <= info.UpperBound)
                return false;
        }
        return true;
    }

    private HardwareBlockPlanInfo AnalyzeHardwarePlan(
        HardwareExecutionConfiguration configuration, JitBlockPlan plan)
    {
        var info = new HardwareBlockPlanInfo();
        if (!plan.ExplicitInstructionFetches || !plan.NotifyInstructionCompletion)
            return info;
        bool privilegedSafe = true;
        for (int index = 0; index < plan.Instructions.Count; index++)
        {
            JitInstruction instruction = plan.Instructions[index];
            if (instruction.Opcode == Opcode.Stop)
                return info;
            if (!IsSafePrivilegedSupervisorInstruction(instruction))
                privilegedSafe = false;
            bool arithmetic = MemoryInstructionExecutor.CanCaptureArithmetic(instruction.Opcode);
            bool data = MemoryInstructionExecutor.CanExecuteData(instruction.Opcode);
            bool control = IsAutomaticRegisterOrControl(instruction.Opcode) ||
                IsAutomaticSupervisorControl(instruction.Opcode);
            if (!arithmetic && !data && !control)
                return info;
        }
        info.PrivilegedSafe = privilegedSafe;
        info.BoundComputed = TryComputeHardwareBlockUpperBound(configuration, plan, out ulong bound);
        info.UpperBound = bound;
        info.Eligible = true;
        return info;
    }

    private static bool IsSafePrivilegedSupervisorInstruction(JitInstruction instruction) =>
        instruction.Opcode is not (Opcode.Mod or Opcode.Ext or Opcode.Op33 or
            Opcode.Ij or Opcode.Op46 or Opcode.Op47);

    private static bool IsPrivilegedTargetInstruction(JitInstruction instruction) =>
        instruction.Opcode is Opcode.Ati or Opcode.Ita or Opcode.Mtj or Opcode.JPlusM or
            Opcode.Sti or Opcode.Its;

    private static bool PrivilegedTargetSafe(JitInstruction instruction, IMutableProcessorState state)
    {
        uint baseAddress = (instruction.OperandAddress + (state.CActive ? state.C : 0u)) & 0x7FFF;
        uint target = instruction.Opcode switch
        {
            Opcode.Ati or Opcode.Ita or Opcode.Sti or Opcode.Its =>
                (baseAddress + state.M[instruction.Register]) & 31u,
            Opcode.Mtj or Opcode.JPlusM => baseAddress & 31u,
            _ => 0u,
        };
        if (target < 16) return true;
        bool read = instruction.Opcode is Opcode.Ita or Opcode.Its;
        return read
            ? target is 16 or 23 or 26 or 27
            : target is 16 or 17 or 23 or 26 or 27;
    }

    private static bool TryComputeHardwareBlockUpperBound(
        HardwareExecutionConfiguration configuration, JitBlockPlan plan, out ulong bound)
    {
        try
        {
            ulong bankCycle = configuration.Memory.BankCycle.Nanoseconds;
            ulong readLatency = configuration.Memory.ReadLatency.Nanoseconds;
            ulong visibility = configuration.Memory.WriteVisibility.Nanoseconds;
            ulong bufferHit = configuration.BufferHit.Nanoseconds;
            ulong cycle = configuration.ArithmeticCycle.Nanoseconds;
            ulong portMax = checked(bankCycle + Math.Max(readLatency, visibility));
            ulong memoryMax = Math.Max(bufferHit, portMax);
            ulong bufferOpMax = checked(memoryMax + bufferHit + bufferHit);
            ulong total = 0;
            foreach (JitInstruction instruction in plan.Instructions)
            {
                ulong control = configuration.ControlDuration(instruction.Opcode).Nanoseconds;
                ulong fetch = memoryMax;
                ulong perInstruction;
                if (MemoryInstructionExecutor.CanCaptureArithmetic(instruction.Opcode))
                {
                    ulong arithmetic = configuration.ArithmeticDuration(instruction.Opcode).Nanoseconds;
                    if (instruction.Opcode is Opcode.EPlusN or Opcode.EMinusN)
                    {
                        perInstruction = checked(fetch + Math.Max(control, arithmetic));
                    }
                    else
                    {
                        ulong transfer = checked(cycle + cycle / 2);
                        ulong arithmeticPath = checked(memoryMax + transfer + arithmetic);
                        perInstruction = checked(fetch + Math.Max(control, arithmeticPath));
                    }
                }
                else if (MemoryInstructionExecutor.CanExecuteData(instruction.Opcode))
                {
                    perInstruction = checked(fetch + Math.Max(control, checked(2 * bufferOpMax)));
                }
                else
                {
                    perInstruction = checked(fetch + control);
                }
                total = checked(total + perInstruction);
            }
            bound = total;
            return true;
        }
        catch (OverflowException)
        {
            bound = 0;
            return true;
        }
        catch (Exception)
        {
            bound = 0;
            return false;
        }
    }
}
