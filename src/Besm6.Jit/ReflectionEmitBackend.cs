using System.Reflection.Emit;
using Besm6.Jit.Emit;

namespace Besm6.Jit;

/// <summary>
/// Minimal live backend based on DynamicMethod. It creates ordinary collectible
/// dynamic methods that the .NET runtime JIT-compiles; failures return null so the
/// dispatcher can stay on the interpreter.
/// </summary>
public sealed class ReflectionEmitBackend : IJitBackend
{
    private int _nextId;

    public CompiledJitBlock? Compile(JitBlockPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        try
        {
            int id = Interlocked.Increment(ref _nextId);
            string name = $"Besm6Jit_{plan.Key.Address:X4}_{(plan.Key.RightHalf ? "R" : "L")}_{id}";
            var method = new DynamicMethod(
                name,
                typeof(int),
                new[] { typeof(JitExecutionContext), typeof(int) },
                typeof(ReflectionEmitBackend).Module,
                skipVisibility: true);
            ILGenerator il = method.GetILGenerator();
            var emitter = new DynamicMethodEmitter(il);
            JitIlEmitter.EmitBlock(emitter, plan);
            var @delegate = (JitBlockDelegate)method.CreateDelegate(typeof(JitBlockDelegate));
            return new CompiledJitBlock(plan, @delegate);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
