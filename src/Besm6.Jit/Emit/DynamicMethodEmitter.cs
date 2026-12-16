using Besm6.Jit.Contracts;
using System.Reflection;
using System.Reflection.Emit;

namespace Besm6.Jit.Emit;

internal sealed class DynamicMethodEmitter : IJitEmitter
{
    private readonly ILGenerator _il;

    internal DynamicMethodEmitter(ILGenerator il)
    {
        _il = il ?? throw new ArgumentNullException(nameof(il));
    }

    public JitLocal DeclareLocal(Type type) => new(_il.DeclareLocal(type));
    public JitLabel DefineLabel() => new(_il.DefineLabel());
    public void MarkLabel(JitLabel label) => _il.MarkLabel((Label)label.Backend);
    public void Emit(OpCode opcode) => _il.Emit(opcode);
    public void Emit(OpCode opcode, int operand) => _il.Emit(opcode, operand);
    public void Emit(OpCode opcode, long operand) => _il.Emit(opcode, operand);
    public void Emit(OpCode opcode, JitLocal local) => _il.Emit(opcode, (LocalBuilder)local.Backend);
    public void Emit(OpCode opcode, JitLabel label) => _il.Emit(opcode, (Label)label.Backend);
    public void Emit(OpCode opcode, FieldInfo field) => _il.Emit(opcode, field);
    public void Emit(OpCode opcode, MethodInfo method) => _il.Emit(opcode, method);
    public void Emit(OpCode opcode, Type type) => _il.Emit(opcode, type);
    public JitLabel BeginExceptionBlock() => new(_il.BeginExceptionBlock());
    public void BeginCatchBlock(Type exceptionType) => _il.BeginCatchBlock(exceptionType);
    public void EndExceptionBlock() => _il.EndExceptionBlock();
}
