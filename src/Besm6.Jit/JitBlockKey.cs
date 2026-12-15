namespace Besm6.Jit;

/// <summary>
/// Logical key of a JIT block. <see cref="Profile"/> separates executable semantics
/// (for example hosted Dubna vs supervisor/mapped memory) so blocks cannot leak across modes.
/// </summary>
public readonly record struct JitBlockKey(uint Address, bool RightHalf, string Profile = "dubna-core")
{
    public uint NormalizedAddress => Address & 0x7FFF;
}
