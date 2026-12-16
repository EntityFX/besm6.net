using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.State;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Cpu;
using Besm6.Processor.Diagnostics;
using Besm6.Processor.Memory;
using Besm6.Processor.Supervisor;

namespace Besm6.Processor.Execution;

public sealed partial class InstructionExecutor
{
    // Functional serial boundaries. Prefetch/overlap fault positions belong to stage 5.
    private bool ExecuteSupervisor()
    {
        var supervisor = _processor.Supervisor!;
        if (supervisor.Io is { } io &&
            (io.PendingExternalInterrupts != 0 || io.PendingPeripheralInterrupt) &&
            !_state.IsRightHalf &&
            (supervisor.Status.Flags & ControlUnitFlags.ExternalInterruptsBlocked) == 0 &&
            supervisor.AcceptsExternalInterrupt)
            supervisor.EnterExternal();
        uint start = _state.K;
        bool right = _state.IsRightHalf;
        try
        {
            bool stopped = ExecuteCore();
            supervisor.CompletedInstruction();
            return stopped;
        }
        catch (Exception failure) when (IsSupervisorGuestFailure(failure))
        {
            return HandleSupervisorFailure(supervisor, failure, start, right);
        }
    }

    internal static bool IsSupervisorGuestFailure(Exception failure) => failure is
        HardwareWatchException or MemoryProtectionException or MemoryControlException ||
        failure is ProcessorException cpuFailure &&
        (cpuFailure.Message.StartsWith("Illegal instruction", StringComparison.Ordinal) ||
         cpuFailure.Message.StartsWith("Unknown instruction", StringComparison.Ordinal) ||
         cpuFailure.Message == "Division by zero" || cpuFailure.Message == "Arithmetic overflow");

    private bool HandleSupervisorFailure(ISupervisorControl supervisor, Exception exception, uint start, bool right)
    {
        var fault = DescribeSupervisorFailure(exception, start, right);
        return InterruptFailedStep(supervisor, fault.Signal, fault.ReturnWord, fault.Flags);
    }

    internal bool HandleSupervisorFailureForJit(Exception exception, uint start, bool right) =>
        HandleSupervisorFailure(_processor.Supervisor!, exception, start, right);

    private readonly record struct SupervisorFailureDescription(ulong Signal, uint ReturnWord, uint Flags);

    private SupervisorFailureDescription DescribeSupervisorFailure(Exception exception, uint start, bool right)
    {
        switch (exception)
        {
            case HardwareWatchException failure:
            {
                bool command = failure.Signal == (1UL << 11);
                return new(failure.Signal,
                    command && !right ? start : ArchitectureConstants.NormalizeAddress(start + 1),
                    command ? (right ? 0x200u : 0x300u) : (right ? 0x300u : 0x200u));
            }
            case MemoryProtectionException failure:
            {
                bool command = failure.AccessKind is MemoryAccessKind.InstructionLeft or MemoryAccessKind.InstructionRight;
                ulong signal = command ? 1UL << 13 : (1UL << 19) | ((ulong)failure.MathematicalPage << 4);
                uint saved = command ? (right ? 0x200u : 0x300u) : (right ? 0x300u : 0x200u);
                return new(signal,
                    command && !right ? start : ArchitectureConstants.NormalizeAddress(start + 1), saved);
            }
            case MemoryControlException failure:
            {
                bool command = failure.AccessKind is MemoryAccessKind.InstructionLeft or MemoryAccessKind.InstructionRight;
                bool registerRead = ((Opcode)((_state.RawInstruction >> 12) & 0x3F)) == Opcode.Mod &&
                    (_state.EffectiveAddress & 0x7F) < 8;
                var backend = _memory.MappedBackend!;
                var fault = backend.LastFault;
                bool buffered = !registerRead && fault is { Source: MemoryFaultSource.OperandBuffer };
                ulong detail = registerRead ? failure.PhysicalAddress & 7 : buffered ?
                    (ulong)backend.FindOperandBufferRegister(fault!.Value.Request) : 8UL | (failure.PhysicalAddress & 7);
                ulong signal = command ? 1UL << 14 : (1UL << 20) |
                    detail;
                return new(signal, right ? ArchitectureConstants.NormalizeAddress(start + 1) : start,
                    right ? 0u : 0x100u);
            }
            case ProcessorException failure:
            {
                // reference STOP_OVFL/STOP_DIVZERO: GRP_OVERFLOW|GRP_RAM_CHECK and
                // GRP_DIVZERO|GRP_RAM_CHECK (GRP bit 4 is shared by both causes).
                ulong signal = failure.Message == "Division by zero" ? (7UL << 20) | 0x8UL :
                    failure.Message == "Arithmetic overflow" ? (3UL << 20) | 0x8UL : 1UL << 12;
                return new(signal, right ? ArchitectureConstants.NormalizeAddress(start + 1) : start,
                    right ? 0u : 0x100u);
            }
            default: throw new InvalidOperationException("Not a supervisor guest failure.", exception);
        }
    }


    private bool InterruptFailedStep(ISupervisorControl supervisor, ulong signal, uint returnWord, uint flags)
    {
        // reference instruction loop fault handler: M[017] += corr_stack runs before
        // op_int_1/stop, so a fault after a stack pre-decrement publishes it.
        _processor.StackCorrection();
        _processor.CancelInstructionTrace();
        _processor.LastStepCompleted = false;
        _processor.RecordFailedStepAttempt();
        supervisor.AcceptInternalInterrupt(signal, returnWord, flags);
        return false;
    }

    private InstructionOutcome DispatchSupervisor(ISupervisorControl supervisor, ref ExecutionFrame frame)
    {
        Opcode opcode = frame.Instruction.Opcode;
        int reg = frame.Instruction.Register;
        uint ea = ArchitectureConstants.NormalizeAddress(frame.Address + _state.M[reg]);
        if (ExtracodeInstructionExecutor.CanExecute(opcode))
        {
            supervisor.EnterExtracode((uint)opcode, ea,
                ArchitectureConstants.NormalizeAddress(_state.K + (_state.IsRightHalf ? 1u : 0u)));
            frame.RegistersInState = true;
            frame.UpdateModificationRegister = false;
            return InstructionOutcome.Continue;
        }
        bool privileged = supervisor.Mode != SupervisorMode.Mathematical;
        if (opcode == Opcode.Stop && !privileged)
        {
            // reference cpu.c STOP: supervisor mode always halts; mathematical mode
            // halts nothing and either no-ops under ПоК or vectors as Э63 (0o563).
            if ((supervisor.Status.Flags & ControlUnitFlags.StopOnControlInterrupt) == 0)
            {
                supervisor.EnterExtracode(0x33, ea,
                    ArchitectureConstants.NormalizeAddress(_state.K + (_state.IsRightHalf ? 1u : 0u)));
                frame.UpdateModificationRegister = false;
            }
            frame.RegistersInState = true;
            return InstructionOutcome.Continue;
        }
        if (opcode is Opcode.Mod or Opcode.Ext or Opcode.Op33 or Opcode.Ij)
        {
            if (!privileged) throw new ProcessorException("Illegal instruction: supervisor command in mathematical mode");
            _state.EffectiveAddress = ea;
            if (opcode == Opcode.Mod)
            {
                if ((ea & 0x80) != 0) { frame.A = supervisor.ReadRegister(ea).Value; _state.SetLogical(); }
                else supervisor.WriteRegister(ea, new(frame.A));
            }
            else if (opcode == Opcode.Ext)
            {
                var io = supervisor.Io ?? throw new NotSupportedException("No supervisor peripheral controller.");
                if (!io.Ext32Enabled)
                {
                    // reference cpu.c opcode 032 (KADOPAM/DKS) when ext32 is off.
                    // BBIT(19) is the short-format 070000 extension bit; it selects write.
                    bool write = (_state.RawInstruction & (1u << 18)) != 0;
                    if (write)
                    {
                        uint dksAddress = ArchitectureConstants.NormalizeAddress(
                            (frame.Address & 0xFFF) + _state.M[reg]);
                        io.WriteKadopam(dksAddress, new(frame.A));
                    }
                    else
                    {
                        frame.A = io.ReadKadopam(ea).Value;
                        _state.SetLogical();
                    }
                }
                else if ((ea & 0x800) != 0) { frame.A = io.ReadDevice(ea).Value; _state.SetLogical(); }
                else io.WriteDevice(ea, new(frame.A));
            }
            else if (opcode == Opcode.Op33)
            {
                var io = supervisor.Io ?? throw new NotSupportedException("No supervisor peripheral controller.");
                if ((ea & 0x800) != 0) { frame.A = io.ReadDevice(ea).Value; _state.SetLogical(); }
                else io.WriteDevice(ea, new(frame.A));
            }
            else
            {
                supervisor.ReturnFromInterrupt((uint)reg);
                frame.RegistersInState = true;
                frame.UpdateModificationRegister = false;
            }
            return InstructionOutcome.Continue;
        }
        if (opcode is Opcode.Op46 or Opcode.Op47)
        {
            if (!privileged) throw new ProcessorException("Illegal instruction: unused command in mathematical mode");
            uint target = frame.Address & 15;
            // reference cpu.c uses the decoded 15-bit address (Aex), including the
            // short-format 070000..077777 extension, not only the low 12 bits.
            uint value = frame.Address;
            if (opcode == Opcode.Op47) value += _state.M[target];
            _state.M[target] = ArchitectureConstants.NormalizeAddress(value);
            _state.M[0] = 0;
            _state.EffectiveAddress = frame.Address;
            frame.RegistersInState = true;
            return InstructionOutcome.Continue;
        }
        if (privileged && reg == 0 && opcode is Opcode.Vtm or Opcode.Utm)
        {
            supervisor.Status = supervisor.Status.WithSupervisorAddressControls(frame.Address);
            frame.RegistersInState = true;
            return InstructionOutcome.Continue;
        }
        if (privileged && opcode is >= Opcode.Ati and <= Opcode.JPlusM)
        {
            if (opcode == Opcode.Sti) return _memoryInstructions.ExecuteSti(ref frame);
            if (opcode == Opcode.Its) return _memoryInstructions.ExecuteIts(ref frame);
            uint target = (opcode is Opcode.Mtj or Opcode.JPlusM ? frame.Address : ea) & 31;
            _state.EffectiveAddress = target;
            if (opcode == Opcode.Ati)
            {
                uint value = ArchitectureConstants.NormalizeAddress((uint)frame.A);
                supervisor.WriteModifier((int)target, value);
            }
            else if (opcode == Opcode.Ita)
            {
                frame.A = supervisor.ReadModifier((int)target);
                _state.SetLogical();
            }
            else
            {
                uint value = _state.M[reg];
                if (opcode == Opcode.JPlusM && target < 16) value += supervisor.ReadModifier((int)target);
                supervisor.WriteModifier((int)target, ArchitectureConstants.NormalizeAddress(value));
            }
            return InstructionOutcome.Continue;
        }
        return Dispatch(ref frame);
    }
}
