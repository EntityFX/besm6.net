using Besm6.Processor.Execution;
using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Contracts;

namespace Besm6.Runtime.Execution;

/// <summary>
/// Functional processor simulation: immediate shared CPU semantics, instruction
/// ticks, hosted diagnostics and batches. It does not own physical AU stages or
/// advance their nanosecond calendar. MachineCore owns the common resources.
/// </summary>
internal sealed class FunctionalProcessorSimulation
{
    private readonly IFunctionalProcessorExecution Cpu;
    private readonly IHostMemory Memory;
    private readonly SimulationClock _clock = new();
    private readonly EventScheduler _scheduler;
    private const ulong TicksPerInstruction = MachineCore.TicksPerInstruction;
    internal SimulationClock Clock => _clock;
    internal EventScheduler Scheduler => _scheduler;

    internal FunctionalProcessorSimulation(IFunctionalProcessorExecution cpu, IHostMemory memory)
    {
        Cpu = cpu;
        Memory = memory;
        _scheduler = new(_clock);
    }

    /// <summary>
    /// Selected reference <c>set cpu idle=2</c>: recognize the Dubna dispatcher's
    /// exact "ЖДУ" loop and advance the functional calendar to the next scheduled
    /// event instead of executing the loop instruction by instruction.
    /// reference model calls idle wait only for
    /// <c>RUU == 047 &amp;&amp; PC == 04440 &amp;&amp; RK == 067704440</c>, i.e. the
    /// word 067704440 decoded as VLM/цикл 04440(15), executed as a left half in
    /// extracode mode. Shape-compatible delay loops (for example the finite
    /// pre-planner delay at 072172) are ordinary code and keep their own timing.
    /// </summary>
    internal bool EnableDubnaIdleSkip { get; set; }
    /// <summary>Raised only while the exact Dubna dispatcher idle loop is skipped.</summary>
    internal event Action? IdleLoopReached;

    // PC == 04440 and the reference instruction 067704440 = 15 370 04440
    // (VLM/цикл 04440 with the counter in M15, decimal index 13).
    private const uint DispatcherIdleAddress = 0x920;
    private const int DispatcherIdleCounter = 13;

    /// <summary>
    /// True only at the exact dispatcher idle loop: left half of 04440 in
    /// extracode mode with БРО set and no pending M20 modification
    /// (reference RUU == 047). The caller confirms the taken VLM self-branch and the
    /// M15 increment after the step, which reconstructs RK == 067704440 without
    /// depending on the host/physical view of guest memory.
    /// </summary>
    private bool TryGetDubnaIdleTarget(out uint target, out uint counter)
    {
        target = 0;
        counter = 0;
        if (!EnableDubnaIdleSkip || Cpu.Profile != ProcessorProfile.Supervisor)
            return false;

        // 1. Exact reference idle wait path: RUU == 047, PC == 04440,
        //    RK == 067704440 (VLM 04440(15) as a left half).
        if (Cpu.Supervisor is { Mode: SupervisorMode.Extracode, ArithmeticStopBlocked: true } &&
            !Cpu.RightInstruction && !Cpu.CActive &&
            Cpu.K == DispatcherIdleAddress)
        {
            target = DispatcherIdleAddress;
            counter = Cpu.M[DispatcherIdleCounter];
            return true;
        }

        // 2. reference dubna_idle_loop shape path, gated by idle detection. It must
        //    match the relinked dispatcher's finite delay exactly:
        //      target:   xta COUNT, arx 0757
        //      target+1: atx COUNT, aex MAXCOUNT
        //      target+2: u1a target
        //    with a2 == 0757, a1 == a3 and zero register fields.
        if (Cpu.RightInstruction) return false;
        uint pc = Cpu.K;
        ulong word = ReadIdleWord(pc);
        var branch = InstructionCodec.DecodeHalf((uint)(word >> 24));
        if (branch.Opcode != Opcode.U1a) return false;
        uint candidate = ArchitectureConstants.NormalizeAddress(
            branch.Address + Cpu.M[branch.Register & 0xF]);
        if (pc != ((candidate + 2) & ArchitectureConstants.AddrMask)) return false;
        ulong w1 = ReadIdleWord(candidate);
        ulong w2 = ReadIdleWord((candidate + 1) & ArchitectureConstants.AddrMask);
        var a = InstructionCodec.DecodeHalf((uint)(w1 >> 24));
        var b = InstructionCodec.DecodeHalf((uint)w1);
        var c = InstructionCodec.DecodeHalf((uint)(w2 >> 24));
        var d = InstructionCodec.DecodeHalf((uint)w2);
        if (a.Opcode != Opcode.Xta || b.Opcode != Opcode.Arx ||
            c.Opcode != Opcode.Atx || d.Opcode != Opcode.Aex)
            return false;
        if (b.Address != 0x1EF || a.Address != c.Address ||
            (a.Register | b.Register | c.Register | d.Register) != 0)
            return false;
        target = candidate;
        counter = 0;
        return true;
    }

    /// <summary>Host/physical, non-faulting read used only by the idle-shape check.</summary>
    private ulong ReadIdleWord(uint address) => Memory.Read(address).Value;

    /// <summary>Хук трассировки: вызывается после каждой инструкции. null = трассировка выключена.</summary>
    public Action<int, ulong>? StepTrace { get; set; }

    /// <summary>
    /// Хук трассировки ИЗМЕНЕНИЙ регистров после каждого шага — точный аналог
    /// регистра ("A", "Y", "M0".."M17" в восьмеричной записи, "R", "C"
    /// или "CLEARC") и его
    /// значением. Печатает только изменённые регистры (сравнение с prev-состоянием),
    /// </summary>
    public Action<string, ulong>? RegisterTrace { get; set; }

    private bool _rtActive;
    private ulong _rtA, _rtY, _rtR;
    private uint _rtC;
    private readonly uint[] _rtM = new uint[16];
    private bool _rtCActive;

    /// <summary>Зафиксировать текущее состояние как базу сравнения (вызывать до цикла шагов).</summary>
    public void BeginRegisterTrace()
    {
        _rtActive = true;
        _rtA = Cpu.A.Value;
        _rtY = Cpu.Y.Value;
        _rtR = Cpu.R;
        _rtC = Cpu.C;
        _rtCActive = Cpu.CActive;
        for (int index = 0; index < 16; index++)
        _rtM[index] = Cpu.M[index];
    }

    private void EmitRegisterTrace()
    {
        Action<string, ulong>? sink = RegisterTrace;
        if (sink is null)
        return;
        if (!_rtActive)
        {
            BeginRegisterTrace();
            return;
        }

        ulong a = Cpu.A.Value;
        ulong y = Cpu.Y.Value;
        uint r = Cpu.R;
        uint c = Cpu.C;
        bool cActive = Cpu.CActive;
        if (a != _rtA) sink("A", a);
        if (y != _rtY) sink("Y", y);
        for (int index = 0; index < 16; index++)
        {
            uint value = Cpu.M[index];
            if (value != _rtM[index])
            sink("M" + Convert.ToString(index, 8), value);
        }
        if (r != _rtR) sink("R", r);
        if (cActive != _rtCActive) sink(cActive ? "C" : "CLEARC", c);

        _rtA = a;
        _rtY = y;
        _rtR = r;
        _rtC = c;
        _rtCActive = cActive;
        for (int index = 0; index < 16; index++)
        _rtM[index] = Cpu.M[index];
    }

    public bool Step()
    {
        long completed = 0;
        return Step(ref completed);
    }

    internal bool Step(ref long completed)
    {
        EnsureExecutionAllowed();
        DeliverCurrentEvents();
        bool idleCandidate = TryGetDubnaIdleTarget(out uint idleTarget, out uint idleCounter);
        bool stopped = Cpu.Step();
        if (!Cpu.LastStepCompleted) return stopped;
        // B1: одна выполненная инструкция = TicksPerInstruction тиков модельного времени.
        // Не влияет на наблюдаемую семантику уровня A (только учёт модельного времени).
        // The exact reference dispatcher idle loop (VLM 04440(15) taken, M15 incremented,
        // still at 04440 as a left half) advances straight to the next scheduled
        // event: this is the functional equivalent of reference idle wait and keeps the
        // guest-visible time-of-day from counting the delay loop's instructions.
        // Any other loop, including the finite pre-planner delay, keeps its timing.
        bool exactIdle = idleTarget == DispatcherIdleAddress;
        if (idleCandidate && !Cpu.RightInstruction && Cpu.K == idleTarget &&
            (!exactIdle ||
             Cpu.M[DispatcherIdleCounter] == ((idleCounter + 1) & ArchitectureConstants.AddrMask)))
        {
            // reference calls check_initial_setup only from idle wait, never from
            // ordinary instructions; the panel/time request must not be
            // injected at an arbitrary instruction boundary.
            IdleLoopReached?.Invoke();
            if (_scheduler.NextEventTick is ulong next && next > _clock.Tick)
                _clock.Advance(next - _clock.Tick);
            else
                _clock.Advance(TicksPerInstruction);
        }
        else
            _clock.Advance(TicksPerInstruction);
        completed++;
        EmitCompletedDiagnostics();
        DeliverCurrentEvents();
        return stopped;
    }

    internal void EmitCompletedDiagnostics()
    {
        if (StepTrace != null)
        {
            int k = (int)Cpu.K;
            StepTrace(k, Memory.Read((uint)k).Value);
        }
        if (RegisterTrace is not null) EmitRegisterTrace();
    }

    internal void EnsureExecutionAllowed()
    {
        if (Cpu.ExecutionProhibited)
        throw new InvalidOperationException("Machine execution inside a scheduler callback is not allowed.");
        if (Cpu.HasPreparedInstruction)
        throw new InvalidOperationException("The model owns a pending CPU instruction.");
    }

    private void DeliverCurrentEvents()
    {
        if (_scheduler.NextEventTick is ulong next && next <= _clock.Tick)
        _scheduler.DeliverCurrentEvents();
    }

    /// <summary>
    /// Executes a bounded batch through the same Step path. The counter advances
    /// only after a successful step, including STOP; exceptions leave it exact.
    /// </summary>
    /// <summary>
    /// Bounded hosted-supervisor JIT batch: normal instructions run through the
    /// opt-in hook while clock ticks, scheduled events and accounting stay aligned
    /// with the functional step path. Extracodes and STOP are left to the bridge.
    /// </summary>
    internal bool TryExecuteHostedJitBatch(IGuestJitHook hook, int maxInstructions,
        ref long instructionsExecuted, out bool handled)
    {
        EnsureExecutionAllowed();
        handled = false;
        if (maxInstructions <= 0) return false;
        DeliverCurrentEvents();
        if (Cpu.InstructionAccounting?.AtCycleLimit == true) return false;
        if (!Cpu.CanExecuteUnobservedBlock) return false;
        if (EnableDubnaIdleSkip && Cpu.Profile == ProcessorProfile.Supervisor &&
            TryGetDubnaIdleTarget(out _, out _))
            return false;
        if (Cpu.Supervisor is { Mode: not SupervisorMode.Mathematical })
            return false;
        var previousBlockStop = Cpu.UnobservedBlockStop;
        Cpu.UnobservedBlockStop = tick => _scheduler.NextEventTick is ulong next && tick >= next;
        try
        {
            int batch = maxInstructions;
            if (_scheduler.NextEventTick is ulong next)
            {
                if (next <= _clock.Tick) return false;
                batch = (int)Math.Min((ulong)batch, next - _clock.Tick);
            }
            if (batch <= 0) return false;
            long failedBefore = Cpu.FailedStepAttempts;
            int executed = Cpu.TryExecuteGuestJit(hook, batch, ref instructionsExecuted,
                ref _clock.TickReference, out bool stopped, out _);
            long failed = Cpu.FailedStepAttempts - failedBefore;
            handled = executed > 0 || failed > 0 || stopped;
            DeliverCurrentEvents();
            return handled;
        }
        finally { Cpu.UnobservedBlockStop = previousBlockStop; }
    }

    internal bool ExecuteBlock(int count, ref long instructionsExecuted, long cycleLimit = long.MaxValue) =>
        ExecuteBlock(count, ref instructionsExecuted, cycleLimit, long.MaxValue, out _);

    internal bool ExecuteBlock(int count, ref long instructionsExecuted, long cycleLimit,
        long attemptLimit, out long attempts)
    {
        EnsureExecutionAllowed();
        attempts = 0;
        bool trackAttempts = attemptLimit != long.MaxValue;
        var previousBlockStop = Cpu.UnobservedBlockStop;
        Cpu.UnobservedBlockStop = tick => _scheduler.NextEventTick is ulong next && tick >= next;
        try
        {
        var accounting = Cpu.InstructionAccounting;
        if (accounting is not null) accounting.CycleLimit = cycleLimit;
        long end = instructionsExecuted + count;
        while (instructionsExecuted < end && attempts < attemptLimit)
        {
            if (Cpu.Supervisor is { Mode: not SupervisorMode.Mathematical })
            {
                // Privileged supervisor/extracode/interrupt code keeps the exact
                // reference Step boundaries (idle-skip, devices, interrupts, faults).
                while (instructionsExecuted < end &&
                       Cpu.Supervisor is { Mode: not SupervisorMode.Mathematical })
                {
                    if (accounting?.AtCycleLimit == true) return false;
                    if (trackAttempts && attempts >= attemptLimit) return false;
                    if (Step(ref instructionsExecuted)) return true;
                    if (trackAttempts) attempts++;
                }
                return false;
            }
            DeliverCurrentEvents();
            if (accounting?.AtCycleLimit == true) return false;
            bool idleSensitive = EnableDubnaIdleSkip && Cpu.Profile == ProcessorProfile.Supervisor &&
                TryGetDubnaIdleTarget(out _, out _);
            if (StepTrace is null && RegisterTrace is null && Cpu.CanExecuteUnobservedBlock &&
                !idleSensitive)
            {
                int batch = (int)(end - instructionsExecuted);
                if (_scheduler.NextEventTick is ulong next)
                    batch = (int)Math.Min((ulong)batch, next - _clock.Tick);
                if (trackAttempts)
                    batch = (int)Math.Min((ulong)batch, (ulong)(attemptLimit - attempts));
                if (batch <= 0) return false;
                long batchEnd = instructionsExecuted + batch;
                long failedBefore = trackAttempts ? Cpu.FailedStepAttempts : 0;
                long completedBefore = instructionsExecuted;
                bool stopped = Cpu.ExecuteUnobservedBlock(batch,
                    ref instructionsExecuted, ref _clock.TickReference);
                if (trackAttempts)
                {
                    long failedDelta = Cpu.FailedStepAttempts - failedBefore;
                    long completedDelta = instructionsExecuted - completedBefore;
                    attempts += completedDelta + failedDelta;
                }
                DeliverCurrentEvents();
                if (stopped) return true;
                if (accounting?.AtCycleLimit == true) return false;
                if (instructionsExecuted == end) return false;
                if (trackAttempts && attempts >= attemptLimit) return false;
                if (instructionsExecuted == batchEnd) continue;
            }
            if (trackAttempts && attempts >= attemptLimit) return false;
            // Events may have installed hooks or modified the next instruction.
            // Recheck at the top after a completed batch; an extracode returns
            // without reaching its requested boundary and needs the ordinary step.
            bool stepStopped = Step(ref instructionsExecuted);
            if (trackAttempts) attempts++;
            if (stepStopped) return true;
            if (accounting?.AtCycleLimit == true) return false;
        }
        return false;
        }
        finally { Cpu.UnobservedBlockStop = previousBlockStop; }
    }

}
