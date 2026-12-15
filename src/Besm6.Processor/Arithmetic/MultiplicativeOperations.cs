using Besm6.Architecture.Machine;
using Besm6.Architecture.Numerics;
using Besm6.Processor.Cpu;
using System;

namespace Besm6.Processor.Arithmetic
{
    /// <summary>
    /// Мультипликативные операции АЛУ: умножение и деление.
    /// </summary>
    internal sealed class MultiplicativeOperations
    {
        private readonly IRegisters _state;
        private readonly NormalizationAndRounding _normalizer;

        internal MultiplicativeOperations(IRegisters state, NormalizationAndRounding normalizer)
        {
            _state = state;
            _normalizer = normalizer;
        }

        /// <summary>Умножение аккумулятора A на операнд.</summary>
        // Preserve the original dispatcher call boundary despite the small wrapper.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization |
            System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal void Multiply(Word48 val)
        {
            var sink = new ImmediateArithmeticResultSink(_normalizer);
            ComputeMultiply(_state.A, val, ref sink);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization |
            System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static NormalizedArithmeticResult EvaluateMultiply(Word48 accumulator, Word48 previousY,
            uint mode, Word48 val)
        {
            var sink = new PreparedArithmeticResultSink(mode, previousY);
            ComputeMultiply(accumulator, val, ref sink);
            return sink.Result;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization |
            System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static void ComputeMultiply<TSink>(Word48 accumulator, Word48 val, ref TSink sink)
            where TSink : struct, IArithmeticResultSink
        {
            if (accumulator.Value == 0 || val.Value == 0)
            {
                sink.Zero();
                return;
            }

            MantissaExponent a = new MantissaExponent(accumulator);
            MantissaExponent word = new MantissaExponent(val);

            ulong y = (ulong)a.Multiply(word.Mantissa);
            a.Exponent += word.Exponent - 64;

            if (a.IsDenormal())
                a.NormalizeToTheRight();

            sink.Normalize(a, y, y != 0);
        }

        /// <summary>Деление аккумулятора A на операнд; деление на ноль выбрасывает исключение.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal void Divide(Word48 val)
        {
            var sink = new ImmediateArithmeticResultSink(_normalizer);
            ComputeDivide(_state.A, val, ref sink);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static NormalizedArithmeticResult EvaluateDivide(Word48 accumulator, Word48 previousY,
            uint mode, Word48 val)
        {
            var sink = new PreparedArithmeticResultSink(mode, previousY);
            ComputeDivide(accumulator, val, ref sink);
            return sink.Result;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static void ComputeDivide<TSink>(Word48 accumulator, Word48 val, ref TSink sink)
            where TSink : struct, IArithmeticResultSink
        {
            if (((val.Value ^ (val.Value << 1)) & ArchitectureConstants.BIT41) == 0)
                throw new ProcessorException("Division by zero");

            MantissaExponent dividend = new MantissaExponent(accumulator);
            MantissaExponent divisor = new MantissaExponent(val);

            // reference besm6_divide: 42-bit mantissa division, right normalization
            // when the quotient sign bit disagrees with its double-sign bit,
            // then the shared normalize_and_round path.
            ulong quotient = AuDivide((ulong)dividend.Mantissa & AuBits42,
                (ulong)divisor.Mantissa & AuBits42);
            uint exponent = unchecked(dividend.Exponent - divisor.Exponent + 64u);
            if ((((quotient >> 1) ^ quotient) & (ulong)ArchitectureConstants.BIT41) != 0)
            {
                quotient = (quotient >> 1) | (quotient & (ulong)ArchitectureConstants.BIT42);
                exponent++;
            }
            sink.Normalize(new MantissaExponent(exponent, (long)quotient), 0, false);
        }

        private const ulong AuBits42 = (1UL << 42) - 1;
        private const ulong AuLo = ((1UL << 40) - 1) >> 2;
        private const ulong AuLo39 = ((1UL << 40) - 1) >> 1;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static int AuBit(ulong value, int bitNumber) =>
            (int)((value >> (bitNumber - 1)) & 1);

        /// <summary>
        /// Bit-level model of the documented division algorithm / tools/b6div.py
        /// (TO-3 part IV, 4.16): 42-iteration non-restoring array with the
        /// printed table 4.4 digit selection and special final rounding.
        /// Inputs and output are 42-bit two's-complement mantissas.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static ulong AuDivide(ulong x, ulong y)
        {
            // Branch-light bit-step formulation of the documented 42-step division
            // table (same transitions and rounding as tools/b6div.py).
            int yneg = (int)((y >> 40) & 1);
            ulong s2 = x & AuLo39;
            ulong c2 = 0;
            int sud = (int)((((x >> 41) & 1) << 2) | (((x >> 40) & 1) << 1) | ((x >> 39) & 1));
            int pud = 0;
            int rud = (int)((((x >> 40) & 1) << 1) | ((x >> 39) & 1));
            int zuPlus = ((x >> 40) & 1) == 0 && yneg != 0 ? 1 : 0;
            ulong yMask = ~y & AuBits42;
            ulong lo39Mask = AuLo39;
            ulong loMask = AuLo;
            ulong loHiMask = AuLo >> 1;
            ulong pos = 0, neg = 0;

            for (int i = 0; i < 42; i++)
            {
                int act; // 0 = '+', 1 = '-', 2 = 's'
                if ((sud & 4) == 0)
                {
                    act = zuPlus != 0 ? 0 : 1;
                }
                else
                {
                    int selection = (sud & 3) + pud;
                    act = selection == 3 ? 2 : (((selection >= 4) ? 1 : 0) != yneg ? 1 : 0);
                }
                zuPlus = act == 0 ? 1 : 0;
                pos = (pos << 1) | (act == 1 ? 1UL : 0UL);
                neg = (neg << 1) | (act == 0 ? 1UL : 0UL);

                ulong loS, loC;
                if (act == 2)
                {
                    int a = (int)((s2 >> 38) & 1);
                    int b = (int)((c2 >> 38) & 1);
                    sud = 6 | (a ^ b);
                    pud = (a & b) << 1;
                    a = (int)((s2 >> 37) & 1);
                    b = (int)((c2 >> 37) & 1);
                    pud |= a & b;
                    loS = (s2 & loHiMask) | ((ulong)(a ^ b) << 37);
                    loC = c2 & loHiMask;
                }
                else
                {
                    ulong yv = act == 0 ? y : yMask;
                    ulong sm = s2 ^ c2 ^ (yv & lo39Mask);
                    ulong yLow = yv & lo39Mask;
                    ulong cr = ((s2 & c2) | (s2 & yLow) | (c2 & yLow)) << 1;
                    if (act == 1)
                        cr |= 1;
                    int t39 = rud & 1;
                    int t40 = rud >> 1;
                    int y41 = (int)((yv >> 40) & 1);
                    int y40 = (int)((yv >> 39) & 1);
                    sud = ((t40 ^ y41 ^ (t39 & y40)) << 2) |
                        ((t39 ^ y40) << 1) | (int)((sm >> 38) & 1);
                    pud = (int)(((cr >> 39) & 1) << 1) | (int)((cr >> 38) & 1);
                    loS = sm & loMask;
                    loC = cr & loMask;
                }
                rud = ((sud & 3) + pud) & 3;
                s2 = loS << 1;
                c2 = loC << 1;
            }

            int pe = (int)(pos & 1);
            int ne = (int)(neg & 1);
            pos >>= 1;
            neg >>= 1;
            int p1 = (int)(pos & 1);
            int n1 = (int)(neg & 1);
            int dpr = pe != 0 || (ne == 0 && pe == 0) || (p1 == 0 && ne != 0 && n1 == 0) ? 1 : 0;
            int r1 = pe != 0 && (n1 != 0 || p1 != 0) ? 1 : 0;
            return (pos + (~neg & AuBits42) + (ulong)dpr + (ulong)r1) & AuBits42;
        }
    }
}
