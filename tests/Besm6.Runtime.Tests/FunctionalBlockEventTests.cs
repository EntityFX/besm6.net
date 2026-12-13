using Besm6.Architecture.Machine;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Execution;
using Besm6.Processor.Memory;
using Besm6.Runtime.Execution;

namespace Besm6.Tests;

[TestClass]
public sealed class FunctionalBlockEventTests
{
    [TestMethod]
    public void EventScheduledInsideBlockFiresAtItsOwnTick()
    {
        var fake = new BlockFake();
        var simulation = new FunctionalProcessorSimulation(fake, new CoreMemory());
        fake.Scheduler = simulation.Scheduler;
        long completed = 0;
        simulation.ExecuteBlock(100, ref completed);
        Assert.AreEqual(25UL, fake.DeliveredTick);
        Assert.AreEqual(100L, completed);
    }

    private sealed class BlockFake : IFunctionalProcessorExecution
    {
        internal EventScheduler? Scheduler { get; set; }
        internal ulong DeliveredTick { get; private set; }
        private bool _scheduled;

        public IProcessorState State => null!;
        public uint K => 0;
        public Word48 A => Word48.Zero;
        public Word48 Y => Word48.Zero;
        public uint R => 0;
        public ReadOnlySpan<uint> M => ReadOnlySpan<uint>.Empty;
        public uint C => 0;
        public bool CActive => false;
        public uint EffectiveAddress => 0;
        public bool RightInstruction => false;
        public ProcessorProfile Profile => ProcessorProfile.Dubna;
        public ISupervisorControl? Supervisor => null;
        public bool LastStepCompleted { get; set; } = true;
        public bool ExecutionProhibited { get; set; }
        public bool PreparedExecutionOnly { get; set; }
        public bool HasPreparedInstruction => false;
        public bool CanExecuteUnobservedBlock => true;
        public Func<ulong, bool>? UnobservedBlockStop { get; set; }
        public IProcessorInstructionAccounting? InstructionAccounting => null;
        public IProcessorInstructionAccounting BeginInstructionAccounting(ReadOnlySpan<int> cycles, int defaultCycles) =>
            throw new NotSupportedException();
        public void EndInstructionAccounting(IProcessorInstructionAccounting session) => throw new NotSupportedException();
        public void Reset() { }
        public void StartAt(uint address) { }
        public bool Step() => false;

        public bool ExecuteUnobservedBlock(int count, ref long completed, ref ulong tick)
        {
            for (int i = 0; i < count; i++)
            {
                if (!_scheduled && completed == 5)
                {
                    _scheduled = true;
                    Scheduler!.Schedule(20, () => DeliveredTick = Scheduler.Now);
                }
                tick++;
                completed++;
                if (UnobservedBlockStop?.Invoke(tick) == true) return false;
            }
            return false;
        }
    }
}
