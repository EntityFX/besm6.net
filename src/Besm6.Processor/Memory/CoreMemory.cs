using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Besm6.Processor.Memory
{
    /// <summary>
    /// Реализация основной оперативной памяти БЭСМ-6.
    /// Банки сохраняют прежнюю нумерацию; слова хранятся в одном массиве.
    /// </summary>
    public class CoreMemory : IHostMemory, IOperandMemory, ICommandMemory
    {
        private readonly Word48[] _words;
        private const uint NumBanks = 8;
        
        public int Size => _words.Length;

        // Opt-in side JIT write notification (for code invalidation). Null by default:
        // existing execution pays only a null check on stores.
        internal Action<uint, int>? WriteObserver { get; set; }

        public CoreMemory(uint size = 32768)
        {
            if (size < 0) throw new ArgumentException("Size cannot be negative");
            if (size % NumBanks != 0)
                throw new ArgumentException($"Memory size must be divisible by the number of banks ({NumBanks})");

            _words = new Word48[size];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Word48 Read(uint address)
        {
            Word48[] words = _words;
            if (address >= (uint)words.Length)
                ThrowAccessViolation(address);
            return words[address];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(uint address, Word48 word)
        {
            Word48[] words = _words;
            if (address >= (uint)words.Length)
                ThrowAccessViolation(address);
            words[address] = word;
            WriteObserver?.Invoke(address, 1);
        }

        /// <summary>JIT store path: caller performs watch/self-mod notification explicitly.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteFast(uint address, Word48 word)
        {
            Word48[] words = _words;
            if (address >= (uint)words.Length)
                ThrowAccessViolation(address);
            words[address] = word;
        }

        /// <summary>Fast JIT read returning the raw 48-bit word value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ulong ReadWordValueFast(uint address)
        {
            Word48[] words = _words;
            if (address >= (uint)words.Length)
                ThrowAccessViolation(address);
            return words[address].Value;
        }

        /// <summary>Fast JIT store from a raw 48-bit word value, without observer callback.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteWordValueFast(uint address, ulong value)
        {
            Word48[] words = _words;
            if (address >= (uint)words.Length)
                ThrowAccessViolation(address);
            words[address] = new Word48(value);
        }

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowAccessViolation(uint address) =>
            throw new IndexOutOfRangeException($"Memory access violation at address 0x{address:X5} (Bank {address % NumBanks})");

        public void StoreCommand(uint address, Word48 word) => Write(address, word);

        // Метод для симуляции задержек доступа при конфликтах в банках
        public long GetAccessTimeNs(int address)
        {
            // В реальном БЭСМ-6 время цикла 2 мкс, время выборки 0,9 мкс.
            // Здесь мы просто возвращаем базовое время выборки.
            return 900; 
        }
    }
}
