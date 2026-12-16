using Besm6.Jit.Contracts;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Processor.Memory;

namespace Besm6.Jit.Memory;

/// <summary>
/// JIT memory view over the functional buffered-memory backend. Operand accesses
/// keep BRZ/control semantics; command fetches keep BRS/control semantics and are
/// replayed explicitly by generated blocks for every guest instruction.
/// </summary>
public sealed class BufferedMemoryJitMemory : IJitMemory
{
    public BufferedMemoryJitMemory(BufferedMemoryBackend backend)
    {
        Backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public BufferedMemoryBackend Backend { get; }
    public int Size => Backend.Size;

    public Word48 Read(uint address) => Backend.Read(address);
    public void Write(uint address, Word48 word) => Backend.Write(address, word);
    public Word48 ReadInstruction(uint address) => Backend.PeekInstructionWord(address);
    public Word48 FetchInstructionForJit(uint address, bool rightHalf) =>
        Backend.FetchInstruction(address, rightHalf);

    public bool RequiresExplicitInstructionFetch => true;
    public bool RequiresFingerprintValidation => true;
}
