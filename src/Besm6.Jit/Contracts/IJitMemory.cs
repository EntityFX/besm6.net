using Besm6.Architecture.Memory;

namespace Besm6.Jit;

/// <summary>
/// Memory view used by JIT blocks, fingerprint validation and self-modification checks.
/// It deliberately exposes the same 48-bit word transport as IMemory; the JIT core
/// does not depend on a concrete memory implementation.
/// </summary>
public interface IJitMemory : IMemory
{
}
