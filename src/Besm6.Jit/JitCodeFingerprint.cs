using Besm6.Jit.Contracts;

namespace Besm6.Jit;

/// <summary>
/// FNV-1a content fingerprint for guest code ranges. A fingerprint check on lookup
/// catches both notified writes and silent external writes to memory.
/// </summary>
public static class JitCodeFingerprint
{
    private const ulong OffsetBasis = 14695981039346656037UL;
    private const ulong Prime = 1099511628211UL;
    private const ulong WordMask = 0xFFFFFFFFFFFFUL;

    public static ulong ComputeWord(IJitMemory memory, uint wordAddress) =>
        Compute(memory, wordAddress, wordAddress + 1);

    public static ulong Compute(IJitMemory memory, uint wordStart, uint wordEndExclusive)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (wordEndExclusive < wordStart)
            throw new ArgumentOutOfRangeException(nameof(wordEndExclusive), "Fingerprint ranges must not wrap.");

        ulong hash = OffsetBasis;
        hash = (hash ^ wordStart) * Prime;
        hash = (hash ^ wordEndExclusive) * Prime;
        for (uint address = wordStart; address < wordEndExclusive; address++)
        {
            ulong value = memory.ReadInstruction(address).Value & WordMask;
            hash = (hash ^ value) * Prime;
        }
        return hash;
    }
}
