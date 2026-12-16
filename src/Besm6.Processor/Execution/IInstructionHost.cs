using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Contracts;

namespace Besm6.Processor.Execution;

/// <summary>CPU callbacks used by the shared instruction interpreter.</summary>
internal interface IInstructionHost
{
    ISupervisorControl? Supervisor { get; }
    bool ExecutionProhibited { get; }
    bool LastStepCompleted { get; set; }
    Action<uint, bool, uint, uint>? TraceInstruction { get; }
    Func<ulong, bool>? UnobservedBlockStop { get; }
    IProcessorInstructionAccounting? InstructionAccounting { get; }
    IGuestJitHook? GuestJitHook => null;
    int TryExecuteGuestJit(IGuestJitHook hook, int maxInstructions, ref long completed,
        ref ulong tick, out bool stopped, out bool stopRequested)
    {
        stopped = false;
        stopRequested = false;
        return 0;
    }
    void CanonPre(ulong word, uint rk, DecodedInstruction instruction);
    void CanonPost(uint k, bool right);
    void CancelInstructionTrace();
    bool DebugCheckFetch(uint address, uint opcode);
    void StackCorrection();
    void RecordFailedStepAttempt() { }
}
