using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Cpu;
using Besm6.Processor.Diagnostics;
using Besm6.Processor.Memory;

namespace Besm6.Processor.Supervisor;

/// <summary>
/// Untimed supervisor state from TO-8 §§3.55–3.60, 6.16, 6.35 and 7.5–7.21.
/// This is not a model of overlapped RK/RR acceptance or asynchronous arithmetic unit execution.
/// </summary>
/// <remarks>
/// Naming: C (C#) = M20/MOD (octal 020; decimal register 16) = reference M[MOD];
/// CActive (ProcessorState) = RUU_MOD_RK. A probe printing decimal M[13]
/// shows reference M15 (octal 017), not M13.
/// </remarks>
public sealed class SupervisorControl : ISupervisorControl
{
    public const uint SavedFlagsMask = 0x73F;
    public const uint SavedRightHalf = 0x100;
    public const uint SavedNextInstruction = 0x200;
    /// <summary>
    /// RUU_MOD_RK / SPSW_MOD_RK (saved-flags 0x10): C (M20/MOD, octal 020;
    /// decimal index 16) is armed as the next-instruction address modifier.
    /// </summary>
    public const uint SavedAddressModification = 0x10;
    /// <summary>PSW bits written by extracode entry: PSW_INTR_DISABLE|MMAP|PROT|INTR_HALT.</summary>
    public const uint ExtracodeStatus = 0x407;
    private readonly IMutableProcessorState _state;
    private readonly MappedMemoryBackend _memory;
    private readonly uint[] _special = new uint[32];
    private ControlUnitStatus _status;
    private SupervisorMode _mode;
    private int _instructionWatchDelay;
    private bool _instructionWatchActive;
    private bool _operandWatchActive;

    internal SupervisorControl(IMutableProcessorState state, MappedMemoryBackend memory)
    {
        _state = state;
        _memory = memory;
        memory.InstructionAccessAdmitted = (request, _) => CheckInstructionAccess(request);
        memory.OperandAccessAdmitted = CheckOperandAccess;
        ResetCpu();
    }

    public ISupervisorIo? Io { get; set; }
    /// <summary>Diagnostic hook: pre-entry PC, PSW, SPSW, mode and CActive.</summary>
    public Action<string>? EntryTrace { get; set; }
    public ulong InternalInterrupts { get; private set; }
    public uint SavedFlags => _special[23];
    public bool IsSupervisor => Mode != SupervisorMode.Mathematical;
    public bool ArithmeticStopBlocked { get; private set; } = true;
    private bool _internalInterruptGuard; // reference iintr: 1 until one instruction completes
    public bool AcceptsExternalInterrupt => !_internalInterruptGuard;
    internal bool FastInstructionWatchActive => _instructionWatchActive;
    internal bool FastOperandWatchActive => _operandWatchActive;
    internal int FastInstructionWatchDelay => _instructionWatchDelay;
    internal uint JitSavedFlags { get => _special[23]; set => _special[23] = value & SavedFlagsMask; }
    internal uint JitSpecial26 { get => _special[26]; set => _special[26] = value & 0x7FFF; }
    internal uint JitSpecial27 { get => _special[27]; set => _special[27] = value & 0x7FFF; }
    /// <summary>Host panel configuration, not a guest M17 flag (TO-8 §3.61).</summary>
    public bool PanelStopEnabled { get; set; } = true;

    /// <summary>Software bootstrap, preserving memory, RP/RZ, buffers and attached IO.</summary>
    public void ResetCpu()
    {
        Array.Clear(_special);
        InternalInterrupts = 0;
        ArithmeticStopBlocked = true;
        _internalInterruptGuard = false;
        _instructionWatchActive = _operandWatchActive = false;
        _instructionWatchDelay = 0;
        // reference model reset: M[PSW] = MMAP|PROT|INTR_HALT|CHECK_HALT|INTR_DISABLE
        // (0o2017 = 0x40F), M[SPSW] = MMAP|PROT|EXTRACODE|INTR_DISABLE
        // (0o2007 = 0x407), RUU = RUU_EXTRACODE | RUU_AVOST_DISABLE.
        Status = new((ControlUnitFlags)0x40F);
        _special[23] = 0x407;
        Mode = SupervisorMode.Extracode;
        // Cold reset clears ПКЛ/ПКП: stores form command words (control = INSN).
        _memory.InvertLeftStoreControl = false;
        _memory.InvertRightStoreControl = false;
    }

    public ControlUnitStatus Status
    {
        get => _status;
        set { _status = value; _memory.ApplyControlStatus(value); }
    }

    public SupervisorMode Mode
    {
        get => _mode;
        set
        {
            if ((value & ~(SupervisorMode.Extracode | SupervisorMode.Interrupt)) != 0)
                throw new ArgumentOutOfRangeException(nameof(value));
            _mode = value;
            _memory.Supervisor = value != SupervisorMode.Mathematical;
        }
    }

    public uint ReadModifier(int register)
    {
        ValidateRegister(register);
        if (register < 16) return register == 0 ? 0 : _state.M[register];
        RequireSupervisor();
        if (register == 16) return _state.C;
        if (register is 17 or 28 or 29)
            throw new ProcessorException("Illegal instruction: special modifier is write-only (TO-8 §§7.8, 7.19, 7.21).");
        if (register is 23 or 26 or 27) return _special[register];
        throw Unsupported(register);
    }

    public void WriteModifier(int register, uint value)
    {
        ValidateRegister(register);
        value &= 0x7FFF;
        if (register < 16) { if (register != 0) _state.M[register] = value; return; }
        RequireSupervisor();
        switch (register)
        {
            case 16: _state.C = value; break;
            case 17: Status = new((ControlUnitFlags)(value & ControlUnitStatus.KnownMask)); break;
            case 23: _special[23] = value & SavedFlagsMask; break;
            case 26: case 27: _special[register] = value; break;
            case 28:
            case 29:
                // The comparison address retains the assignment mode at its write.
                _special[register] = value | (Status.AssignmentBlocked ? 0x8000u : 0);
                if (register == 28)
                {
                    _instructionWatchActive = true;
                    // The write instruction completes too; four subsequent instructions
                    // must then complete before comparison can cause an interrupt (§6.7).
                    _instructionWatchDelay = 5;
                }
                else _operandWatchActive = true;
                break;
            default: throw Unsupported(register);
        }
    }

    public uint GetComparisonAddress(int register)
    {
        if (register is not (28 or 29)) throw new ArgumentOutOfRangeException(nameof(register));
        return _special[register];
    }

    public void CheckInstructionAccess(MemoryRequestAddress request)
    {
        if (_instructionWatchActive && _instructionWatchDelay == 0 &&
            _special[28] == request.EncodedValue)
            throw new HardwareWatchException(1UL << 11);
    }

    public void CheckOperandAccess(MemoryRequestAddress request, bool write)
    {
        if (request.Address == 0) return;
        bool watchWrite = (Status.Flags & ControlUnitFlags.MatchWriteAddress) != 0;
        if (_operandWatchActive && watchWrite == write && _special[29] == request.EncodedValue)
            throw new HardwareWatchException(1UL << (write ? 16 : 15));
    }

    public void CompletedInstruction()
    {
        _internalInterruptGuard = false; // reference iintr = 0 after cpu_one_inst
        if (_instructionWatchDelay > 0) _instructionWatchDelay--;
    }

    /// <summary>SpecialRegisters[i] denotes M(16+i); the returned array is a copy.</summary>
    public SupervisorSnapshot Snapshot()
    {
        var registers = _special.AsSpan(16, 16).ToArray();
        registers[0] = _state.C;
        registers[1] = Status.EncodedControls;
        return new(Status, Mode, InternalInterrupts, registers, ArithmeticStopBlocked,
            PanelStopEnabled, _instructionWatchActive, _operandWatchActive, _instructionWatchDelay);
    }

    public void EnterExtracode(uint opcode, uint effectiveAddress, uint returnWord)
    {
        TraceEntry("extracode", opcode);
        uint vector = opcode switch
        {
            >= 0x28 and <= 0x3F => 0x140 + opcode,
            0x80 => 0x170,
            0x88 => 0x171,
            _ => throw new ArgumentOutOfRangeException(nameof(opcode))
        };
        // reference stop_as_extracode: SPSW keeps only PSW{INTR,MMAP,PROT}_DISABLE
        // plus the current supervisor mode; right half and M16 modification are
        // deliberately not saved. ERET is the next word, M14 receives Aex.
        _special[23] = CaptureStatusAndSupervisor();
        _special[26] = returnWord & 0x7FFF;
        _state.M[14] = effectiveAddress & 0x7FFF;
        Enter(vector, SupervisorMode.Extracode, haltOnEntry: true);
    }

    public void EnterExternal()
    {
        if (Io is { PendingPeripheralInterrupt: true }) Io.LatchPeripheralInterrupt();
        TraceEntry("external", 0);
        // reference op_int_2: SPSW keeps the PSW address-control bits, the current
        // supervisor mode and MOD_RK. It does not save the right-half flag,
        // because external interrupts are accepted only at a left-half boundary.
        _special[23] = CaptureStatusAndSupervisor() |
            (_state.CActive ? SavedAddressModification : 0);
        _special[27] = _state.K & 0x7FFF;
        Enter(0x141, SupervisorMode.Interrupt);
    }

    // РГПр — главный регистр прерывания. Cause storage is distinct from UU acceptance.
    public void LatchInternalCause(ulong interruptFlags) =>
        InternalInterrupts |= interruptFlags & Word48.Mask48;

    // УУ — устройство управления. Shared stop policy for serial faults and hardware input.
    public event Action<ulong, uint, uint>? InternalInterruptAccepted;

    public void AcceptInternalInterrupt(ulong signal, uint returnWord, uint savedFlags)
    {
        InternalInterruptAccepted?.Invoke(signal, returnWord, savedFlags);
        bool arithmetic = (signal & (3UL << 21)) != 0;
        bool control = (signal & ((1UL << 20) | (1UL << 14))) != 0;
        // reference STOP_OPERAND_PROT deliberately ignores PSW_INTR_HALT (ПоП):
        // ДИСПАК keeps ПоП set, and SERP touches a foreign page on start.
        bool operandProtection = (signal & (1UL << 19)) != 0 && (signal & (1UL << 20)) == 0;
        ControlUnitFlags stop = arithmetic ? ControlUnitFlags.StopOnInternalInterrupt | ControlUnitFlags.StopOnControlInterrupt :
            control ? ControlUnitFlags.StopOnControlInterrupt : ControlUnitFlags.StopOnInternalInterrupt;
        if (!operandProtection && (!arithmetic || !ArithmeticStopBlocked) && (Status.Flags & stop) != 0)
            throw new SupervisorHaltException(signal);
        bool doubleInterrupt = _internalInterruptGuard;
        _internalInterruptGuard = true;
        EnterInternal(signal, returnWord, savedFlags);
        if (doubleInterrupt)
            throw new ProcessorException("Double interrupt");
    }

    public void EnterInternal(ulong interruptFlags, uint returnWord, uint savedFlags)
    {
        TraceEntry("internal", returnWord, interruptFlags);
        LatchInternalCause(interruptFlags);
        _special[23] = (CaptureFlags() & ~(SavedRightHalf | SavedNextInstruction)) |
            (savedFlags & (SavedRightHalf | SavedNextInstruction | 0x30u));
        _special[27] = returnWord & 0x7FFF;
        Enter(0x140, SupervisorMode.Interrupt);
    }

    public void ReturnFromInterrupt(uint instructionRegister)
    {
        if (!IsSupervisor) throw new ProcessorException("Return from interrupt requires supervisor mode.");
        uint saved = _special[23];
        // reference iret: keep only PSW_WRITE_WATCH from the current PSW; the saved
        // SPSW supplies the address-control bits and the supervisor mode.
        Status = new((ControlUnitFlags)((Status.EncodedControls & (uint)ControlUnitFlags.MatchWriteAddress) |
            (saved & ControlUnitStatus.AddressControlMask)));
        Mode = (SupervisorMode)((saved >> 2) & 3);
        // reference PC = M[(reg & 3) | 030]: M030..M033 select ERET/IRET/IBP/DWP.
        _state.K = _special[24 + ((int)instructionRegister & 3)];
        _state.IsRightHalf = (saved & SavedRightHalf) != 0;
        // reference restores next_mod = M[MOD] for SPSW_MOD_RK; a zero value clears
        // MOD_RK at the end of the instruction (addr 0 is not a modifier).
        _state.CActive = (saved & SavedAddressModification) != 0 && _state.C != 0;
    }

    public Word48 ReadRegister(uint address)
    {
        RequireSupervisor();
        uint register = address & 0x7F;
        if (register < 8)
            // reference mmu_getcache returns BRZ[i] & BITS48 with no control check.
            return _memory.ReadOperandBufferRegister((int)register).Data;
        if (register == 0x1F)
            return new(InternalInterrupts | (Io?.ReadRegister(register).Value ?? 0));
        // reference cmd_002 treats every other read selector as an invalid special
        // register and leaves ACC unchanged (including 0230/0231).
        return _state.A;
    }

    public void WriteRegister(uint address, Word48 value)
    {
        RequireSupervisor();
        uint register = address & 0x7F;
        if (register < 8)
        {
            _memory.WriteOperandBufferRegister((int)register, value);
            return;
        }
        if (register is >= 0x10 and <= 0x17)
        {
            // Guest software must publish BRZ before changing RP (TO-8 §4.24).
            _memory.Assignment.ValidateImportAssignmentGroup(register & 7, value);
            _memory.GuestAssignmentChanging();
            _memory.Assignment.ImportAssignmentGroup(register & 7, value);
            return;
        }
        if (register is >= 0x18 and <= 0x1B)
        {
            _memory.Assignment.ImportProtectionGroup(register & 3, value);
            EntryTrace?.Invoke($"rz group={register & 3} A=0o{Convert.ToString((long)value.Value, 8)} " +
                $"mask=0o{Convert.ToString((long)_memory.Assignment.OperandProtectionMask, 8)} " +
                $"K=0o{Convert.ToString(_state.K, 8)} H={(_state.IsRightHalf ? 1 : 0)}");
            return;
        }
        if (register is >= 0x40 and <= 0x5F)
        {
            ArithmeticStopBlocked = (register & 1) != 0;
            _memory.InvertRightStoreControl = (register & 2) != 0;
            _memory.InvertLeftStoreControl = (register & 4) != 0;
            return;
        }
        if (register == 0x1F)
        {
            InternalInterrupts &= value.Value;
            Io?.WriteRegister(register, value);
            return;
        }
        if (register == 0x1E)
        {
            // MGRP is owned by the peripheral controller (REG 036).
            Io?.WriteRegister(register, value);
            return;
        }
        if (register == 0x1D)
        {
            // REG 035 (octal) is CalComp plotter output; absent plotter is a no-op.
            Io?.WriteRegister(register, value);
            return;
        }
        // 010-017 and all other addresses not listed by reference cmd_002 are silent no-ops.
    }

    /// <summary>
    /// reference SPSW base: (M[PSW] & (INTR|MMAP|PROT)_DISABLE) | IS_SUPERVISOR(RUU).
    /// The caller adds the half/next/M16 bits that the specific entry keeps.
    /// </summary>
    private uint CaptureStatusAndSupervisor() =>
        (Status.EncodedControls & ControlUnitStatus.AddressControlMask) | ((uint)Mode << 2);

    private void TraceEntry(string kind, uint tag, ulong signal = 0) => EntryTrace?.Invoke(
        $"{kind} tag=0o{Convert.ToString(tag, 8)} sig=0o{Convert.ToString((long)signal, 8)} " +
        $"K=0o{Convert.ToString(_state.K, 8)} " +
        $"H={(_state.IsRightHalf ? 1 : 0)} PSW=0o{Convert.ToString(Status.EncodedControls, 8)} " +
        $"SPSW=0o{Convert.ToString(_special[23], 8)} mode={Mode} CA={(_state.CActive ? 1 : 0)} " +
        $"RZ=0o{Convert.ToString((long)_memory.Assignment.OperandProtectionMask, 8)} " +
        $"PB={(Status.ProtectionBlocked ? 1 : 0)}");

    /// <summary>
    /// Interrupt-entry SPSW base including the current half and the M20/MOD
    /// (decimal index 16) modification flag.
    /// </summary>
    private uint CaptureFlags() => CaptureStatusAndSupervisor() |
        (_state.CActive ? SavedAddressModification : 0) |
        (_state.IsRightHalf ? SavedRightHalf : 0);

    private void Enter(uint vector, SupervisorMode mode, bool haltOnEntry = false)
    {
        // Extracode entry replaces PSW with 0o2007 (interrupt, mmap and
        // protection disabled, stop on internal interrupt); interrupt entry
        // only ORs the three address-control disables into the current PSW.
        Status = haltOnEntry
            ? new((ControlUnitFlags)ExtracodeStatus)
            : new((ControlUnitFlags)(Status.EncodedControls | ControlUnitStatus.AddressControlMask));
        Mode = mode;
        _state.K = vector;
        _state.IsRightHalf = false;
        _state.CActive = false;
    }

    private void RequireSupervisor()
    {
        if (!IsSupervisor) throw new ProcessorException("Illegal instruction: register access requires supervisor mode.");
    }
    private static NotSupportedException Unsupported(int register) => new($"Special modifier {register} is not implemented.");
    private static void ValidateRegister(int register)
    {
        if (register is < 0 or > 31) throw new ArgumentOutOfRangeException(nameof(register));
    }
}
