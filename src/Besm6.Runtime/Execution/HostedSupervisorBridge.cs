using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Supervisor;

namespace Besm6.Runtime.Execution;

/// <summary>Explicit runtime bridge, not a processor instruction implementation.
/// The unchanged CPU performs its real extracode entry; the host serves it and
/// restores the saved context using the existing supervisor return operation.</summary>
internal sealed class HostedSupervisorBridge(MachineCore machine, ExtracodeHandler services)
{
    public Opcode LastOpcode { get; private set; }

    public void Prepare()
    {
        if (!machine.UsesHostedSupervisorServices ||
            (machine.ExecutionModel == Machine.MachineExecutionModel.Hardware &&
             !machine.AllowsHardwareWithHostedServices))
            throw new InvalidOperationException("Hosted supervisor services require the explicit hosted machine.");
        var supervisor = machine.Cpu.Supervisor!;
        // The loader is an external operator: create an unprivileged job context,
        // stop on unexpected faults and leave external hardware interrupts blocked.
        supervisor.Mode = SupervisorMode.Interrupt;
        supervisor.WriteRegister(0x40, Word48.Zero);
        supervisor.Status = new(ControlUnitFlags.ProtectionBlocked | ControlUnitFlags.ExternalInterruptsBlocked |
            ControlUnitFlags.StopOnInternalInterrupt | ControlUnitFlags.StopOnControlInterrupt);
        supervisor.Mode = SupervisorMode.Mathematical;
    }

    /// <summary>Publish a pending generated command for the instruction at address.</summary>
    public void PublishCommand(uint address, bool right)
    {
        var memory = machine.MappedMemory!;
        var request = new MemoryRequestAddress(address, false);
        int pending = memory.FindOperandBufferRegister(request);
        if (pending >= 0)
        {
            // The historical hosted toolchain generates commands through ordinary
            // stores. Publish that command using the existing CTX/host-loader API.
            memory.StoreCommand(address, memory.ReadOperandBufferRegister(pending).Data);
        }
        else
        {
            uint physical = memory.Assignment.TranslateRequest(request);
            var word = memory.PhysicalMemory.ReadRaw(physical);
            if (!word.HasValidInstructionControl(right) && word.HasValidOperandControl)
                memory.StoreCommand(address, word.Data);
        }
    }

    public bool IsJobStop(Opcode opcode) =>
        opcode == Opcode.Stop && machine.Cpu.Supervisor!.Mode == SupervisorMode.Mathematical;

    public static bool IsExtracode(Opcode opcode) => (uint)opcode is >= 0x28 and <= 0x3F or 0x80 or 0x88;

    public void CompleteExtracode(Opcode opcode, int register, uint address, bool right)
    {
        var cpu = machine.Cpu;
        var supervisor = cpu.Supervisor!;
        uint code = (uint)opcode;
        if (supervisor.Mode != SupervisorMode.Extracode)
            throw new InvalidOperationException("The supervisor CPU did not enter its extracode context.");
        var call = new ExtracodeCall((Extracode)code, cpu.GetM(14), (byte)register, (ushort)address, right);
        supervisor.ReturnFromInterrupt(2);
        if (!services.Handle(call)) throw new Processor.Cpu.ProcessorException($"Extracode {code} not implemented");
        cpu.R = (cpu.R & ~(uint)RFlags.Mode) | (uint)RFlags.Log;
    }

    public bool Step(ref long completed, bool allowJitBatch = false, int jitBatchLimit = 256)
    {
        var cpu = machine.Cpu;
        uint address = cpu.K;
        bool right = cpu.RightInstruction;
        PublishCommand(address, right);
        ulong payload = machine.Memory.Read(address).Value;
        var instruction = InstructionCodec.DecodeHalf((uint)(right ? payload : payload >> 24) & 0xFFFFFF);
        LastOpcode = instruction.Opcode;
        bool jobStop = IsJobStop(instruction.Opcode);
        if (allowJitBatch && !jobStop && instruction.Opcode != Opcode.Stop &&
            !ExtracodeInstructionExecutor.CanExecute(instruction.Opcode) &&
            cpu.GuestJitHook is { } jit)
        {
            machine.Simulation.TryExecuteHostedJitBatch(
                jit, Math.Clamp(jitBatchLimit, 1, 256), ref completed, out bool handled);
            jit.SyncState(cpu);
            if (handled) return false;
        }
        bool stopped;
        try { stopped = machine.Step(ref completed); }
        catch (SupervisorHaltException error) when (machine.TryTranslateHostedArithmeticHalt(error, out var translated))
        {
            throw translated!;
        }
        if (cpu.LastStepCompleted && IsExtracode(LastOpcode))
            CompleteExtracode(LastOpcode, instruction.Register, instruction.Address, right);
        return stopped || jobStop;
    }
}
