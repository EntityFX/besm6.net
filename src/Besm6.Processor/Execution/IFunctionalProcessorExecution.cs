using Besm6.Architecture.Machine;
using Besm6.Processor.Contracts;

namespace Besm6.Processor.Execution;

/// <summary>The immediate execution path and its bounded batching contract.</summary>
internal interface IFunctionalProcessorExecution : IProcessor, IExecutionGuard, IInstructionAccountingSource
{
    bool HasPreparedInstruction { get; }
    bool CanExecuteUnobservedBlock { get; }
    Func<ulong, bool>? UnobservedBlockStop { get; set; }
    long FailedStepAttempts => 0;
    IGuestJitHook? GuestJitHook => null;
    int TryExecuteGuestJit(IGuestJitHook hook, int maxInstructions, ref long completed, ref ulong tick,
        out bool stopped, out bool stopRequested)
    {
        stopped = false;
        stopRequested = false;
        return 0;
    }
    bool ExecuteUnobservedBlock(int count, ref long completed, ref ulong tick);
}
