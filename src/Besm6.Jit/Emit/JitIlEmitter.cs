using System.Reflection;
using System.Reflection.Emit;
using Besm6.Architecture.Isa;
using Besm6.Jit.Emit;

namespace Besm6.Jit;

/// <summary>
/// Backend-neutral lowering of JitBlockPlan to IL. The emitted code mutates
/// JitExecutionContext fields directly for register/index operations and calls
/// JitRuntime helpers for memory/zero/logical rules that must stay identical to
/// the interpreter.
/// </summary>
internal static class JitIlEmitter
{
    private const uint AddressMask = 0x7FFF;

    private static readonly FieldInfo FieldK = GetField(nameof(JitExecutionContext.K));
    private static readonly FieldInfo FieldA = GetField(nameof(JitExecutionContext.A));
    private static readonly FieldInfo FieldM = GetField(nameof(JitExecutionContext.M));
    private static readonly FieldInfo FieldR = GetField(nameof(JitExecutionContext.R));
    private static readonly FieldInfo FieldIsRightHalf = GetField(nameof(JitExecutionContext.IsRightHalf));
    private static readonly FieldInfo FieldEffectiveAddress = GetField(nameof(JitExecutionContext.EffectiveAddress));
    private static readonly FieldInfo FieldStackCorrection = GetField(nameof(JitExecutionContext.StackCorrection));
    private static readonly FieldInfo FieldCompleted = GetField(nameof(JitExecutionContext.CompletedInstructionsInBlock));
    private static readonly FieldInfo FieldStopped = GetField(nameof(JitExecutionContext.Stopped));
    private static readonly FieldInfo FieldCodeModified = GetField(nameof(JitExecutionContext.CodeModified));

    private static readonly MethodInfo MethodLoadWord = GetMethod(nameof(JitRuntime.LoadWord));
    private static readonly MethodInfo MethodStoreWord = GetMethod(nameof(JitRuntime.StoreWord));
    private static readonly MethodInfo MethodSetLogical = GetMethod(nameof(JitRuntime.SetLogical));

    private sealed class Locals
    {
        public required JitLocal EffectiveAddress { get; init; }
        public required JitLocal TempUInt { get; init; }
    }

    public static void EmitBlock(IJitEmitter emitter, JitBlockPlan plan)
    {
        ArgumentNullException.ThrowIfNull(emitter);
        ArgumentNullException.ThrowIfNull(plan);
        JitLocal effectiveAddress = emitter.DeclareLocal(typeof(uint));
        JitLocal tempUInt = emitter.DeclareLocal(typeof(uint));
        var locals = new Locals { EffectiveAddress = effectiveAddress, TempUInt = tempUInt };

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
        switch (instruction.Opcode)
        {
            case Opcode.Xta:
                EmitXta(emitter, instruction, locals);
                break;
            case Opcode.Atx:
                EmitAtx(emitter, instruction, locals);
                break;
            case Opcode.Vtm:
                EmitVtm(emitter, instruction);
                break;
            case Opcode.Utm:
                EmitUtm(emitter, instruction, locals);
                break;
            case Opcode.Uj:
                EmitUj(emitter, instruction, locals);
                break;
            case Opcode.Vjm:
                EmitVjm(emitter, instruction, locals);
                break;
            case Opcode.Vzm:
            case Opcode.V1m:
            case Opcode.Vlm:
                EmitConditionalBranch(emitter, instruction, locals);
                break;
            case Opcode.Ntr:
                EmitNtr(emitter, instruction, locals);
                break;
            case Opcode.Ati:
                EmitAti(emitter, instruction, locals);
                break;
            case Opcode.Ita:
                EmitIta(emitter, instruction, locals);
                break;
            case Opcode.Mtj:
                EmitMtj(emitter, instruction, locals);
                break;
            case Opcode.JPlusM:
                EmitJPlusM(emitter, instruction, locals);
                break;
            case Opcode.Stop:
                EmitStop(emitter, instruction);
                break;
            default:
                throw new NotSupportedException($"Opcode {instruction.Opcode} is not supported by the live JIT emitter.");
        }
    }

    private static void EmitXta(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitInstructionPrologue(emitter, instruction);
        if (IsStackPreDecrement(instruction))
        {
            EmitStackPreDecrement(emitter);
            EmitSetStackCorrection(emitter, 1);
        }

        EmitEffectiveAddress(emitter, instruction, locals);

        JitLabel load = emitter.DefineLabel();
        JitLabel done = emitter.DefineLabel();
        emitter.Emit(OpCodes.Ldloc, locals.EffectiveAddress);
        emitter.Emit(OpCodes.Brtrue, load);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldc_I8, 0L);
        emitter.Emit(OpCodes.Stfld, FieldA);
        emitter.Emit(OpCodes.Br, done);
        emitter.MarkLabel(load);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldloc, locals.EffectiveAddress);
        emitter.Emit(OpCodes.Call, MethodLoadWord);
        emitter.Emit(OpCodes.Stfld, FieldA);
        emitter.MarkLabel(done);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Call, MethodSetLogical);
        EmitIncrementCompleted(emitter);
    }

    private static void EmitAtx(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitEffectiveAddress(emitter, instruction, locals);

        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldloc, locals.EffectiveAddress);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldA);
        emitter.Emit(OpCodes.Call, MethodStoreWord);

        if (IsStackPostIncrement(instruction))
            EmitStackPostIncrement(emitter);

        EmitIncrementCompleted(emitter);

        JitLabel notModified = emitter.DefineLabel();
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldCodeModified);
        emitter.Emit(OpCodes.Brfalse, notModified);
        EmitReturn(emitter, JitBlockExit.CodeModified);
        emitter.MarkLabel(notModified);
    }

    private static void EmitVtm(IJitEmitter emitter, JitInstruction instruction)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitSetEffectiveConstant(emitter, instruction.OperandAddress);
        EmitStoreMConstant(emitter, instruction.Register, instruction.OperandAddress);
        EmitStoreMConstant(emitter, 0, 0);
        EmitIncrementCompleted(emitter);
    }

    private static void EmitUtm(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitEffectiveAddress(emitter, instruction, locals);
        EmitStoreMFromLocal(emitter, instruction.Register, locals.EffectiveAddress);
        EmitStoreMConstant(emitter, 0, 0);
        EmitIncrementCompleted(emitter);
    }

    private static void EmitUj(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitEffectiveAddress(emitter, instruction, locals);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldloc, locals.EffectiveAddress);
        emitter.Emit(OpCodes.Stfld, FieldK);
        EmitSetRightHalfFalse(emitter);
        EmitIncrementCompleted(emitter);
        EmitReturn(emitter, JitBlockExit.Exited);
    }

    private static void EmitVjm(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitSetEffectiveConstant(emitter, instruction.OperandAddress);

        // M[reg] = Address(K + (IsRightHalf ? 1 : 0)) using K/right after half advance.
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldK);
        emitter.Emit(OpCodes.Stloc, locals.TempUInt);
        JitLabel noIncrement = emitter.DefineLabel();
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldIsRightHalf);
        emitter.Emit(OpCodes.Brfalse, noIncrement);
        emitter.Emit(OpCodes.Ldloc, locals.TempUInt);
        emitter.Emit(OpCodes.Ldc_I4_1);
        emitter.Emit(OpCodes.Add);
        emitter.Emit(OpCodes.Stloc, locals.TempUInt);
        emitter.MarkLabel(noIncrement);
        emitter.Emit(OpCodes.Ldloc, locals.TempUInt);
        emitter.Emit(OpCodes.Ldc_I4, (int)AddressMask);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Stloc, locals.TempUInt);
        EmitStoreMFromLocal(emitter, instruction.Register, locals.TempUInt);
        EmitStoreMConstant(emitter, 0, 0);
        EmitSetKConstant(emitter, instruction.OperandAddress);
        EmitSetRightHalfFalse(emitter);
        EmitIncrementCompleted(emitter);
        EmitReturn(emitter, JitBlockExit.Exited);
    }

    private static void EmitConditionalBranch(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitSetEffectiveConstant(emitter, instruction.OperandAddress);
        EmitLoadM(emitter, instruction.Register, locals.TempUInt);

        JitLabel notTaken = emitter.DefineLabel();
        switch (instruction.Opcode)
        {
            case Opcode.Vzm:
                emitter.Emit(OpCodes.Ldloc, locals.TempUInt);
                emitter.Emit(OpCodes.Brtrue, notTaken);
                break;
            case Opcode.V1m:
                emitter.Emit(OpCodes.Ldloc, locals.TempUInt);
                emitter.Emit(OpCodes.Brfalse, notTaken);
                break;
            case Opcode.Vlm:
                emitter.Emit(OpCodes.Ldloc, locals.TempUInt);
                emitter.Emit(OpCodes.Brfalse, notTaken);
                emitter.Emit(OpCodes.Ldarg_0);
                emitter.Emit(OpCodes.Ldfld, FieldM);
                emitter.Emit(OpCodes.Ldc_I4, instruction.Register);
                emitter.Emit(OpCodes.Ldloc, locals.TempUInt);
                emitter.Emit(OpCodes.Ldc_I4_1);
                emitter.Emit(OpCodes.Add);
                emitter.Emit(OpCodes.Ldc_I4, (int)AddressMask);
                emitter.Emit(OpCodes.And);
                emitter.Emit(OpCodes.Stelem_I4);
                break;
            default:
                throw new NotSupportedException($"Opcode {instruction.Opcode} is not a conditional branch.");
        }

        EmitSetKConstant(emitter, instruction.OperandAddress);
        EmitSetRightHalfFalse(emitter);
        emitter.MarkLabel(notTaken);
        EmitIncrementCompleted(emitter);
        EmitReturn(emitter, JitBlockExit.Exited);
    }

    private static void EmitNtr(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitEffectiveAddress(emitter, instruction, locals);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldloc, locals.EffectiveAddress);
        emitter.Emit(OpCodes.Ldc_I4, 0x3F);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Stfld, FieldR);
        EmitIncrementCompleted(emitter);
    }

    private static void EmitAti(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitEffectiveAddress(emitter, instruction, locals);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldM);
        emitter.Emit(OpCodes.Ldloc, locals.EffectiveAddress);
        emitter.Emit(OpCodes.Ldc_I4, 0xF);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldA);
        emitter.Emit(OpCodes.Conv_U4);
        emitter.Emit(OpCodes.Ldc_I4, (int)AddressMask);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Stelem_I4);
        EmitStoreMConstant(emitter, 0, 0);
        EmitIncrementCompleted(emitter);
    }

    private static void EmitIta(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitEffectiveAddress(emitter, instruction, locals);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldM);
        emitter.Emit(OpCodes.Ldloc, locals.EffectiveAddress);
        emitter.Emit(OpCodes.Ldc_I4, 0xF);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Ldelem_U4);
        emitter.Emit(OpCodes.Conv_U8);
        emitter.Emit(OpCodes.Stfld, FieldA);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Call, MethodSetLogical);
        EmitIncrementCompleted(emitter);
    }

    private static void EmitMtj(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitSetEffectiveConstant(emitter, instruction.OperandAddress);
        EmitLoadM(emitter, instruction.Register, locals.TempUInt);
        int target = instruction.OperandAddress & 0xF;
        EmitStoreMFromLocal(emitter, target, locals.TempUInt);
        EmitStoreMConstant(emitter, 0, 0);
        EmitIncrementCompleted(emitter);
    }

    private static void EmitJPlusM(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitSetEffectiveConstant(emitter, instruction.OperandAddress);
        int target = instruction.OperandAddress & 0xF;
        EmitLoadM(emitter, target, locals.TempUInt);
        emitter.Emit(OpCodes.Ldloc, locals.TempUInt);
        EmitPushM(emitter, instruction.Register);
        emitter.Emit(OpCodes.Add);
        emitter.Emit(OpCodes.Ldc_I4, (int)AddressMask);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Stloc, locals.TempUInt);
        EmitStoreMFromLocal(emitter, target, locals.TempUInt);
        EmitStoreMConstant(emitter, 0, 0);
        EmitIncrementCompleted(emitter);
    }

    private static void EmitStop(IJitEmitter emitter, JitInstruction instruction)
    {
        EmitInstructionPrologue(emitter, instruction);
        EmitIncrementCompleted(emitter);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldc_I4_1);
        emitter.Emit(OpCodes.Stfld, FieldStopped);
        EmitReturn(emitter, JitBlockExit.Stopped);
    }

    private static void EmitInstructionPrologue(IJitEmitter emitter, JitInstruction instruction)
    {
        // FetchInstruction/ExecuteUnobservedBlock clear StackCorrection before every half.
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldc_I4_0);
        emitter.Emit(OpCodes.Stfld, FieldStackCorrection);

        // AdvanceInstructionHalf happens before dispatch in the interpreter.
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
            EmitSetRightHalfFalse(emitter);
        }
        else
        {
            emitter.Emit(OpCodes.Ldarg_0);
            emitter.Emit(OpCodes.Ldc_I4_1);
            emitter.Emit(OpCodes.Stfld, FieldIsRightHalf);
        }
    }

    private static void EmitEffectiveAddress(IJitEmitter emitter, JitInstruction instruction, Locals locals)
    {
        EmitPushM(emitter, instruction.Register);
        emitter.Emit(OpCodes.Ldc_I4, instruction.OperandAddress);
        emitter.Emit(OpCodes.Add);
        emitter.Emit(OpCodes.Ldc_I4, (int)AddressMask);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Stloc, locals.EffectiveAddress);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldloc, locals.EffectiveAddress);
        emitter.Emit(OpCodes.Stfld, FieldEffectiveAddress);
    }

    private static void EmitSetEffectiveConstant(IJitEmitter emitter, int value)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldc_I4, value);
        emitter.Emit(OpCodes.Stfld, FieldEffectiveAddress);
    }

    private static void EmitSetKConstant(IJitEmitter emitter, int value)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldc_I4, value);
        emitter.Emit(OpCodes.Stfld, FieldK);
    }

    private static void EmitSetRightHalfFalse(IJitEmitter emitter)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldc_I4_0);
        emitter.Emit(OpCodes.Stfld, FieldIsRightHalf);
    }

    private static void EmitSetStackCorrection(IJitEmitter emitter, int value)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldc_I4, value);
        emitter.Emit(OpCodes.Stfld, FieldStackCorrection);
    }

    private static void EmitPushM(IJitEmitter emitter, int register)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldM);
        emitter.Emit(OpCodes.Ldc_I4, register);
        emitter.Emit(OpCodes.Ldelem_U4);
    }

    private static void EmitLoadM(IJitEmitter emitter, int register, JitLocal local)
    {
        EmitPushM(emitter, register);
        emitter.Emit(OpCodes.Stloc, local);
    }

    private static void EmitStoreMFromLocal(IJitEmitter emitter, int register, JitLocal local)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldM);
        emitter.Emit(OpCodes.Ldc_I4, register);
        emitter.Emit(OpCodes.Ldloc, local);
        emitter.Emit(OpCodes.Stelem_I4);
    }

    private static void EmitStoreMConstant(IJitEmitter emitter, int register, int value)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldM);
        emitter.Emit(OpCodes.Ldc_I4, register);
        emitter.Emit(OpCodes.Ldc_I4, value);
        emitter.Emit(OpCodes.Stelem_I4);
    }

    private static void EmitStackPreDecrement(IJitEmitter emitter)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldM);
        emitter.Emit(OpCodes.Ldc_I4, 15);
        EmitPushM(emitter, 15);
        emitter.Emit(OpCodes.Ldc_I4_1);
        emitter.Emit(OpCodes.Sub);
        emitter.Emit(OpCodes.Ldc_I4, (int)AddressMask);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Stelem_I4);
    }

    private static void EmitStackPostIncrement(IJitEmitter emitter)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldM);
        emitter.Emit(OpCodes.Ldc_I4, 15);
        EmitPushM(emitter, 15);
        emitter.Emit(OpCodes.Ldc_I4_1);
        emitter.Emit(OpCodes.Add);
        emitter.Emit(OpCodes.Ldc_I4, (int)AddressMask);
        emitter.Emit(OpCodes.And);
        emitter.Emit(OpCodes.Stelem_I4);
    }

    private static void EmitIncrementCompleted(IJitEmitter emitter)
    {
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldarg_0);
        emitter.Emit(OpCodes.Ldfld, FieldCompleted);
        emitter.Emit(OpCodes.Ldc_I4_1);
        emitter.Emit(OpCodes.Add);
        emitter.Emit(OpCodes.Stfld, FieldCompleted);
    }

    private static void EmitReturn(IJitEmitter emitter, JitBlockExit exit)
    {
        emitter.Emit(OpCodes.Ldc_I4, (int)exit);
        emitter.Emit(OpCodes.Ret);
    }

    private static bool IsStackPreDecrement(JitInstruction instruction) =>
        instruction.OperandAddress == 0 && instruction.Register == 15;

    private static bool IsStackPostIncrement(JitInstruction instruction) =>
        instruction.OperandAddress == 0 && instruction.Register == 15;

    private static FieldInfo GetField(string name) =>
        typeof(JitExecutionContext).GetField(name, BindingFlags.Public | BindingFlags.Instance)
        ?? throw new MissingFieldException(typeof(JitExecutionContext).FullName, name);

    private static MethodInfo GetMethod(string name) =>
        typeof(JitRuntime).GetMethod(name, BindingFlags.Public | BindingFlags.Static)
        ?? throw new MissingMethodException(typeof(JitRuntime).FullName, name);
}
