using System;
using System.IO;
using System.Diagnostics;
using Besm6.Architecture.Isa;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Runtime.Diagnostics;
using Besm6.Processor.Cpu;
using Besm6.Architecture.Machine;

namespace Besm6.Runtime.Execution
{
    /// <summary>
    /// Единый bounded execution loop: instruction/wall-clock/hang/loop limits,
    /// arithmetic intercept, формирование LoadResult.
    /// </summary>
    internal sealed class ExecutionLoop
    {
        private readonly MachineCore _machine;
        private readonly ExtracodeHandler? _extracode;
        private readonly Action<string>? _verboseLog;
        private readonly Action<string>? _output;
        private readonly Action<string>? _progressOutput;
        private readonly HostedSupervisorBridge? _hostedSupervisor;

        public long InstructionLimit { get; set; } = 1_000_000_000L;
        /// <summary>Optional host safety bound, independent of successfully completed guest commands.</summary>
        public long? StepAttemptLimit { get; set; }
        public long WallClockLimitMs { get; set; } = 0;
        public bool LoopDetect { get; set; } = false;
        private long _instructionsExecuted;
        public long InstructionsExecuted => _instructionsExecuted;
        public bool HaltedByStop { get; private set; }
        private ExecutionSpeed _speed;
        public ExecutionSpeed Speed
        {
            get => _speed;
            set
            {
                if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
                _speed = value;
            }
        }
        public bool CollectStatistics { get; set; }
        public bool GuestClockEnabled { get; set; }
        public bool ProgressEnabled { get; set; }
        public ExecutionStatistics? Statistics { get; private set; }
        public Action<Opcode>? InstructionExecuted { get; set; }
        public Action<long>? ExecutionCheckpoint { get; set; }
        private ExecutionAccountingSession? _accounting;
        private long TotalCycles => _accounting?.TotalCycles ?? 0;
        private Timing.HostedOriginalTiming? _originalTiming;
        private double _originalTimeFactor = Timing.HostedTimingParameters.Default.ModelTimeFactor;
        private double _originalMathFactor = Timing.HostedTimingParameters.Default.MathFactor;
        internal double OriginalTimeFactor
        {
            get => _originalTimeFactor;
            set => _originalTimeFactor = Timing.HostedTimingParameters.PositiveFinite(value, nameof(OriginalTimeFactor));
        }
        internal double OriginalMathFactor
        {
            get => _originalMathFactor;
            set => _originalMathFactor = Timing.HostedTimingParameters.PositiveFinite(value, nameof(OriginalMathFactor));
        }
        private long PacingCycles => _originalTiming is { } timing ? checked((long)(timing.Nanoseconds / 100)) : TotalCycles;
        private double PacingSeconds => _originalTiming?.Seconds ?? ExecutionPacer.SecondsOf(TotalCycles);
        private IExecutionTimeSource? _guestHostClock;
        // Injectable host clock for deterministic verification; never drives machine events.
        internal IExecutionTimeSource? GuestHostTimeSource { get; set; }

        public Action<int, ulong>? InstructionTrace { get; set; }
        public Action<uint, bool, uint, uint>? InstructionTraceHook { get; set; }
        public Action<string, ulong>? RegisterTrace { get; set; }

        /// <summary>
        /// Полная типизированная трассировка исполненных инструкций для диагностики.
        /// Подписывается на хук процессора со снимками регистров.
        /// </summary>
        public Action<InstructionTraceRecord>? TypedInstructionTrace { get; set; }

        public ExecutionLoop(MachineCore machine, ExtracodeHandler extracode,
            Action<string>? verboseLog, Action<string>? output, Action<string>? progressOutput)
        {
            _machine = machine;
            _extracode = extracode;
            _verboseLog = verboseLog;
            _output = output;
            _progressOutput = progressOutput;
            _extracode.GuestTimeSeconds = ReadGuestTimeSeconds;
            if (machine.UsesHostedSupervisorServices) _hostedSupervisor = new(machine, extracode);
        }

        // STIME/CTIME (счетное время): the documented resolution is 0.02 s.
        // Hosted Dubna has one logical CPU clock; this does not model device overlap.
        private double ReadGuestTimeSeconds()
        {
            if (!GuestClockEnabled) return 0;
            if (_machine.ExecutionModel == MachineExecutionModel.Hardware && _machine.ExistingHardwareModel is { } hardware)
                return (hardware.Timeline.Now.Nanoseconds / 20_000_000UL) * 0.02;
            if (Speed == ExecutionSpeed.Virtual)
                return Math.Floor((_guestHostClock?.ElapsedSeconds ?? 0) * 50) * 0.02;
            if (_originalTiming is { } timing)
                return (timing.Nanoseconds / 20_000_000) * 0.02;
            return (TotalCycles / 200_000) * 0.02;
        }

        internal ExecutionLoop(MachineCore machine) => _machine = machine;

        public void InstallHook()
        {
            if (Routing == ExtracodeRouting.Guest)
            {
                if (_machine.UsesHostedSupervisorServices)
                    throw new InvalidOperationException("Guest-owned extracodes require a native supervisor machine, not hosted services.");
                // Leave the dispatch slot empty: DispatchSupervisor enters the
                // guest vector 0o140 + opcode for э50..э77 and long э20/э21.
                _machine.Cpu.ExtracodeDispatch = null;
                return;
            }
            _machine.Cpu.ExtracodeDispatch =
                (_extracode ?? throw new InvalidOperationException("No hosted extracode handler.")).Handle;
            _hostedSupervisor?.Prepare();
            if (_hostedSupervisor is not null) _machine.AttachHostedSupervisorBridge(_hostedSupervisor);
        }

        public ExtracodeRouting Routing { get; set; } = ExtracodeRouting.Hosted;

        public LoadResult Run()
        {
            _machine.EnsureExecutionAllowed();
            if (StepAttemptLimit is < 1) throw new ArgumentOutOfRangeException(nameof(StepAttemptLimit));
            Statistics = null;
            bool hostGuestClock = Speed == ExecutionSpeed.Virtual && GuestClockEnabled;
            bool countCycles = Speed == ExecutionSpeed.Original || CollectStatistics || (GuestClockEnabled && !hostGuestClock);
            _accounting = countCycles ? new ExecutionAccountingSession(_machine.Cpu) : null;
            Action<Opcode>? observer = InstructionExecuted;
            var diagnostics = new ExecutionDiagnosticsSession(_machine, this);
            var stopwatch = countCycles || hostGuestClock || WallClockLimitMs > 0 ? new Stopwatch() : null;
            long allocatedBefore = CollectStatistics ? GC.GetAllocatedBytesForCurrentThread() : 0;
            int gen0Before = CollectStatistics ? GC.CollectionCount(0) : 0;
            bool previousInstructionCache = _machine.Cpu.InstructionCacheEnabled;
            try
            {
                if (Speed == ExecutionSpeed.Original && _extracode is not null)
                    _originalTiming = new Timing.HostedOriginalTiming(_machine.Cpu.State, _machine.Cpu,
                        Timing.HostedTimingParameters.Default with { ModelTimeFactor = OriginalTimeFactor, MathFactor = OriginalMathFactor });
                _machine.Cpu.InstructionCacheEnabled = true;
                diagnostics.AttachFileTraceWriters();
                diagnostics.AttachInstructionObservers(null, _hostedSupervisor is null ? observer : null);
                return RunCore(stopwatch, diagnostics);
            }
            finally
            {
                stopwatch?.Stop();
                _guestHostClock = null;
                if (countCycles)
                    Statistics = new ExecutionStatistics(Speed, _accounting!.TotalInstructions, TotalCycles,
                        stopwatch!.Elapsed.TotalSeconds,
                        CollectStatistics ? GC.GetAllocatedBytesForCurrentThread() - allocatedBefore : 0,
                        CollectStatistics ? GC.CollectionCount(0) - gen0Before : 0,
                        StatisticalModelSeconds: _originalTiming?.Seconds);
                _originalTiming?.Dispose();
                _originalTiming = null;
                diagnostics.DetachExecutionObservers();
                _accounting?.Dispose();
                _machine.Cpu.InstructionCacheEnabled = previousInstructionCache;
                try { _extracode?.FinishOutput(); }
                finally { diagnostics.Dispose(); }
            }
        }

        private LoadResult RunCore(Stopwatch? wallStopwatch, ExecutionDiagnosticsSession diagnostics)
        {
            if (InstructionLimit < 0) throw new ArgumentOutOfRangeException(nameof(InstructionLimit));
            long limit = InstructionLimit == 0 ? long.MaxValue : InstructionLimit;
            long wallLimitMs = WallClockLimitMs;
            var pacer = Speed == ExecutionSpeed.Original
                ? new ExecutionPacer(new StopwatchExecutionTimeSource(wallStopwatch!)) : null;
            double? wallLimitSeconds = wallLimitMs > 0 ? wallLimitMs / 1000.0 : null;
            long nextCheckpoint = ExecutionPacer.CheckpointCycles;
            _instructionsExecuted = 0;
            HaltedByStop = false;
            long lastReport = 0;
            var progressOutput = ProgressEnabled ? _progressOutput : null;
            long? attemptLimit = StepAttemptLimit;
            long stepAttempts = 0;
            bool executeBlocks = !LoopDetect && progressOutput is null && _originalTiming is null &&
                _hostedSupervisor is null && (attemptLimit is null || _machine.Cpu.GuestJitHook is not null);
            bool hostedJitBatch = _hostedSupervisor is not null && _machine.Cpu.GuestJitHook is not null &&
                !LoopDetect && progressOutput is null && _originalTiming is null && attemptLimit is null &&
                InstructionExecuted is null && InstructionTrace is null && InstructionTraceHook is null &&
                RegisterTrace is null && TypedInstructionTrace is null;

            const int LoopWindow = 20_000;
            const int LoopRange = 16;
            long[]? kHistory = LoopDetect ? new long[LoopWindow] : null;
            int kHistIdx = 0;

            diagnostics.AttachRuntimeObservers();

            wallStopwatch?.Start();
            if (Speed == ExecutionSpeed.Virtual && GuestClockEnabled)
            {
                var source = GuestHostTimeSource ?? new StopwatchExecutionTimeSource(wallStopwatch!);
                _guestHostClock = new RelativeExecutionTimeSource(source, source.ElapsedSeconds);
            }
            while (InstructionsExecuted < limit && (attemptLimit is null || stepAttempts < attemptLimit.Value))
            {
                ExecutionCheckpoint?.Invoke(InstructionsExecuted);
                try
                {
                    bool stopped;
                    if (executeBlocks)
                    {
                        int count = (int)Math.Min(256, limit - InstructionsExecuted);
                        // Keep precisely the old wall-clock checkpoints, even after
                        // an exception interrupted the preceding block.
                        if (wallLimitMs > 0)
                            count = Math.Min(count, 4096 - (int)(InstructionsExecuted & 4095));
                        if (attemptLimit is not null)
                        {
                            long remainingAttempts = attemptLimit.Value - stepAttempts;
                            if (remainingAttempts <= 0) break;
                            stopped = _machine.ExecuteBlock(count, ref _instructionsExecuted,
                                pacer is null ? long.MaxValue : nextCheckpoint, remainingAttempts,
                                out long usedAttempts);
                            stepAttempts += usedAttempts;
                        }
                        else
                        {
                            stopped = _machine.ExecuteBlock(count, ref _instructionsExecuted,
                                pacer is null ? long.MaxValue : nextCheckpoint);
                        }
                    }
                    else
                    {
                        stepAttempts++;
                        if (_hostedSupervisor is null)
                            stopped = _machine.Step(ref _instructionsExecuted);
                        else
                        {
                            long remaining = limit - InstructionsExecuted;
                            int jitBatchLimit = remaining >= 256 ? 256 : (int)Math.Max(1, remaining);
                            stopped = _hostedSupervisor.Step(
                                ref _instructionsExecuted, hostedJitBatch, jitBatchLimit);
                        }
                        if (_hostedSupervisor is not null && _machine.Cpu.LastStepCompleted)
                            InstructionExecuted?.Invoke(_hostedSupervisor.LastOpcode);
                    }
                    if (pacer is not null && (stopped || PacingCycles >= nextCheckpoint))
                    {
                        if (!pacer.SynchronizeSeconds(PacingSeconds, wallLimitSeconds))
                            return LoadResult.StoppedByLimit(_machine.Cpu.K, InstructionsExecuted);
                        nextCheckpoint = PacingCycles + ExecutionPacer.CheckpointCycles;
                    }
                    if (stopped)
                    {
                        HaltedByStop = true;
                        return LoadResult.Halt(_machine.Cpu.K, InstructionsExecuted);
                    }

                    if (wallLimitMs > 0 && (InstructionsExecuted & 4095) == 0
                        && wallStopwatch!.ElapsedMilliseconds > wallLimitMs)
                    {
                        if (_verboseLog != null) _verboseLog("");
                        return LoadResult.StoppedByLimit(_machine.Cpu.K, InstructionsExecuted);
                    }

                    long currentK = kHistory is not null || progressOutput is not null ? _machine.Cpu.K : 0;
                    if (kHistory is not null)
                    {
                        kHistory[kHistIdx] = currentK;
                        kHistIdx = (kHistIdx + 1) % LoopWindow;
                    }

                    if (LoopDetect && InstructionsExecuted >= LoopWindow && (InstructionsExecuted % LoopWindow) == 0)
                    {
                        long minK = long.MaxValue, maxK = long.MinValue;
                        for (int i = 0; i < LoopWindow; i++)
                        {
                            long v = kHistory![i];
                            if (v < minK) minK = v;
                            if (v > maxK) maxK = v;
                        }
                        if ((maxK - minK) < LoopRange)
                        {
                            string diag = $"Loop detected: K stuck in range 0{minK:X4}-0{maxK:X4} " +
                                         $"for {LoopWindow / 1000}K+ instructions. " +
                                         "MONSYS is in an I/O wait/abort spin-loop (channel-done not signaled). " +
                                         "This is a known MONSYS kernel gap (same in reference model). " +
                                         "See ARCHITECTURE.md for the execution limits and compatibility boundaries.";
                            if (_verboseLog != null) _verboseLog($"\n  [LOOP] {diag}");
                            return LoadResult.Failed(diag, currentK, InstructionsExecuted);
                        }
                    }

                    if (progressOutput != null && InstructionsExecuted - lastReport >= 100_000)
                    {
                        lastReport = InstructionsExecuted;
                        progressOutput($"\r  [{InstructionsExecuted / 1000}K] K=0{currentK:X4}   ");
                    }
                }
                catch (ProcessorException ex)
                {
                    if (_machine.Cpu.Profile == ProcessorProfile.Supervisor && _hostedSupervisor is null) throw;
                    _machine.Cpu.StackCorrection();
                    _extracode?.FinishOutput();

                    if (string.IsNullOrEmpty(ex.Message))
                    {
                        _machine.Cpu.CanonPost(_machine.Cpu.K, _machine.Cpu.State.IsRightHalf);
                        if (pacer is not null && !pacer.SynchronizeSeconds(PacingSeconds, wallLimitSeconds))
                            return LoadResult.StoppedByLimit(_machine.Cpu.K, InstructionsExecuted);
                        HaltedByStop = true;
                        return LoadResult.Halt(_machine.Cpu.K, InstructionsExecuted);
                    }

                    if (_machine.Cpu.Intercept(ex.Message))
                    {
                        _machine.Cpu.CanonPost(_machine.Cpu.K, _machine.Cpu.State.IsRightHalf);
                        if (pacer is not null && PacingCycles >= nextCheckpoint)
                        {
                            if (!pacer.SynchronizeSeconds(PacingSeconds, wallLimitSeconds))
                                return LoadResult.StoppedByLimit(_machine.Cpu.K, InstructionsExecuted);
                            nextCheckpoint = PacingCycles + ExecutionPacer.CheckpointCycles;
                        }
                        if (_verboseLog != null)
                            _verboseLog($"\r  [INTERCEPT @ 0{_machine.Cpu.K:X4}] {ex.Message} → 0{_machine.Cpu.K:X4}\n");
                        continue;
                    }

                    _machine.Cpu.CanonPost(_machine.Cpu.K, _machine.Cpu.State.IsRightHalf);
                    if (_verboseLog != null) _verboseLog("");
                    return LoadResult.Failed(ex.Message, _machine.Cpu.K, InstructionsExecuted);
                }
            }
            if (_verboseLog != null) _verboseLog("");
            return LoadResult.StoppedByLimit(_machine.Cpu.K, InstructionsExecuted);
        }
    }
}
