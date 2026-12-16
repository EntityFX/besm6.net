using System.Reflection;
using System.Reflection.Emit;

namespace Besm6.Jit.Contracts;

/// <summary>Opaque local handle shared by emitter backends.</summary>
public sealed class JitLocal
{
    internal JitLocal(object backend)
    {
        Backend = backend;
    }

    internal object Backend { get; }
}

/// <summary>Opaque label handle shared by emitter backends.</summary>
public sealed class JitLabel
{
    internal JitLabel(object backend)
    {
        Backend = backend;
    }

    internal object Backend { get; }
}

/// <summary>
/// Minimal IL surface used by the block emitter. The same emitter can later target
/// a persistable backend (for example Mono.Cecil/AssemblyBuilder cache) without
/// rewriting instruction lowering logic.
/// </summary>
public interface IJitEmitter
{
    JitLocal DeclareLocal(Type type);
    JitLabel DefineLabel();
    void MarkLabel(JitLabel label);
    void Emit(OpCode opcode);
    void Emit(OpCode opcode, int operand);
    void Emit(OpCode opcode, long operand);
    void Emit(OpCode opcode, JitLocal local);
    void Emit(OpCode opcode, JitLabel label);
    void Emit(OpCode opcode, FieldInfo field);
    void Emit(OpCode opcode, MethodInfo method);
    void Emit(OpCode opcode, Type type);
    JitLabel BeginExceptionBlock();
    void BeginCatchBlock(Type exceptionType);
    void EndExceptionBlock();
}
