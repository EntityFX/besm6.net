using Besm6.Architecture.Isa;

namespace Besm6.Runtime.Timing.Specifications;

/// <summary>
/// TO-IX component cycle counts for opcodes absent from the 1976 Fortran book
/// appendix. Values are published in machine cycles; the consuming timing model
/// chooses one cycle basis and converts all instruction counts with it.
/// No timing is invented for an opcode without a source entry.
/// </summary>
public readonly record struct ToIxInstructionTiming(
    ulong ControlCycles, ulong? ControlSecondCycles,
    ulong? ArithmeticMinimumCycles, ulong? ArithmeticAverageCycles, ulong? ArithmeticMaximumCycles);

/// <summary>
/// Explicit TO-IX timing table for supervisor/unused opcodes missing from
/// <see cref="BookTimingSpecification"/>. Sources are cited per entry.
/// </summary>
public static class ToIxTimingSpecification
{
    /// <summary>TO-IX §3.55 p80: extracodes 050–077 and long E20/E21 take 7 UU cycles, no AU.</summary>
    public const int ExtracodeEntryCycles = 7;

    public static bool TryGet(Opcode opcode, out ToIxInstructionTiming timing)
    {
        ToIxInstructionTiming? entry = opcode switch
        {
            // §3.57 p83: ЗпР (002): UU 2; AU min/average/max 3/3/3.
            Opcode.Mod => new(2, null, 3, 3, 3),
            // §3.59 p89: ОВУ (033): UU 3; AU min/average/max 7/8/8.
            // §3.62 p98: unused 032 is executed as ОВУ in supervisor mode.
            Opcode.Ext or Opcode.Op33 => new(3, null, 7, 8, 8),
            // §3.61 p97: Ост (Stop, 0330): UU 7; does not enter AU.
            Opcode.Stop => new(7, null, null, null, null),
            // §3.65 p99: 036 is executed as 034 (ПИО); the book prints 7;4 UU alternatives.
            Opcode.Op36 => new(7, 4, null, null, null),
            _ => null
        };
        timing = entry.GetValueOrDefault();
        return entry.HasValue;
    }
}
