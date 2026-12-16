using Besm6.Jit.Contracts;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Processor.Memory;

namespace Besm6.Jit.Memory;

/// <summary>
/// JIT memory view over the mapped-memory backend (mathematical or supervisor).
/// All operand accesses go through real mapping/protection/control/buffer paths;
/// instruction fetches replay admission, BRS and prefetch side effects.
/// </summary>
public sealed class MappedMemoryJitMemory : IJitMemory
{
    public MappedMemoryJitMemory(MappedMemoryBackend backend, bool supervisorProfile,
        bool hostedCommandPublication = false)
    {
        Backend = backend ?? throw new ArgumentNullException(nameof(backend));
        SupervisorProfile = supervisorProfile;
        HostedCommandPublication = hostedCommandPublication;
    }

    public MappedMemoryBackend Backend { get; }
    public bool SupervisorProfile { get; }
    public bool HostedCommandPublication { get; }
    public int Size => Backend.Size;

    public Word48 Read(uint address) => Backend.Read(address);
    public void Write(uint address, Word48 word) => Backend.Write(address, word);
    public Word48 ReadInstruction(uint address) => Backend.PeekInstructionWord(address, false);
    public Word48 FetchInstructionForJit(uint address, bool rightHalf)
    {
        if (HostedCommandPublication)
            PublishHostedCommand(address, rightHalf);
        return Backend.FetchInstruction(address, rightHalf);
    }

    private void PublishHostedCommand(uint address, bool rightHalf)
    {
        var request = new MemoryRequestAddress(address, false);
        int pending = Backend.FindOperandBufferRegister(request);
        if (pending >= 0)
        {
            Backend.StoreCommand(address, Backend.ReadOperandBufferRegister(pending).Data);
            return;
        }
        uint physical = Backend.Assignment.TranslateRequest(request);
        MemoryWord50 word = Backend.PhysicalMemory.ReadRaw(physical);
        if (!word.HasValidInstructionControl(rightHalf) && word.HasValidOperandControl)
            Backend.StoreCommand(address, word.Data);
    }
    public void PrefetchInstruction(uint address) => Backend.PrefetchInstruction(address);

    public bool RequiresExplicitInstructionFetch => true;
    public bool RequiresInstructionCompletionNotification => SupervisorProfile;
    public bool SupportsNativeStop => !SupervisorProfile;
    public bool RequiresFingerprintValidation => true;
}
