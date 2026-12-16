using Besm6.Jit.Contracts;
using Besm6.Jit;
using System.Reflection;
using System.Reflection.Emit;
using Besm6.Architecture.Isa;
using Besm6.Jit.Emit;

namespace Besm6.Jit.Emit;

/// <summary>
/// Backend-neutral lowering of JitBlockPlan to IL. The completed-instruction count
/// lives in a local and is flushed on normal exits or in a catch handler so
/// exceptions/watch aborts observe the exact prefix. Stack correction is only
/// cleared when the previous instruction could have changed it.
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
    private static readonly FieldInfo FieldRawInstruction = GetField(nameof(JitExecutionContext.RawInstruction));
    private static readonly FieldInfo FieldCodeModified = GetField(nameof(JitExecutionContext.CodeModified));
    private static readonly FieldInfo FieldAbortBlock = GetField(nameof(JitExecutionContext.AbortBlock));
    private static readonly FieldInfo FieldBlockEnded = GetField(nameof(JitExecutionContext.BlockEnded));

    private static readonly Dictionary<Opcode, MethodInfo> Helpers = BuildHelpers();

    private static readonly MethodInfo FetchForBlockHelper = typeof(JitRuntime).GetMethod(
        nameof(JitRuntime.FetchInstructionForBlock),
        BindingFlags.Public | BindingFlags.Static,
        binder: null,
        new[] { typeof(JitExecutionContext), typeof(uint), typeof(bool), typeof(uint) },
        modifiers: null) ?? throw new MissingMethodException(nameof(JitRuntime.FetchInstructionForBlock));

    private static readonly MethodInfo NotifyCompletedHelper = typeof(JitRuntime).GetMethod(
        nameof(JitRuntime.NotifyInstructionCompleted),
        BindingFlags.Public | BindingFlags.Static,
        binder: null,
        new[] { typeof(JitExecutionContext) },
        modifiers: null) ?? throw new MissingMethodException(nameof(JitRuntime.NotifyInstructionCompleted));

    private sealed class Locals
    {
        public required JitLocal Completed { get; init; }
        public required JitLocal ActiveOffset { get; init; }
        public required JitLocal ExitCode { get; init; }
    }

    public static void EmitBlock(IJitEmitter emitter, JitBlockPlan plan)
    {
        ArgumentNullException.ThrowIfNull(emitter);
        ArgumentNullException.ThrowIfNull(plan);
        var locals = CreateLocals(emitter);

        JitLabel budgetOk = emitter.DefineLabel();
        emitter.Emit(OpCodes.Ldarg_1);
        emitter.Emit(OpCodes.Ldc_I4, plan.InstructionCount);
        emitter.Emit(OpCodes.Bge, budgetOk);
        EmitReturn(emitter, JitBlockExit.BudgetExhausted);
        emitter.MarkLabel(budgetOk);

        JitLabel exitLabel = emitter.BeginExceptionBlock();
        EmitClearStackCorrection(emitter);
        bool stackDirty = false;
        for (int instructionIndex = 0; instructionIndex < plan.InstructionCount; instructionIndex++)
        {
            JitInstruction instruction = plan.Instructions[instructionIndex];
            if (stackDirty)
                EmitClearStackCorrection(emitter);
            EmitInstruction(emitter, plan, instruction, locals, exitLabel, instructionIndex);
            stackDirty = MaySetStackCorrection(instruction);
        }
        emitter.Emit(OpCodes.Ldc_I4, plan.InstructionCount);
        emitter.Emit(OpCodes.Stloc, locals.Completed);
        if (!plan.ExplicitInstructionFetches &&
            !NeedsPcUpdate(plan.Instructions[plan.InstructionCount - 1].Opcode))
            EmitStaticPc(emitter, plan.FallthroughAddress, plan.FallthroughRightHalf);
        EmitExit(emitter, locals, exitLabel, JitBlockExit.Exited);

        emitter.BeginCatchBlock(typeof(Exception));
        emitter.Emit(OpCodes.Pop);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldloc, locals.ActiveOffset);
        emitter.Emit(OpCodes.Stfld, FieldCompleted);
        emitter.Emit(OpCodes.Rethrow);
        emitter.EndExceptionBlock();

        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldloc, locals.Completed);
        emitter.Emit(OpCodes.Stfld, FieldCompleted);
        emitter.Emit(OpCodes.Ldloc, locals.ExitCode);
        emitter.Emit(OpCodes.Ret);
    }

    private static Locals CreateLocals(IJitEmitter emitter) => new()
    {
        Completed = emitter.DeclareLocal(typeof(int)),
        ActiveOffset = emitter.DeclareLocal(typeof(int)),
        ExitCode = emitter.DeclareLocal(typeof(int)),
    };

    private static void EmitClearStackCorrection(IJitEmitter emitter)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldc_I4_0);
        emitter.Emit(OpCodes.Stfld, FieldStackCorrection);
    }

    private static void EmitExit(IJitEmitter emitter, Locals locals, JitLabel exitLabel, JitBlockExit exit)
    {
        emitter.Emit(OpCodes.Ldc_I4, (int)exit);
        emitter.Emit(OpCodes.Stloc, locals.ExitCode);
        emitter.Emit(OpCodes.Leave, exitLabel);
    }

    private static bool NeedsPcUpdate(Opcode opcode) => opcode is not (
        Opcode.Vtm or Opcode.Utm or Opcode.Utc or Opcode.Mtj or Opcode.JPlusM or
        Opcode.Ati or Opcode.Ita or Opcode.Ntr or Opcode.Rte or Opcode.Asn);

    private static void EmitStaticPc(IJitEmitter emitter, uint address, bool rightHalf)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldc_I4, (int)(address & AddressMask));
        emitter.Emit(OpCodes.Stfld, FieldK);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldc_I4, rightHalf ? 1 : 0);
        emitter.Emit(OpCodes.Stfld, FieldIsRightHalf);
    }

    private static void EmitInstruction(
        IJitEmitter emitter, JitBlockPlan plan, JitInstruction instruction, Locals locals,
        JitLabel exitLabel, int instructionIndex)
    {
        emitter.Emit(OpCodes.Ldc_I4, instructionIndex);
        emitter.Emit(OpCodes.Stloc, locals.ActiveOffset);

        if (plan.ExplicitInstructionFetches)
        {
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldc_I4, (int)(instruction.WordAddress & AddressMask));
            emitter.Emit(OpCodes.Ldc_I4, instruction.RightHalf ? 1 : 0);
            emitter.Emit(OpCodes.Ldc_I4, unchecked((int)instruction.RawHalf));
            emitter.Emit(OpCodes.Call, FetchForBlockHelper);
        }
        else
        {
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldc_I4, unchecked((int)instruction.RawHalf));
            emitter.Emit(OpCodes.Stfld, FieldRawInstruction);
        }

        // BeginFetchedInstruction advances the half deterministically for a straight
        // block; right-half post-fetch K is a compile-time constant. For explicit-fetch
        // profiles every instruction maintains the exact pre/post-fetch PC state so
        // fetch faults and supervisor failure return words see interpreter state.
        bool updatePc = plan.ExplicitInstructionFetches || NeedsPcUpdate(instruction.Opcode);
        if (instruction.RightHalf)
        {
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldc_I4, (int)((instruction.WordAddress + 1) & AddressMask));
            emitter.Emit(OpCodes.Stfld, FieldK);
            if (updatePc)
            {
                emitter.Emit(OpCodes.Ldarg_0);
                emitter.Emit(OpCodes.Ldc_I4_0);
                emitter.Emit(OpCodes.Stfld, FieldIsRightHalf);
            }
        }
        else if (updatePc)
        {
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldc_I4_1);
            emitter.Emit(OpCodes.Stfld, FieldIsRightHalf);
        }

        MethodInfo helper = Helpers[instruction.Opcode];
        emitter.Emit(OpCodes.Ldarg_0);
        // Branchless ModifiedInstructionAddress: (operand + ((-CActive) & C)) & 0x7FFF.
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldCActive);
        emitter.Emit(OpCodes.Neg);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldC);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Ldc_I4, instruction.OperandAddress);
        emitter.Emit(OpCodes.Add);
        emitter.Emit(OpCodes.Ldc_I4, (int)AddressMask);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Ldc_I4, instruction.Register);
        emitter.Emit(OpCodes.Call, helper);

        if (instruction.Opcode is Opcode.Ati or Opcode.Ita or Opcode.Mtj or Opcode.JPlusM or
            Opcode.Sti or Opcode.Its or Opcode.Vtm or Opcode.Utm)
        {
            JitLabel notAborted = emitter.DefineLabel();
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldfld, FieldAbortBlock);
            emitter.Emit(OpCodes.Brfalse, notAborted);
            emitter.Emit(OpCodes.Ldc_I4, instructionIndex);
            emitter.Emit(OpCodes.Stloc, locals.Completed);
            EmitExit(emitter, locals, exitLabel, JitBlockExit.Aborted);
            emitter.MarkLabel(notAborted);
        }

        if (plan.NotifyInstructionCompletion)
        {
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Call, NotifyCompletedHelper);
        }

        if (instruction.Opcode is Opcode.Vtm or Opcode.Utm or
            Opcode.Ati or Opcode.Ita or Opcode.Mtj or Opcode.JPlusM or Opcode.Sti or Opcode.Its)
        {
            JitLabel notEnded = emitter.DefineLabel();
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldfld, FieldBlockEnded);
            emitter.Emit(OpCodes.Brfalse, notEnded);
            emitter.Emit(OpCodes.Ldc_I4, instructionIndex + 1);
            emitter.Emit(OpCodes.Stloc, locals.Completed);
            EmitExit(emitter, locals, exitLabel, JitBlockExit.Exited);
            emitter.MarkLabel(notEnded);
        }

        if (instruction.Opcode == Opcode.Stop)
        {
            emitter.Emit(OpCodes.Ldc_I4, instructionIndex + 1);
            emitter.Emit(OpCodes.Stloc, locals.Completed);
            EmitExit(emitter, locals, exitLabel, JitBlockExit.Stopped);
            return;
        }

        if (instruction.Opcode is Opcode.Atx or Opcode.Stx or Opcode.Xts or Opcode.Its or Opcode.Sti)
        {
            JitLabel notModified = emitter.DefineLabel();
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldfld, FieldCodeModified);
            emitter.Emit(OpCodes.Brfalse, notModified);
            emitter.Emit(OpCodes.Ldc_I4, instructionIndex + 1);
            emitter.Emit(OpCodes.Stloc, locals.Completed);
            EmitExit(emitter, locals, exitLabel, JitBlockExit.CodeModified);
            emitter.MarkLabel(notModified);
        }
    }

    private static bool MaySetStackCorrection(JitInstruction instruction)
    {
        if (instruction.Opcode is Opcode.Stx or Opcode.Xts or Opcode.Sti)
            return true;
        if (instruction.Register != 15)
            return false;
        return instruction.Opcode is
            Opcode.Xta or Opcode.Wtc or
            Opcode.APlusX or Opcode.AMinusX or Opcode.XMinusA or Opcode.Amx or
            Opcode.AMulX or Opcode.ADivX or Opcode.Avx or
            Opcode.Aax or Opcode.Aex or Opcode.Aox or Opcode.Apx or Opcode.Aux or
            Opcode.Arx or Opcode.Acx or Opcode.Anx or
            Opcode.EPlusX or Opcode.EMinusX or Opcode.Asx or Opcode.Xtr;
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
