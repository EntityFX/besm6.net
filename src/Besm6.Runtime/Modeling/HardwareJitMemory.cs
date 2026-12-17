using Besm6.Architecture.Isa;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Jit.Contracts;
using Besm6.Processor.Cpu;
using Besm6.Processor.Execution;
using Besm6.Processor.Memory;
using Besm6.Processor.Supervisor;
using Besm6.Runtime.Timing;
using Besm6.Runtime.Timing.Calendar;
using Besm6.Runtime.Timing.Memory;

namespace Besm6.Runtime.Modeling;

internal sealed class HardwareJitFallbackException : Exception
{
}

internal sealed class HardwareJitMemory : IHardwareJitMemory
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
        Dictionary<uint, MemoryWord50> overlay)
    {
        _model = model;
        _backend = backend;
        _configuration = configuration;
        _port = port;
        _overlay = overlay;
    }

    internal void Reset(HardwareInstant startTime)
    {
        _now = startTime;
        _fetchEnd = default;
        _dataStart = default;
        _operandReplyTime = default;
        _operandRead = false;
        _hasDataAccess = false;
        _opcode = default;
        _arithmetic = false;
        _arithmeticImmediate = false;
        _dataMemory = false;
    }

    internal HardwareInstant CurrentTime => _now;
    public Action HardwareInstructionCompleted => CompleteInstruction;
    public void ApplySupervisorAddressControls(uint address)
    {
        if (_model.Supervisor is { } supervisor)
            supervisor.Status = supervisor.Status.WithSupervisorAddressControls(address & 0x7FFF);
        else
            throw new InvalidOperationException("Supervisor address controls require a supervisor CPU.");
    }
    public void ApplySupervisorStatus(uint value)
    {
        if (_model.Supervisor is { } supervisor)
            supervisor.Status = new((ControlUnitFlags)(value & ControlUnitStatus.KnownMask));
        else
            throw new InvalidOperationException("Supervisor status requires a supervisor CPU.");
    }
    public bool TryReadSupervisorModifier(int register, out uint value)
    {
        if (_model.Supervisor is SupervisorControl supervisor)
        {
            value = register switch
            {
                23 => supervisor.JitSavedFlags,
                26 => supervisor.JitSpecial26,
                27 => supervisor.JitSpecial27,
                _ => 0,
            };
            return register is 23 or 26 or 27;
        }
        value = 0;
        return false;
    }
    public bool TryWriteSupervisorModifier(int register, uint value)
    {
        if (_model.Supervisor is SupervisorControl supervisor)
        {
            switch (register)
            {
                case 23: supervisor.JitSavedFlags = value; return true;
                case 26: supervisor.JitSpecial26 = value; return true;
                case 27: supervisor.JitSpecial27 = value; return true;
                default: return false;
            }
        }
        return false;
    }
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
        _model.PublishHostedCommand(address, rightHalf);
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
