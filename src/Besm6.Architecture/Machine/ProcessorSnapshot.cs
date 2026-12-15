using Besm6.Architecture.Numerics;

namespace Besm6.Architecture.Machine
{
    /// <summary>
    /// Неизменяемый снимок регистров процессора до или после инструкции.
    /// </summary>
    /// <remarks>
    /// Naming: C (C#) = M20/MOD (octal 020; decimal register 16) = reference M[MOD].
    /// CActive = RUU_MOD_RK (saved-flags bit 0x10). A probe that prints decimal
    /// M[13] is showing reference M15 (octal 017), not M13.
    /// </remarks>
    public sealed class ProcessorSnapshot : IProcessorState
    {
        public ProcessorSnapshot(IProcessorState state)
        {
            K = state.K;
            IsRightHalf = state.IsRightHalf;
            A = state.A;
            Y = state.Y;
            R = state.R;
            C = state.C;
            CActive = state.CActive;
            EffectiveAddress = state.EffectiveAddress;
            InterceptCount = state.InterceptCount;
            InterceptAddress = state.InterceptAddress;
            _m = state.M.ToArray();
            M = Array.AsReadOnly(_m);
        }

        /// <summary>Счётчик команд K.</summary>
        public uint K { get; }

        /// <summary>Признак правого полуслова.</summary>
        public bool IsRightHalf { get; }

        /// <summary>Аккумулятор A.</summary>
        public Word48 A { get; }

        /// <summary>Регистр младших разрядов Y.</summary>
        public Word48 Y { get; }

        /// <summary>Регистр режима R.</summary>
        public uint R { get; }

        /// <summary>Регистр модификации адреса: M20/MOD (octal 020), reference M[MOD].</summary>
        public uint C { get; }

        /// <summary>Признак модификации RUU_MOD_RK (saved-flags bit 0x10).</summary>
        public bool CActive { get; }

        /// <summary>Последний исполнительный адрес.</summary>
        public uint EffectiveAddress { get; }

        /// <summary>Счётчик перехвата арифметической ошибки.</summary>
        public int InterceptCount { get; }

        /// <summary>Адрес перехвата арифметической ошибки.</summary>
        public uint InterceptAddress { get; }

        /// <summary>Копия индексных регистров M0–M15.</summary>
        private readonly uint[] _m;
        public IReadOnlyList<uint> M { get; }
        ReadOnlySpan<uint> IReadOnlyRegisters.M => _m;
    }
}
