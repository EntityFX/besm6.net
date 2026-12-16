namespace Besm6.Jit.Contracts;

/// <summary>
/// Generated block delegate. Returns an integer value matching <see cref="JitBlockExit"/>.
/// The generated code mutates the context fields directly and never bypasses interpreter semantics.
/// </summary>
public delegate int JitBlockDelegate(JitExecutionContext context, int maxInstructions);
