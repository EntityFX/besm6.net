using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Besm6.Jit;
using Besm6.Jit.Contracts;

namespace Besm6.Jit.Emit;

/// <summary>
/// Live backend based on runtime-emitted static methods in a non-collectible dynamic
/// assembly. Marking each method AggressiveOptimization skips the unoptimized Tier-0
/// code that DynamicMethod would otherwise keep for generated block delegates.
/// Failures return null so the dispatcher stays on the interpreter.
/// </summary>
public sealed class ReflectionEmitBackend : IJitBackend
{
    private static readonly object EmitLock = new();
    private static readonly ModuleBuilder SharedModule = CreateModule();
    private static int _nextId;

    private static ModuleBuilder CreateModule()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Besm6.Jit.Generated"), AssemblyBuilderAccess.Run);
        return assembly.DefineDynamicModule("Besm6.Jit.Generated");
    }

    public CompiledJitBlock? Compile(JitBlockPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        try
        {
            var @delegate = CompileMethod(
                $"Block_{plan.Key.Address:X4}_{(plan.Key.RightHalf ? "R" : "L")}",
                emitter => JitIlEmitter.EmitBlock(emitter, plan));
            return @delegate is null ? null : new CompiledJitBlock(plan, @delegate);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static JitBlockDelegate? CompileMethod(string prefix, Action<DynamicMethodEmitter> emit)
    {
        int id = Interlocked.Increment(ref _nextId);
        string typeName = $"GeneratedType_{id}";
        string methodName = $"{prefix}_{id}";
        lock (EmitLock)
        {
            TypeBuilder type = SharedModule.DefineType(
                typeName,
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            MethodBuilder method = type.DefineMethod(
                methodName,
                MethodAttributes.Public | MethodAttributes.Static,
                typeof(int),
                new[] { typeof(JitExecutionContext), typeof(int) });
            method.SetImplementationFlags(MethodImplAttributes.IL | MethodImplAttributes.Managed |
                MethodImplAttributes.AggressiveOptimization);
            ILGenerator il = method.GetILGenerator();
            emit(new DynamicMethodEmitter(il));
            Type created = type.CreateTypeInfo()!.AsType();
            MethodInfo createdMethod = created.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingMethodException(created.FullName, methodName);
            return (JitBlockDelegate)createdMethod.CreateDelegate(typeof(JitBlockDelegate));
        }
    }
}
