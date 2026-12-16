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
using Besm6.Runtime.Timing;
using Besm6.Runtime.Timing.Calendar;
using Besm6.Runtime.Timing.Memory;

namespace Besm6.Runtime.Modeling;

internal sealed partial class HardwareProcessorModel
{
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
        if (InstructionCompleted is { } observer)
        {
            Delegate[] handlers = observer.GetInvocationList();
            if (handlers.Length > 1 || DiagnosticInstructionObserver is null ||
                !ReferenceEquals(handlers[0], DiagnosticInstructionObserver))
                return false;
        }
        else if (DiagnosticInstructionObserver is not null)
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

        bool supervisorProfile = _processor.Supervisor is not null;
        bool privilegedSupervisor = false;
        if (_processor.Supervisor is { } supervisor)
        {
            var snapshot = supervisor.Snapshot();
            if (snapshot.InstructionWatchActive || snapshot.OperandWatchActive ||
                snapshot.InstructionWatchDelay != 0 || !supervisor.AcceptsExternalInterrupt)
                return false;
            privilegedSupervisor = supervisor.Mode != SupervisorMode.Mathematical;
            if (supervisor.Io is { } io &&
                (io.PendingExternalInterrupts != 0 || io.PendingPeripheralInterrupt) &&
                (supervisor.Status.Flags & ControlUnitFlags.ExternalInterruptsBlocked) == 0)
                return false;
        }

        if (!jitHook.TryGetHardwareBlock(_processor, out CompiledJitBlock? block) || block is null)
            return false;
        JitBlockPlan plan = block.Plan;
        if (plan.InstructionCount == 0 || plan.InstructionCount > maxInstructions ||
            !plan.ExplicitInstructionFetches || !plan.NotifyInstructionCompletion)
            return false;
        foreach (JitInstruction instruction in plan.Instructions)
        {
            if (instruction.Opcode == Opcode.Stop)
                return false;
            if (privilegedSupervisor && !IsSafePrivilegedSupervisorInstruction(instruction))
                return false;
            bool arithmetic = MemoryInstructionExecutor.CanCaptureArithmetic(instruction.Opcode);
            bool data = MemoryInstructionExecutor.CanExecuteData(instruction.Opcode);
            bool control = IsAutomaticRegisterOrControl(instruction.Opcode) ||
                IsAutomaticSupervisorControl(instruction.Opcode);
            if (!arithmetic && !data && !control)
                return false;
        }

        if (Timeline.NextEventTime is { } nextEvent)
        {
            if (!TryComputeHardwareBlockUpperBound(configuration, plan, out ulong bound))
                return false;
            ulong available = nextEvent.Nanoseconds > Timeline.Now.Nanoseconds
                ? nextEvent.Nanoseconds - Timeline.Now.Nanoseconds : 0;
            // Strict inequality keeps any external event at the same instant out
            // of the batched interval and preserves same-time event ordering.
            if (available <= bound)
                return false;
        }

        var bufferSnapshot = _mappedMemory.CaptureHardwareBufferSnapshot();
        var bankSnapshot = _memoryPort.SnapshotBankAvailability();
        var overlay = new Dictionary<uint, MemoryWord50>();
        var hardwareMemory = new HardwareJitMemory(
            this, _mappedMemory, configuration, _memoryPort, overlay, Timeline.Now);
        bool ok;
        int done;
        JitInstruction lastInstruction;
        bool stopped;
        try
        {
            ok = jitHook.TryExecuteHardwareBlock(_processor, block, hardwareMemory,
                out done, out lastInstruction, out stopped);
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
            _memoryPort.RestoreBankAvailability(bankSnapshot);
            return false;
        }

        HardwareInstant finalTime = hardwareMemory.CurrentTime;
        if (finalTime.Nanoseconds < Timeline.Now.Nanoseconds)
        {
            _mappedMemory.RestoreHardwareBufferSnapshot(bufferSnapshot);
            _memoryPort.RestoreBankAvailability(bankSnapshot);
            return false;
        }
        foreach (var pair in overlay)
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

    private static bool IsSafePrivilegedSupervisorInstruction(JitInstruction instruction) =>
        instruction.Opcode is not (Opcode.Ati or Opcode.Sti or Opcode.Ita or Opcode.Its or
            Opcode.Mtj or Opcode.JPlusM or Opcode.Mod or Opcode.Ext or Opcode.Op33 or
            Opcode.Ij or Opcode.Op46 or Opcode.Op47) &&
        !((instruction.Opcode is Opcode.Vtm or Opcode.Utm) && instruction.Register == 0);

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

    private sealed class HardwareJitFallbackException : Exception
    {
    }

    private sealed class HardwareJitMemory : IHardwareJitMemory
    {
        private readonly HardwareProcessorModel _model;
        private readonly MappedMemoryBackend _backend;
        private readonly HardwareExecutionConfiguration _configuration;
        private readonly MramMemoryPort _port;
        private readonly Dictionary<uint, MemoryWord50> _overlay;
        private HardwareInstant _now;
        private HardwareInstant _fetchEnd;
        private HardwareInstant _dataStart;
        private HardwareInstant _operandReplyTime;
        private bool _operandRead;
        private bool _hasDataAccess;
        private Opcode _opcode;
        private bool _arithmetic;
        private bool _arithmeticImmediate;
        private bool _dataMemory;

        internal HardwareJitMemory(HardwareProcessorModel model, MappedMemoryBackend backend,
            HardwareExecutionConfiguration configuration, MramMemoryPort port,
            Dictionary<uint, MemoryWord50> overlay, HardwareInstant startTime)
        {
            _model = model;
            _backend = backend;
            _configuration = configuration;
            _port = port;
            _overlay = overlay;
            _now = startTime;
        }

        internal HardwareInstant CurrentTime => _now;
        public Action HardwareInstructionCompleted => CompleteInstruction;
        public int Size => _backend.Size;
        public bool RequiresExplicitInstructionFetch => true;
        public bool RequiresInstructionCompletionNotification => true;
        public bool SupportsNativeStop => false;
        public bool RequiresFingerprintValidation => true;
        public bool TracksZeroOperandAddress => true;

        public Word48 Read(uint address)
        {
            var (word, completion) = ReadOperand(address & 0x7FFF, _dataStart, false);
            _dataStart = completion;
            _hasDataAccess = true;
            if (_arithmetic && !_arithmeticImmediate && !_operandRead)
            {
                _operandReplyTime = completion;
                _operandRead = true;
            }
            return word;
        }

        public void Write(uint address, Word48 word)
        {
            HardwareInstant completion = StoreOperand(address & 0x7FFF, word, _dataStart);
            _dataStart = completion;
            _hasDataAccess = true;
        }

        public Word48 ReadInstruction(uint address) => _backend.PeekInstructionWord(address, false);

        public Word48 FetchInstructionForJit(uint address, bool rightHalf)
        {
            HardwareInstant requestTime = _now;
            var admission = _backend.AdmitHardwareRead(address, true, rightHalf);
            HardwareInstant completion;
            Word48 word;
            if (admission.BufferedWord is { } buffered)
            {
                completion = requestTime + _configuration.BufferHit;
                word = _backend.CompleteHardwareRead(admission, buffered);
            }
            else
            {
                if (admission.PhysicalAddress is not { } physical)
                    throw new HardwareJitFallbackException();
                completion = _port.ReserveFastOperation(physical, requestTime, false, out _);
                MemoryWord50 raw = SamplePhysical(physical);
                word = _backend.CompleteHardwareRead(admission, raw);
            }
            _fetchEnd = completion;
            _dataStart = completion;
            _operandReplyTime = default;
            _operandRead = false;
            _hasDataAccess = false;
            uint rawHalf = rightHalf
                ? (uint)(word.Value & 0xFFFFFFUL)
                : (uint)((word.Value >> 24) & 0xFFFFFFUL);
            var decoded = InstructionCodec.DecodeHalf(rawHalf);
            _opcode = decoded.Opcode;
            _arithmetic = MemoryInstructionExecutor.CanCaptureArithmetic(_opcode);
            _arithmeticImmediate = _opcode is Opcode.EPlusN or Opcode.EMinusN;
            _dataMemory = MemoryInstructionExecutor.CanExecuteData(_opcode);
            if (!_arithmetic && !_dataMemory &&
                !HardwareProcessorModel.IsAutomaticRegisterOrControl(_opcode) &&
                !_model.IsAutomaticSupervisorControl(_opcode))
                throw new HardwareJitFallbackException();
            return word;
        }

        public void PrefetchInstruction(uint address) { }

        private (Word48 Word, HardwareInstant Completion) ReadOperand(
            uint address, HardwareInstant requestTime, bool instruction)
        {
            var admission = _backend.AdmitHardwareRead(address, instruction, false);
            if (admission.BufferedWord is { } buffered)
            {
                HardwareInstant completion = requestTime + _configuration.BufferHit;
                Word48 word = _backend.CompleteHardwareRead(admission, buffered);
                return (word, completion);
            }
            if (admission.PhysicalAddress is not { } physical)
                throw new HardwareJitFallbackException();
            HardwareInstant ready = _port.ReserveFastOperation(physical, requestTime, false, out _);
            MemoryWord50 raw = SamplePhysical(physical);
            Word48 data = _backend.CompleteHardwareRead(admission, raw);
            return (data, ready);
        }

        private HardwareInstant StoreOperand(uint address, Word48 word, HardwareInstant requestTime)
        {
            var admission = _backend.AdmitHardwareStore(address, word);
            HardwareInstant local = requestTime + _configuration.BufferHit;
            if (admission.Kind == MemoryAddressKind.ZeroOperand)
                return local;
            if (admission.Kind == MemoryAddressKind.PanelRegister)
                throw new HardwareJitFallbackException();
            var acceptance = _backend.AcceptHardwareStore(admission, false);
            if (acceptance == BufferedStoreAcceptance.WaitingForSlot)
                throw new HardwareJitFallbackException();
            if (acceptance == BufferedStoreAcceptance.Accepted)
                return local;
            MappedWriteAdmission? publication = _backend.CaptureOldestHardwareWrite();
            if (publication is null)
                throw new HardwareJitFallbackException();
            HardwareInstant ready = _port.ReserveFastOperation(
                publication.PhysicalAddress, local, true, out _);
            _overlay[publication.PhysicalAddress] = publication.Entry.Word;
            if (!_backend.CompleteHardwareWrite(publication))
                throw new HardwareJitFallbackException();
            return ready;
        }

        private MemoryWord50 SamplePhysical(uint physical) =>
            _overlay.TryGetValue(physical, out var word)
                ? word : _backend.PhysicalMemory.ReadRaw(physical);

        private void CompleteInstruction()
        {
            HardwareInstant completion;
            if (_arithmetic)
            {
                ulong control = _configuration.ControlDuration(_opcode).Nanoseconds;
                ulong arithmetic = _configuration.ArithmeticDuration(_opcode).Nanoseconds;
                HardwareInstant controlDone = _fetchEnd + new HardwareDuration(control);
                HardwareInstant start;
                if (_arithmeticImmediate)
                {
                    start = _fetchEnd;
                }
                else
                {
                    if (!_operandRead)
                        throw new HardwareJitFallbackException();
                    ulong cycle = _configuration.ArithmeticCycle.Nanoseconds;
                    HardwareInstant accept = _operandReplyTime +
                        new HardwareDuration(checked(cycle + cycle / 2));
                    start = accept;
                }
                HardwareInstant arithmeticDone = start + new HardwareDuration(arithmetic);
                completion = arithmeticDone.Nanoseconds > controlDone.Nanoseconds
                    ? arithmeticDone : controlDone;
            }
            else if (_dataMemory)
            {
                if (!_hasDataAccess)
                    throw new HardwareJitFallbackException();
                ulong control = _configuration.ControlDuration(_opcode).Nanoseconds;
                HardwareInstant controlDone = _fetchEnd + new HardwareDuration(control);
                completion = _dataStart.Nanoseconds > controlDone.Nanoseconds
                    ? _dataStart : controlDone;
            }
            else
            {
                ulong control = _configuration.ControlDuration(_opcode).Nanoseconds;
                completion = _fetchEnd + new HardwareDuration(control);
            }
            if (completion.Nanoseconds < _fetchEnd.Nanoseconds)
                throw new HardwareJitFallbackException();
            _now = completion;
        }
    }
}
