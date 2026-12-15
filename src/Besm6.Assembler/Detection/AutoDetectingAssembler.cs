using Besm6.Assembler.Api;
using Besm6.Assembler.Assembly;

namespace Besm6.Assembler.Detection;

/// <summary>
/// Ассемблер с автоматическим определением диалекта: принимает и английские,
/// и русские мнемоники, сохраняя совместимое поведение прежнего API ассемблирования программ.
/// </summary>
public sealed class AutoDetectingAssembler : IBesm6Assembler
{
    /// <inheritdoc/>
    public AssemblyDialect Dialect => AssemblyDialect.Auto;

    /// <inheritdoc/>
    public ulong AssembleWord(string source)
        => AssemblyEngine.AssembleWord(source, AssemblyDialect.Auto);

    /// <inheritdoc/>
    public AssemblyResult AssembleProgram(IEnumerable<string> source, int baseAddress = 512)
        => AssemblyEngine.AssembleProgram(source, baseAddress, AssemblyDialect.Auto);
}