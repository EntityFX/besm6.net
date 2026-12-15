namespace Besm6.Runtime.Loading;

/// <summary>
/// Which owner services numeric extracodes 050..077 (and long 0200/0210).
/// </summary>
public enum ExtracodeRouting
{
    /// <summary>
    /// The C# reference services them directly. This is the established hosted
    /// MONSYS/job path and remains the default.
    /// </summary>
    Hosted,

    /// <summary>
    /// The CPU enters the guest supervisor vector 0o140 + opcode and the guest
    /// OS services the extracode, exactly as reference. Requires the supervisor
    /// profile (mapped memory); 002/032/033/046/047 and IJ always execute in the
    /// CPU and resume the right half of the same word.
    /// </summary>
    Guest,
}
