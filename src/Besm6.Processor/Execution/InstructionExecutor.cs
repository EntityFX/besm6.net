using Besm6.Processor.Diagnostics;
using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Processor.Arithmetic;
using Besm6.Processor.Cpu;
using Besm6.Processor.Memory;
using Besm6.Processor.Contracts;

namespace Besm6.Processor.Execution
{
    /// <summary>
    /// Единый конвейер fetch/decode/dispatch/finalize для одного полуслова БЭСМ-6.
    /// </summary>
    public sealed partial class InstructionExecutor
    {
        private readonly IInstructionHost _processor;
        private readonly IMutableProcessorState _state;
        private readonly ProcessorMemoryAccess _memory;
        private readonly MemoryInstructionExecutor _memoryInstructions;
        private readonly IndexInstructionExecutor _indexInstructions;
        private readonly ControlInstructionExecutor _controlInstructions;
        private readonly ExtracodeInstructionExecutor _extracodeInstructions;
        private const int DecodeCacheSize = 65536;
        private CachedInstruction[]? _decodeCache;

        internal bool InstructionCacheEnabled
        {
            get => _decodeCache is not null;
            set => _decodeCache = value ? _decodeCache ?? new CachedInstruction[DecodeCacheSize] : null;
        }

        private struct CachedInstruction
        {
            internal uint Tag;
            internal DecodedInstruction Instruction;
        }

        internal InstructionExecutor(
            IInstructionHost processor,
            IMutableProcessorState state,
            ProcessorMemoryAccess memory,
            IAlu alu)
        {
            _processor = processor;
            _state = state;
            _memory = memory;
            _memoryInstructions = new MemoryInstructionExecutor(state, memory, alu, processor.Supervisor);
            _indexInstructions = new IndexInstructionExecutor(state, memory, _memoryInstructions);
            _controlInstructions = new ControlInstructionExecutor(state, memory, _memoryInstructions);
            _extracodeInstructions = new ExtracodeInstructionExecutor(state);
        }

        internal Func<ExtracodeCall, bool>? ExtracodeDispatch
        {
            get => _extracodeInstructions.Dispatch;
            set => _extracodeInstructions.Dispatch = value;
        }

        /// <summary>Выполняет одну инструкцию; true означает команду STOP.</summary>
        public bool Execute()
        {
            EnsureNoPreparedInstruction();
            _processor.LastStepCompleted = true;
            try
            {
                return _processor.Supervisor is null ? ExecuteCore() : ExecuteSupervisor();
            }
            catch (DebugWatchAbortException)
            {
                return false;
            }
        }

        private bool ExecuteCore()
        {
            var fetched = FetchInstruction();
            return ExecuteFetchedInstruction(in fetched);
        }

        private FetchedInstruction FetchInstruction(Word48? transferredWord = null)
        {
            _state.StackCorrection = 0;
            _state.K = ArchitectureConstants.NormalizeAddress(_state.K);

            ulong rawWord = transferredWord is { } transfer ? _memory.AcceptTransferredFetch(_state.K, transfer) : _memory.MemFetch(_state.K, _state.IsRightHalf);
            // reference cpu_one_inst mmu_prefetch: two words ahead after a right half,
            // next word after a left half, before executing the current instruction.
            if (transferredWord is null)
                _memory.PrefetchInstruction(ArchitectureConstants.NormalizeAddress(
                    _state.K + (_state.IsRightHalf ? 2u : 1u)));
            uint rawInstruction = _state.IsRightHalf
                ? (uint)rawWord
                : (uint)(rawWord >> 24);
            rawInstruction &= 0xFF_FFFFu;
            _state.RawInstruction = rawInstruction;

            DecodedInstruction instruction;
            if (_decodeCache is { } cache)
            {
                // Fetch still occurs for every half. Compare the actual bits, so writes
                // through any memory interface (including the other half) take effect.
                uint index = (_state.K << 1) | (_state.IsRightHalf ? 1u : 0u);
                ref CachedInstruction entry = ref cache[index];
                uint tag = rawInstruction + 1; // Zero is a valid instruction, not an empty entry.
                if (entry.Tag != tag)
                {
                    entry.Instruction = InstructionCodec.DecodeHalf(rawInstruction);
                    entry.Tag = tag;
                }
                instruction = entry.Instruction;
            }
            else
                instruction = InstructionCodec.DecodeHalf(rawInstruction);
            uint opcode = (uint)instruction.Opcode;
            if (_state.DebugState.DebugFetchArmed && !_state.IsRightHalf && _processor.DebugCheckFetch(_state.K, opcode))
                return new(_state.K, _state.IsRightHalf, rawWord, rawInstruction, instruction, false);

            _processor.TraceInstruction?.Invoke(
                _state.K,
                _state.IsRightHalf,
                rawInstruction,
                opcode);
            _processor.CanonPre(rawWord, rawInstruction, instruction);

            return new(_state.K, _state.IsRightHalf, rawWord, rawInstruction, instruction, true);
        }

        private bool ExecuteFetchedInstruction(in FetchedInstruction fetched)
        {
            if (!fetched.ShouldExecute) return false;
            DecodedInstruction instruction = fetched.Instruction;
            var frame = BeginFetchedInstruction(in fetched);

            InstructionOutcome outcome;
            try
            {
                outcome = _processor.Supervisor is { } supervisor
                    ? DispatchSupervisor(supervisor, ref frame) : Dispatch(ref frame);
            }
            catch (ProcessorException exception) when (string.IsNullOrEmpty(exception.Message))
            {
                FinalizeInstruction(ref frame, updateRegistersAndModification: false);
                throw;
            }

            FinalizeInstruction(ref frame, updateRegistersAndModification: true);
            return outcome == InstructionOutcome.Stop;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private ExecutionFrame BeginFetchedInstruction(in FetchedInstruction fetched)
        {
            DecodedInstruction instruction = fetched.Instruction;
            var frame = new ExecutionFrame
            {
                Instruction = instruction,
                Address = instruction.Address,
                EffectiveAddress = _state.EffectiveAddress,
                A = _state.A.Value,
                Y = _state.Y.Value,
            };

            AdvanceInstructionHalf();
            frame.Address = ModifiedInstructionAddress(frame.Address);

            return frame;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private uint ModifiedInstructionAddress(uint address) => _state.CActive
            ? ArchitectureConstants.NormalizeAddress(address + _state.C) : address;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private InstructionOutcome Dispatch(ref ExecutionFrame frame)
        {
            uint opcode = (uint)frame.Instruction.Opcode;
            if (opcode <= (uint)Opcode.Ntr)
                return _memoryInstructions.Execute(ref frame);
            if (opcode is >= (uint)Opcode.Ati and <= (uint)Opcode.Op47)
                return _indexInstructions.Execute(ref frame);
            if (opcode >= (uint)Opcode.Utc)
                return _controlInstructions.Execute(ref frame);
            if (ExtracodeInstructionExecutor.CanExecute(frame.Instruction.Opcode))
                return _extracodeInstructions.Execute(ref frame);
            return ThrowUnknownInstruction(opcode);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static InstructionOutcome ThrowUnknownInstruction(uint opcode) =>
            throw new ProcessorException($"Unknown instruction {opcode}");

        /// <summary>
        /// Run ordinary instructions without per-step runtime/CPU wrappers.
        /// Stop before an extracode: it can install hooks and must retain the
        /// observable Step completion order in MachineCore.
        /// </summary>
        internal bool ExecuteUnobservedBlock(int count, ref long completed, ref ulong tick)
        {
            _processor.LastStepCompleted = true;
            try
            {
                if (_processor.InstructionAccounting is { } session)
                {
                    if (session is ProcessorInstructionAccounting processorSession)
                    {
                        var processorAccounting = new ProcessorBlockAccounting(processorSession);
                        return ExecuteUnobservedBlock(count, ref completed, ref tick, ref processorAccounting);
                    }
                    var accounting = new CountedBlockAccounting(session);
                    return ExecuteUnobservedBlock(count, ref completed, ref tick, ref accounting);
                }
                var uncounted = new UncountedBlockAccounting();
                return ExecuteUnobservedBlock(count, ref completed, ref tick, ref uncounted);
            }
            catch (DebugWatchAbortException)
            {
                // Match Execute + FunctionalProcessorSimulation.Step: a watch abort
                // advances the functional tick/attempt count but does not finalize
                // registers or complete opcode accounting. DebugFire already set
                // the continuation. Return so due events run before that command.
                tick++;
                completed++;
                return false;
            }
        }

        // Both specializations share dispatch/finalization. The uncounted struct
        // inlines to no operations and never accesses cycle tables or a timer.
        // Keep tiered compilation/PGO enabled: state and accounting are role-based
        // interfaces, whose hot implementations can then be devirtualized.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private bool ExecuteUnobservedBlock<TAccounting>(int count, ref long completed,
            ref ulong tick, ref TAccounting accounting) where TAccounting : struct, IBlockAccounting
        {
            EnsureNoPreparedInstruction();
            IGuestJitHook? guestJit = _processor.GuestJitHook;
            if (guestJit is null)
                return ExecuteUnobservedBlockInterpreter(count, ref completed, ref tick, ref accounting);

            var state = _state;
            var cache = _decodeCache;
            int executedCount = 0;
            while (executedCount < count)
            {
                int jitExecuted = _processor.TryExecuteGuestJit(
                    guestJit, count - executedCount, ref completed, ref tick,
                    out bool jitStopped, out bool jitStopRequested);
                if (jitExecuted > 0)
                {
                    executedCount += jitExecuted;
                    if (jitStopped) return true;
                    if (jitStopRequested) return false;
                    continue;
                }
                if (jitStopped) return true;
                if (jitStopRequested) return false;

                // Supervisor fallback (privileged/extracode/interrupt/pending IRQ/fault)
                // returns to the functional Step path so semantic boundaries, idle-skip,
                // timers and external interrupts remain identical to the reference loop.
                if (_processor.Supervisor is not null)
                    return false;

                state.StackCorrection = 0;
                state.K = ArchitectureConstants.NormalizeAddress(state.K);
                ulong rawWord = _memory.MemFetch(state.K, state.IsRightHalf);
                if (!_memory.IsPlainCoreMemory)
                    _memory.PrefetchInstruction(ArchitectureConstants.NormalizeAddress(
                        state.K + (state.IsRightHalf ? 2u : 1u)));
                uint raw = (state.IsRightHalf ? (uint)rawWord : (uint)(rawWord >> 24)) & 0xFF_FFFFu;
                DecodedInstruction instruction;
                if (cache is not null)
                {
                    ref CachedInstruction entry = ref cache[(state.K << 1) | (state.IsRightHalf ? 1u : 0u)];
                    uint tag = raw + 1;
                    if (entry.Tag != tag)
                    {
                        entry.Instruction = InstructionCodec.DecodeHalf(raw);
                        entry.Tag = tag;
                    }
                    instruction = entry.Instruction;
                }
                else
                    instruction = InstructionCodec.DecodeHalf(raw);

                // No instruction has started yet. Execute the callback-capable
                // command using the ordinary path, including its fetch.
                if (ExtracodeInstructionExecutor.CanExecute(instruction.Opcode))
                    return false;

                state.RawInstruction = raw;
                var frame = new ExecutionFrame
                {
                    Instruction = instruction,
                    Address = instruction.Address,
                    EffectiveAddress = state.EffectiveAddress,
                    A = state.A.Value,
                    Y = state.Y.Value,
                };
                accounting.Begin(instruction.Opcode);
                AdvanceInstructionHalf();
                frame.Address = ModifiedInstructionAddress(frame.Address);
                InstructionOutcome outcome = Dispatch(ref frame);
                FinalizeInstruction(ref frame, updateRegistersAndModification: true, observe: false);
                accounting.Complete();
                tick++;
                completed++;
                executedCount++;
                if (outcome == InstructionOutcome.Stop) return true;
                if (_processor.UnobservedBlockStop?.Invoke(tick) == true) return false;
                if (accounting.AtCycleLimit) return false;
            }
            return false;
        }

        // Default reference fast path: identical to the original loop, with no
        // per-instruction JIT hook check when no opt-in hook is attached.
        private bool ExecuteUnobservedBlockInterpreter<TAccounting>(int count, ref long completed,
            ref ulong tick, ref TAccounting accounting) where TAccounting : struct, IBlockAccounting
        {
            var state = _state;
            var cache = _decodeCache;
            for (int i = 0; i < count; i++)
            {
                state.StackCorrection = 0;
                state.K = ArchitectureConstants.NormalizeAddress(state.K);
                ulong rawWord = _memory.MemFetch(state.K, state.IsRightHalf);
                uint raw = (state.IsRightHalf ? (uint)rawWord : (uint)(rawWord >> 24)) & 0xFF_FFFFu;
                DecodedInstruction instruction;
                if (cache is not null)
                {
                    ref CachedInstruction entry = ref cache[(state.K << 1) | (state.IsRightHalf ? 1u : 0u)];
                    uint tag = raw + 1;
                    if (entry.Tag != tag)
                    {
                        entry.Instruction = InstructionCodec.DecodeHalf(raw);
                        entry.Tag = tag;
                    }
                    instruction = entry.Instruction;
                }
                else
                    instruction = InstructionCodec.DecodeHalf(raw);

                if (ExtracodeInstructionExecutor.CanExecute(instruction.Opcode))
                    return false;

                state.RawInstruction = raw;
                var frame = new ExecutionFrame
                {
                    Instruction = instruction,
                    Address = instruction.Address,
                    EffectiveAddress = state.EffectiveAddress,
                    A = state.A.Value,
                    Y = state.Y.Value,
                };
                accounting.Begin(instruction.Opcode);
                AdvanceInstructionHalf();
                frame.Address = ModifiedInstructionAddress(frame.Address);
                InstructionOutcome outcome = Dispatch(ref frame);
                FinalizeInstruction(ref frame, updateRegistersAndModification: true, observe: false);
                accounting.Complete();
                tick++;
                completed++;
                if (outcome == InstructionOutcome.Stop) return true;
                if (_processor.UnobservedBlockStop?.Invoke(tick) == true) return false;
                if (accounting.AtCycleLimit) return false;
            }
            return false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void AdvanceInstructionHalf()
        {
            if (_state.IsRightHalf)
            {
                _state.K = ArchitectureConstants.NormalizeAddress(_state.K + 1);
                _state.IsRightHalf = false;
            }
            else
            {
                _state.IsRightHalf = true;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void FinalizeInstruction(ref ExecutionFrame frame, bool updateRegistersAndModification,
            bool observe = true)
        {
            if (updateRegistersAndModification)
            {
                if (frame.UpdateModificationRegister)
                {
                    // reference next_mod: a nonzero value installs M[MOD] and MOD_RK;
                    // a zero value clears MOD_RK without touching M[MOD].
                    if (frame.NextC != 0)
                    {
                        _state.C = frame.NextC;
                        _state.CActive = true;
                    }
                    else
                    {
                        _state.CActive = false;
                    }
                }

                if (!frame.RegistersInState)
                {
                    _state.A = Word48.FromInt48(frame.A);
                    _state.Y = Word48.FromInt48(frame.Y);
                }
            }
            if (observe) _processor.CanonPost(_state.K, _state.IsRightHalf);
        }
    }
}
