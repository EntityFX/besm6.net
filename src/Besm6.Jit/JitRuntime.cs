using System.Runtime.CompilerServices;
using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Processor.Arithmetic;
using Besm6.Processor.Cpu;
using Besm6.Jit.Contracts;

namespace Besm6.Jit;

/// <summary>
/// Semantic helpers called by generated blocks. They preserve Processor rules
/// (C/index address modification, stack correction, zero-address operand access,
/// exact shared ALU evaluation, 48-bit truncation, logical/multiplicative/additive
/// mode registers and self-modification detection) while avoiding per-instruction
/// fetch/decode/dispatch overhead. The interpreter remains the reference path.
/// </summary>
public static class JitRuntime
{
    private const uint AddressMask = 0x7FFF;
    private const ulong Bits48 = ArchitectureConstants.BITS48;
    private const ulong Bit48 = ArchitectureConstants.BIT48;
    private const ulong Bit41 = ArchitectureConstants.BIT41;
    private const ulong Bits40 = ArchitectureConstants.BITS40;
    private const ulong Bits41 = ArchitectureConstants.BITS41;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FetchInstructionForBlock(
        JitExecutionContext context, uint address, bool rightHalf, uint expectedRawHalf)
    {
        context.InstructionStarted = false;
        uint normalized = address & AddressMask;
        if (normalized == 0)
            throw new ProcessorException("Jump to zero");
        Word48 fetched = context.Memory.FetchInstructionForJit(normalized, rightHalf);
        uint actual = rightHalf
            ? (uint)(fetched.Value & 0xFFFFFFUL)
            : (uint)((fetched.Value >> 24) & 0xFFFFFFUL);
        context.RawInstruction = actual;
        if (actual != expectedRawHalf)
            throw new JitInstructionMismatchException(normalized, rightHalf);
        context.Memory.PrefetchInstruction(
            (normalized + (rightHalf ? 2u : 1u)) & AddressMask);
        context.InstructionStarted = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void NotifyInstructionCompleted(JitExecutionContext context)
    {
        context.InstructionCompleted?.Invoke();
        context.HardwareInstructionCompleted?.Invoke();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong LoadWord(JitExecutionContext context, uint address)
    {
        uint normalized = address & AddressMask;
        if (normalized == context.WatchedLoadAddress)
            context.MemoryWatchCheck?.Invoke(normalized, 2);
        if (normalized == 0)
        {
            if (context.Memory.TracksZeroOperandAddress)
                _ = context.Memory.Read(0);
            return 0;
        }
        if (context.Core is { } core)
            return core.ReadWordValueFast(normalized);
        return context.Memory.Read(normalized).Value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreWord(JitExecutionContext context, uint address, ulong value)
    {
        uint normalized = address & AddressMask;
        if (normalized == context.WatchedStoreAddress)
            context.MemoryWatchCheck?.Invoke(normalized, 1);
        if (normalized == 0)
        {
            if (context.Memory.TracksZeroOperandAddress)
                context.Memory.Write(0, new Word48(value));
            return;
        }
        if (context.Core is { } core)
        {
            core.WriteWordValueFast(normalized, value);
        }
        else
        {
            context.Memory.Write(normalized, new Word48(value));
        }
        context.Cache?.InvalidateWordFast(normalized);
        if (normalized >= context.BlockRangeStart && normalized < context.BlockRangeEndExclusive)
            context.CodeModified = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetLogical(JitExecutionContext context)
    {
        context.R = ((context.R & ~(uint)RFlags.Mode) | (uint)RFlags.Log) & 0x3F;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetAdditive(JitExecutionContext context) =>
        context.R = ((context.R & ~(uint)RFlags.Mode) | (uint)RFlags.Add) & 0x3F;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetMultiplicative(JitExecutionContext context) =>
        context.R = ((context.R & ~(uint)RFlags.Mode) | (uint)RFlags.Mult) & 0x3F;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAdditive(JitExecutionContext context) =>
        (context.R & (uint)RFlags.Add) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsMultiplicative(JitExecutionContext context) =>
        (context.R & ((uint)RFlags.Add | (uint)RFlags.Mult)) == (uint)RFlags.Mult;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLogical(JitExecutionContext context) =>
        (context.R & (uint)RFlags.Mode) == (uint)RFlags.Log;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Addr(uint value) => value & AddressMask;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClearCActive(JitExecutionContext context) => context.CActive = false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FinalizeModification(JitExecutionContext context, uint nextC)
    {
        if (nextC != 0)
        {
            context.C = nextC;
            context.CActive = true;
        }
        else
        {
            context.CActive = false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Branch(JitExecutionContext context, uint address)
    {
        context.K = address;
        context.IsRightHalf = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint EffectiveAddress(JitExecutionContext context, uint baseAddress, int register, bool prepareStack)
    {
        if (prepareStack && baseAddress == 0 && register == 15)
        {
            context.M[15] = Addr(context.M[15] - 1);
            context.StackCorrection = 1;
        }
        uint address = Addr(baseAddress + context.M[register]);
        context.EffectiveAddress = address;
        return address;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Publish(JitExecutionContext context, NormalizedArithmeticResult result)
    {
        context.A = result.A.Value;
        context.Y = result.Y.Value;
        if (result.Overflow)
            throw new ProcessorException("Arithmetic overflow");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Shift(JitExecutionContext context, int nbits)
    {
        context.Y = 0;
        if (nbits > 0)
        {
            if (nbits < 48)
            {
                context.Y = (context.A << (48 - nbits)) & Bits48;
                context.A >>= nbits;
            }
            else
            {
                context.Y = context.A >> (nbits - 48);
                context.A = 0;
            }
        }
        else if (nbits < 0)
        {
            int n = -nbits;
            if (n < 48)
            {
                context.Y = context.A >> (48 - n);
                context.A = (context.A << n) & Bits48;
            }
            else
            {
                context.Y = (context.A << (n - 48)) & Bits48;
                context.A = 0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong CyclicAdd(ulong a, ulong b)
    {
        ulong result = a + b;
        return (result & (1UL << 48)) == 0 ? result : (result + 1) & Bits48;
    }

    // ─── Memory / load-store / stacks ────────────────────────────────────
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Xta(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        context.A = LoadWord(context, address);
        SetLogical(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Atx(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        StoreWord(context, address, context.A);
        if (baseAddress == 0 && register == 15)
            context.M[15] = Addr(context.M[15] + 1);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Stx(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        StoreWord(context, address, context.A);
        context.M[15] = Addr(context.M[15] - 1);
        context.StackCorrection = 1;
        context.A = LoadWord(context, context.M[15]);
        SetLogical(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Xts(JitExecutionContext context, uint baseAddress, int register)
    {
        StoreWord(context, context.M[15], context.A);
        context.M[15] = Addr(context.M[15] + 1);
        context.StackCorrection = unchecked(-1);
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        context.A = LoadWord(context, address);
        SetLogical(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Its(JitExecutionContext context, uint baseAddress, int register)
    {
        if (context.SupervisorPrivileged)
        {
            int privilegedTarget = (int)((baseAddress + context.M[register]) & 31);
            if (privilegedTarget >= 16)
            {
                if (!CanReadSupervisorSpecial(context, privilegedTarget)) { context.AbortBlock = true; return; }
                StoreWord(context, context.M[15], context.A);
                context.M[15] = Addr(context.M[15] + 1);
                if (!TryReadSupervisorSpecial(context, privilegedTarget, out uint value))
                { context.AbortBlock = true; return; }
                context.EffectiveAddress = (uint)privilegedTarget;
                context.A = value;
                SetLogical(context);
                ClearCActive(context);
                return;
            }
            StoreWord(context, context.M[15], context.A);
            context.M[15] = Addr(context.M[15] + 1);
            context.EffectiveAddress = (uint)privilegedTarget;
            context.A = privilegedTarget == 0 ? 0 : Addr(context.M[privilegedTarget]);
            SetLogical(context);
            ClearCActive(context);
            return;
        }
        StoreWord(context, context.M[15], context.A);
        context.M[15] = Addr(context.M[15] + 1);
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        context.A = Addr(context.M[address & 0xF]);
        SetLogical(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Sti(JitExecutionContext context, uint baseAddress, int register)
    {
        uint target;
        if (context.SupervisorPrivileged)
        {
            uint privilegedAddress = Addr(baseAddress + context.M[register]);
            target = privilegedAddress & 31u;
            if (target >= 16)
            {
                if (!CanWriteSupervisorSpecial(context, (int)target)) { context.AbortBlock = true; return; }
                context.M[15] = Addr(context.M[15] - 1);
                context.StackCorrection = 1;
                ulong privilegedOldA = context.A;
                ulong privilegedWord = LoadWord(context, context.M[15]);
                if (!TryWriteSupervisorSpecial(context, (int)target, Addr((uint)privilegedOldA)))
                { context.AbortBlock = true; return; }
                context.EffectiveAddress = target;
                context.A = privilegedWord;
                SetLogical(context);
                ClearCActive(context);
                return;
            }
            context.EffectiveAddress = target;
        }
        else
        {
            uint targetAddress = EffectiveAddress(context, baseAddress, register, prepareStack: false);
            target = targetAddress & 15u;
        }
        uint loadAddress;
        if (target != 15)
        {
            context.M[15] = Addr(context.M[15] - 1);
            context.StackCorrection = 1;
            loadAddress = context.M[15];
        }
        else
        {
            loadAddress = Addr((uint)context.A);
        }
        ulong oldA = context.A;
        ulong word = LoadWord(context, loadAddress);
        context.A = word;
        SetLogical(context);
        if (target != 0 || !context.SupervisorPrivileged) context.M[target] = Addr((uint)oldA);
        context.M[0] = 0;
        ClearCActive(context);
    }

    private static bool CanReadSupervisorSpecial(JitExecutionContext context, int target) =>
        target == 16 || ((target is 23 or 26 or 27) && context.Memory is IHardwareJitMemory);

    private static bool CanWriteSupervisorSpecial(JitExecutionContext context, int target) =>
        target == 16 || (target == 17 && context.Memory is IHardwareJitMemory) ||
        ((target is 23 or 26 or 27) && context.Memory is IHardwareJitMemory);

    private static bool TryReadSupervisorSpecial(JitExecutionContext context, int target, out uint value)
    {
        if (target == 16) { value = context.C; return true; }
        if ((target is 23 or 26 or 27) && context.Memory is IHardwareJitMemory hardware &&
            hardware.TryReadSupervisorModifier(target, out value))
            return true;
        value = 0;
        return false;
    }

    private static bool TryWriteSupervisorSpecial(JitExecutionContext context, int target, uint value)
    {
        value &= 0x7FFF;
        if (target == 16) { context.C = value; return true; }
        if (target == 17)
        {
            if (context.Memory is not IHardwareJitMemory hardware) return false;
            hardware.ApplySupervisorStatus(value);
            context.BlockEnded = true;
            return true;
        }
        if ((target is 23 or 26 or 27) && context.Memory is IHardwareJitMemory specialHardware)
            return specialHardware.TryWriteSupervisorModifier(target, value);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Wtc(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        uint nextC = Addr((uint)LoadWord(context, address));
        FinalizeModification(context, nextC);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Utc(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        FinalizeModification(context, address);
    }

    // ─── Index / control ────────────────────────────────────────────────
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Ati(JitExecutionContext context, uint baseAddress, int register)
    {
        if (context.SupervisorPrivileged)
        {
            uint privilegedAddress = Addr(baseAddress + context.M[register]);
            int target = (int)(privilegedAddress & 31);
            if (target >= 16)
            {
                if (!TryWriteSupervisorSpecial(context, target, Addr((uint)context.A)))
                { context.AbortBlock = true; return; }
                context.EffectiveAddress = (uint)target;
                ClearCActive(context);
                return;
            }
            context.EffectiveAddress = (uint)target;
            if (target != 0) context.M[target] = Addr((uint)context.A);
            ClearCActive(context);
            return;
        }
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        context.M[address & 0xF] = Addr((uint)context.A);
        context.M[0] = 0;
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Ita(JitExecutionContext context, uint baseAddress, int register)
    {
        if (context.SupervisorPrivileged)
        {
            uint privilegedAddress = Addr(baseAddress + context.M[register]);
            int target = (int)(privilegedAddress & 31);
            if (target >= 16)
            {
                if (!TryReadSupervisorSpecial(context, target, out uint specialValue))
                { context.AbortBlock = true; return; }
                context.EffectiveAddress = (uint)target;
                context.A = specialValue;
                SetLogical(context);
                ClearCActive(context);
                return;
            }
            context.EffectiveAddress = (uint)target;
            context.A = target == 0 ? 0 : Addr(context.M[target]);
            SetLogical(context);
            ClearCActive(context);
            return;
        }
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        context.A = Addr(context.M[address & 0xF]);
        SetLogical(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Mtj(JitExecutionContext context, uint baseAddress, int register)
    {
        if (context.SupervisorPrivileged)
        {
            int target = (int)(baseAddress & 31);
            if (target >= 16)
            {
                if (!TryWriteSupervisorSpecial(context, target, Addr(context.M[register])))
                { context.AbortBlock = true; return; }
                context.EffectiveAddress = (uint)target;
                ClearCActive(context);
                return;
            }
            context.EffectiveAddress = (uint)target;
            if (target != 0) context.M[target] = Addr(context.M[register]);
            ClearCActive(context);
            return;
        }
        context.EffectiveAddress = baseAddress;
        context.M[baseAddress & 0xF] = context.M[register];
        context.M[0] = 0;
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void JPlusM(JitExecutionContext context, uint baseAddress, int register)
    {
        if (context.SupervisorPrivileged)
        {
            int privilegedTarget = (int)(baseAddress & 31);
            if (privilegedTarget >= 16)
            {
                if (!TryWriteSupervisorSpecial(context, privilegedTarget, Addr(context.M[register])))
                { context.AbortBlock = true; return; }
                context.EffectiveAddress = (uint)privilegedTarget;
                ClearCActive(context);
                return;
            }
            context.EffectiveAddress = (uint)privilegedTarget;
            if (privilegedTarget != 0)
                context.M[privilegedTarget] = Addr(context.M[privilegedTarget] + context.M[register]);
            ClearCActive(context);
            return;
        }
        context.EffectiveAddress = baseAddress;
        int target = (int)(baseAddress & 0xF);
        context.M[target] = Addr(context.M[target] + context.M[register]);
        context.M[0] = 0;
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Vtm(JitExecutionContext context, uint baseAddress, int register)
    {
        if (context.SupervisorPrivileged && register == 0)
        {
            if (context.Memory is IHardwareJitMemory hardware)
                hardware.ApplySupervisorAddressControls(baseAddress);
            else context.AbortBlock = true;
            context.BlockEnded = true;
            ClearCActive(context);
            return;
        }
        context.EffectiveAddress = baseAddress;
        context.M[register] = baseAddress;
        context.M[0] = 0;
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Utm(JitExecutionContext context, uint baseAddress, int register)
    {
        if (context.SupervisorPrivileged && register == 0)
        {
            if (context.Memory is IHardwareJitMemory hardware)
                hardware.ApplySupervisorAddressControls(baseAddress);
            else context.AbortBlock = true;
            context.BlockEnded = true;
            ClearCActive(context);
            return;
        }
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        context.M[register] = address;
        context.M[0] = 0;
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Uj(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        Branch(context, address);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Vjm(JitExecutionContext context, uint baseAddress, int register)
    {
        context.EffectiveAddress = baseAddress;
        uint returnWord = Addr(context.K + (context.IsRightHalf ? 1u : 0u));
        context.M[register] = returnWord;
        context.M[0] = 0;
        Branch(context, baseAddress);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Vzm(JitExecutionContext context, uint baseAddress, int register)
    {
        context.EffectiveAddress = baseAddress;
        if (context.M[register] == 0)
            Branch(context, baseAddress);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void V1m(JitExecutionContext context, uint baseAddress, int register)
    {
        context.EffectiveAddress = baseAddress;
        if (context.M[register] != 0)
            Branch(context, baseAddress);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Op36(JitExecutionContext context, uint baseAddress, int register) =>
        Vzm(context, baseAddress, register);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Vlm(JitExecutionContext context, uint baseAddress, int register)
    {
        context.EffectiveAddress = baseAddress;
        if (context.M[register] != 0)
        {
            context.M[register] = Addr(context.M[register] + 1);
            Branch(context, baseAddress);
        }
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Uza(JitExecutionContext context, uint baseAddress, int register) =>
        ConditionalA(context, baseAddress, register, branchOnZero: true);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void U1a(JitExecutionContext context, uint baseAddress, int register) =>
        ConditionalA(context, baseAddress, register, branchOnZero: false);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ConditionalA(JitExecutionContext context, uint baseAddress, int register, bool branchOnZero)
    {
        ulong oldA = context.A;
        context.Y = oldA;
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        bool condition;
        bool hasMode = true;
        if (IsAdditive(context))
            condition = (oldA & Bit41) == 0;
        else if (IsMultiplicative(context))
            condition = (oldA & Bit48) != 0;
        else if (IsLogical(context))
            condition = oldA == 0;
        else
        {
            condition = false;
            hasMode = false;
        }
        if (hasMode)
        {
            if (!branchOnZero)
                condition = !condition;
        }
        else
        {
            // Uza has an explicit "else break"; U1a falls through to Branch.
            condition = !branchOnZero;
        }
        if (condition)
            Branch(context, address);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Stop(JitExecutionContext context, uint baseAddress, int register)
    {
        context.Stopped = true;
    }

    // ─── Arithmetic ALU ─────────────────────────────────────────────────
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void APlusX(JitExecutionContext context, uint baseAddress, int register) =>
        AddSub(context, baseAddress, register, negateA: false, negateVal: false);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void AMinusX(JitExecutionContext context, uint baseAddress, int register) =>
        AddSub(context, baseAddress, register, negateA: false, negateVal: true);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void XMinusA(JitExecutionContext context, uint baseAddress, int register) =>
        AddSub(context, baseAddress, register, negateA: true, negateVal: false);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Amx(JitExecutionContext context, uint baseAddress, int register) =>
        AddSub(context, baseAddress, register, negateA: true, negateVal: true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddSub(JitExecutionContext context, uint baseAddress, int register, bool negateA, bool negateVal)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        ulong word = LoadWord(context, address);
        var result = AdditiveOperations.EvaluateAdd(
            new Word48(context.A), new Word48(context.Y), context.R, new Word48(word), negateA, negateVal);
        Publish(context, result);
        SetAdditive(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void AMulX(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        ulong word = LoadWord(context, address);
        var result = MultiplicativeOperations.EvaluateMultiply(
            new Word48(context.A), new Word48(context.Y), context.R, new Word48(word));
        Publish(context, result);
        SetMultiplicative(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ADivX(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        ulong word = LoadWord(context, address);
        var result = MultiplicativeOperations.EvaluateDivide(
            new Word48(context.A), new Word48(context.Y), context.R, new Word48(word));
        Publish(context, result);
        SetMultiplicative(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Avx(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        bool negate = ((LoadWord(context, address) >> 40) & 1UL) != 0;
        var result = AdditiveOperations.EvaluateChangeSign(new Word48(context.A), context.R, negate);
        Publish(context, result);
        SetAdditive(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Aax(JitExecutionContext context, uint baseAddress, int register) =>
        Logical(context, baseAddress, register, LogicalArithmeticOperation.And);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Aex(JitExecutionContext context, uint baseAddress, int register) =>
        Logical(context, baseAddress, register, LogicalArithmeticOperation.Xor);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Aox(JitExecutionContext context, uint baseAddress, int register) =>
        Logical(context, baseAddress, register, LogicalArithmeticOperation.Or);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Apx(JitExecutionContext context, uint baseAddress, int register) =>
        Logical(context, baseAddress, register, LogicalArithmeticOperation.Pack);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Aux(JitExecutionContext context, uint baseAddress, int register) =>
        Logical(context, baseAddress, register, LogicalArithmeticOperation.Unpack);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Logical(JitExecutionContext context, uint baseAddress, int register,
        LogicalArithmeticOperation operation)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        ulong word = LoadWord(context, address);
        var result = LogicalArithmeticOperations.Evaluate(new Word48(context.A), new Word48(word), operation);
        context.A = result.A.Value;
        context.Y = result.Y.Value;
        SetLogical(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Arx(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        ulong word = LoadWord(context, address);
        context.A = CyclicAdd(context.A, word);
        context.Y = 0;
        SetMultiplicative(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Acx(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        ulong word = LoadWord(context, address);
        ulong ones = (ulong)ProcessorBitOperations.Besm6CountOnes(context.A);
        context.A = CyclicAdd(ones, word);
        context.Y = 0;
        SetLogical(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Anx(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        ulong currentA = context.A;
        if (currentA != 0)
        {
            int bit = ProcessorBitOperations.Besm6HighestBit(currentA);
            Shift(context, 48 - bit);
            context.A = (ulong)bit;
        }
        else
        {
            context.Y = 0;
        }
        ulong word = LoadWord(context, address);
        context.A = CyclicAdd(context.A, word);
        SetLogical(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void EPlusX(JitExecutionContext context, uint baseAddress, int register) =>
        ExponentFromMemory(context, baseAddress, register, positive: true);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void EMinusX(JitExecutionContext context, uint baseAddress, int register) =>
        ExponentFromMemory(context, baseAddress, register, positive: false);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExponentFromMemory(JitExecutionContext context, uint baseAddress, int register, bool positive)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        int exponent = (int)(LoadWord(context, address) >> 41);
        int delta = positive ? exponent - 64 : 64 - exponent;
        var result = AdditiveOperations.EvaluateAddExponent(new Word48(context.A), context.R, delta);
        Publish(context, result);
        SetMultiplicative(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void EPlusN(JitExecutionContext context, uint baseAddress, int register) =>
        ExponentImmediate(context, baseAddress, register, subtract: false);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void EMinusN(JitExecutionContext context, uint baseAddress, int register) =>
        ExponentImmediate(context, baseAddress, register, subtract: true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExponentImmediate(JitExecutionContext context, uint baseAddress, int register, bool subtract)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        int exponent = (int)(address & 0x7F);
        int delta = subtract ? 64 - exponent : exponent - 64;
        var result = AdditiveOperations.EvaluateAddExponent(new Word48(context.A), context.R, delta);
        Publish(context, result);
        SetMultiplicative(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Asx(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        int nbits = (int)(LoadWord(context, address) >> 41) - 64;
        Shift(context, nbits);
        SetLogical(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Asn(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        Shift(context, (int)(address & 0x7F) - 64);
        SetLogical(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Xtr(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: true);
        context.R = (uint)((LoadWord(context, address) >> 41) & 0x3F);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Ntr(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        context.R = address & 0x3F;
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Rte(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        context.A = ((ulong)(context.R & address & 0x7F)) << 41;
        SetLogical(context);
        ClearCActive(context);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Yta(JitExecutionContext context, uint baseAddress, int register)
    {
        uint address = EffectiveAddress(context, baseAddress, register, prepareStack: false);
        if (IsLogical(context))
        {
            context.A = context.Y;
        }
        else
        {
            ulong savedY = context.Y;
            context.A = (context.A & ~Bits41) | (context.Y & Bits40);
            var result = AdditiveOperations.EvaluateAddExponent(
                new Word48(context.A), context.R, (int)(address & 0x7F) - 64);
            context.A = result.A.Value;
            context.Y = result.Y.Value;
            if (result.Overflow)
                throw new ProcessorException("Arithmetic overflow");
            context.A = result.A.Value;
            context.Y = savedY;
        }
        ClearCActive(context);
    }
}
