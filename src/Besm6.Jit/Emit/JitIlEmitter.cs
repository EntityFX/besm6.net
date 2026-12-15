using System.Reflection;
using System.Reflection.Emit;
using Besm6.Architecture.Isa;
using Besm6.Jit.Emit;

namespace Besm6.Jit;

/// <summary>
/// Backend-neutral lowering of JitBlockPlan to IL. Each guest halfword gets its
/// own stack-correction clear, half advance, dynamic C-modified base address and
/// direct call to a semantic helper; the interpreter's fetch/decode/frame/switch
/// machinery is elimated. Helpers share exact arithmetic with Processor.
/// </summary>
internal static class JitIlEmitter
{
    private const uint AddressMask = 0x7FFF;

    private static readonly FieldInfo FieldK = GetField(nameof(JitExecutionContext.K));
    private static readonly FieldInfo FieldC = GetField(nameof(JitExecutionContext.C));
    private static readonly FieldInfo FieldCActive = GetField(nameof(JitExecutionContext.CActive));
    private static readonly FieldInfo FieldIsRightHalf = GetField(nameof(JitExecutionContext.IsRightHalf));
    private static readonly FieldInfo FieldStackCorrection = GetField(nameof(JitExecutionContext.StackCorrection));
    private static readonly FieldInfo FieldCompleted = GetField(nameof(JitExecutionContext.CompletedInstructionsInBlock));
    private static readonly FieldInfo FieldStopped = GetField(nameof(JitExecutionContext.Stopped));
    private static readonly FieldInfo FieldCodeModified = GetField(nameof(JitExecutionContext.CodeModified));

    private static readonly Dictionary<Opcode, MethodInfo> Helpers = BuildHelpers();

    private sealed class Locals
    {
        public required JitLocal BaseAddress { get; init; }
    }

    public static void EmitBlock(IJitEmitter emitter, JitBlockPlan plan)
    {
        ArgumentNullException.ThrowIfNull(emitter);
        ArgumentNullException.ThrowIfNull(plan);
        var locals = new Locals { BaseAddress = emitter.DeclareLocal(typeof(uint)) };

        JitLabel budgetOk = emitter.DefineLabel();
        emitter.Emit(OpCodes.Ldarg_1);
        emitter.Emit(OpCodes.Ldc_I4, plan.InstructionCount);
        emitter.Emit(OpCodes.Bge, budgetOk);
        EmitReturn(emitter, JitBlockExit.BudgetExhausted);
        emitter.MarkLabel(budgetOk);

        foreach (JitInstruction instruction in plan.Instructions)
            EmitInstruction(emitter, instruction, locals);

        EmitReturn(emitter, JitBlockExit.Exited);
    }

    private static void EmitInstruction(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        // FetchInstruction/ExecuteUnobservedBlock reset stack correction, normalize K
        // and clear it before each half; BeginFetchedInstruction advances the half.
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldc_I4_0);
        emitter.Emit(OpCodes.Stfld, FieldStackCorrection);

        if (instruction.RightHalf)
        {
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldfld, FieldK);
            emitter.Emit(OpCodes.Ldc_I4_1);
            emitter.Emit(OpCodes.Add);
            emitter.Emit(OpCodes.Ldc_I4, (int)AddressMask);
            emitter.Emit(OpCodes.And);
            emitter.Emit(OpCodes.Stfld, FieldK);
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldc_I4_0);
            emitter.Emit(OpCodes.Stfld, FieldIsRightHalf);
        }
        else
        {
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldc_I4_1);
            emitter.Emit(OpCodes.Stfld, FieldIsRightHalf);
        }

        // frame.Address = ModifiedInstructionAddress(instruction.Address)
        emitter.Emit(OpCodes.Ldc_I4, instruction.OperandAddress);
        emitter.Emit(OpCodes.Stloc, locals.BaseAddress);
        JitLabel noModification = emitter.DefineLabel();
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldCActive);
        emitter.Emit(OpCodes.Brfalse, noModification);
        emitter.Emit(OpCodes.Ldloc, locals.BaseAddress);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldC);
        emitter.Emit(OpCodes.Add);
        emitter.Emit(OpCodes.Ldc_I4, (int)AddressMask);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Stloc, locals.BaseAddress);
        emitter.MarkLabel(noModification);

        MethodInfo helper = Helpers[instruction.Opcode];
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldloc, locals.BaseAddress);
        emitter.Emit(OpCodes.Ldc_I4, instruction.Register);
        emitter.Emit(OpCodes.Call, helper);

        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldCompleted);
        emitter.Emit(OpCodes.Ldc_I4_1);
        emitter.Emit(OpCodes.Add);
        emitter.Emit(OpCodes.Stfld, FieldCompleted);

        if (instruction.Opcode == Opcode.Stop)
        {
            EmitReturn(emitter, JitBlockExit.Stopped);
            return;
        }

        JitLabel notModified = emitter.DefineLabel();
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldCodeModified);
        emitter.Emit(OpCodes.Brfalse, notModified);
        EmitReturn(emitter, JitBlockExit.CodeModified);
        emitter.MarkLabel(notModified);
    }

    private static void EmitReturn(IJitEmitter emitter, JitBlockExit exit)
    {
        emitter.Emit(OpCodes.Ldc_I4, (int)exit);
        emitter.Emit(OpCodes.Ret);
    }

    private static FieldInfo GetField(string name) =>
        typeof(JitExecutionContext).GetField(name, BindingFlags.Public | BindingFlags.Instance)
        ?? throw new MissingFieldException(typeof(JitExecutionContext).FullName, name);

    private static Dictionary<Opcode, MethodInfo> BuildHelpers()
    {
        var helpers = new Dictionary<Opcode, MethodInfo>();
        foreach (Opcode opcode in Enum.GetValues<Opcode>())
        {
            if (!JitBlockBuilder.IsSupported(opcode))
                continue;
            MethodInfo? method = typeof(JitRuntime).GetMethod(
                opcode.ToString(),
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                new[] { typeof(JitExecutionContext), typeof(uint), typeof(int) },
                modifiers: null);
            if (method is not null)
                helpers[opcode] = method;
        }
        return helpers;
    }
}
