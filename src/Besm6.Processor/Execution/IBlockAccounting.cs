using Besm6.Architecture.Isa;

namespace Besm6.Processor.Execution;

internal interface IBlockAccounting
{
    void Begin(Opcode opcode);
    void Complete();
    bool AtCycleLimit { get; }
}