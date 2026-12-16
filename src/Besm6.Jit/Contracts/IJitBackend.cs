namespace Besm6.Jit.Contracts;

/// <summary>Compilation backend contract: live Reflection.Emit today, persistable/AOT later.</summary>
public interface IJitBackend
{
    /// <summary>
    /// Compiles a plan or returns null when the form is unsupported or the backend
    /// is unavailable. Null is always a safe request to stay on the interpreter.
    /// </summary>
    CompiledJitBlock? Compile(JitBlockPlan plan);
}

/// <summary>A compiled plan and its generated delegate.</summary>
public sealed class CompiledJitBlock
{
    public CompiledJitBlock(JitBlockPlan plan, JitBlockDelegate @delegate)
    {
        Plan = plan ?? throw new ArgumentNullException(nameof(plan));
        Delegate = @delegate ?? throw new ArgumentNullException(nameof(@delegate));
    }

    public JitBlockPlan Plan { get; }
    public JitBlockDelegate Delegate { get; }
}
