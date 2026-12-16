using Besm6.Jit.Contracts;
using Besm6.Architecture.Numerics;
using Besm6.Processor.Memory;

namespace Besm6.Jit.Memory;

/// <summary>
/// Adapter from the existing CoreMemory to the side JIT memory contract. The
/// adapter is constructed by callers that opt in; existing Processor paths never
/// touch it.
/// </summary>
public sealed class CoreMemoryJitMemory : IJitMemory
{
    public CoreMemoryJitMemory(CoreMemory memory)
    {
        Memory = memory ?? throw new ArgumentNullException(nameof(memory));
    }

    public CoreMemory Memory { get; }
    public int Size => Memory.Size;

    public Word48 Read(uint address) => Memory.Read(address);
    public void Write(uint address, Word48 word) => Memory.Write(address, word);
}
