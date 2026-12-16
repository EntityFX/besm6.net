using Besm6.Architecture.Debug;
using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.State;
using Besm6.Runtime.Profiling;
using Besm6.Runtime.Timing.Specifications;

namespace Besm6.Runtime.Timing;

/// <summary>
/// Statistical hosted CPU time, independent of functional execution and host time.
/// UU/AU component durations come from BookTimingSpecification. Buffer replacement,
/// overlap and hosted service costs are explicit estimates, not reconstructed microcode.
/// The supervisor hardware execution owner remains separate.
/// </summary>
internal sealed class HostedOriginalTiming : IDisposable
{
    private readonly IReadOnlyRegisters _registers;
    private readonly IProcessorDebug _diagnostics;
    private readonly HostedTimingCalendar _calendar;
    private readonly HostedTimingParameters _parameters;
    private DecodedInstruction _instruction;
    private uint _address, _stack, _register, _mode;
    private ulong _accumulator;
    private bool _branchTaken;
    private bool _attached;

    internal HostedOriginalTiming(IReadOnlyRegisters registers, IProcessorDebug diagnostics,
        HostedTimingParameters? parameters = null)
    {
        _registers = registers;
        _diagnostics = diagnostics;
        _parameters = parameters ?? HostedTimingParameters.Default;
        _calendar = new(_parameters);
        diagnostics.TraceInstruction += Begin;
        diagnostics.InstructionExecuted += Complete;
        _attached = true;
    }

    internal ulong Nanoseconds => (ulong)Math.Round(_calendar.Nanoseconds * _parameters.ModelTimeFactor);
    internal double Seconds => Nanoseconds / 1_000_000_000.0;

    private void Begin(uint address, bool right, uint raw, uint opcode)
    {
        _instruction = InstructionCodec.DecodeHalf(raw);
        _address = (_instruction.Address + (_registers.CActive ? _registers.C : 0)) & 0x7fff;
        _register = _registers.M[_instruction.Register];
        _stack = _registers.M[15];
        _accumulator = _registers.A.Value;
        _mode = _registers.R;
        _branchTaken = Taken(_instruction.Opcode);
        _calendar.Fetch(address);
    }

    private bool Taken(Opcode opcode)
    {
        bool zero = (_mode & (uint)RFlags.Add) != 0 ? (_accumulator & (1UL << 40)) == 0 :
            (_mode & (uint)RFlags.Mult) != 0 ? (_accumulator & (1UL << 47)) != 0 :
            (_mode & (uint)RFlags.Mode) == (uint)RFlags.Log && _accumulator == 0;
        return opcode switch
        {
            Opcode.Uza => zero,
            Opcode.U1a => !zero,
            Opcode.Vzm or Opcode.Op36 => _register == 0,
            Opcode.V1m or Opcode.Vlm => _register != 0,
            _ => false,
        };
    }

    private void Complete(Opcode opcode)
    {
        uint effective = (_address + _register) & 0x7fff;
        bool stackRead = _address == 0 && _instruction.Register == 15;
        uint readAddress = stackRead ? (_stack - 1) & 0x7fff : effective;
        ulong operandReady = _calendar.ControlNanoseconds;
        // Arithmetic consumers wait for the previous AU result. Independent UU
        // instructions can run while AU is busy. No architectural state is delayed.
        if (opcode is Opcode.Atx or Opcode.Stx or Opcode.Xts or Opcode.Ati or
            Opcode.Sti or Opcode.Its or Opcode.Uza or Opcode.U1a or Opcode.Stop ||
            Besm6Timing.IsExtracode(opcode))
            _calendar.WaitForArithmetic();

        switch (opcode)
        {
            case Opcode.Atx:
                operandReady = _calendar.Store(effective); break;
            case Opcode.Stx:
                _calendar.Store(effective);
                operandReady = _calendar.Read(stackRead ? _stack : (_stack - 1) & 0x7fff);
                break;
            case Opcode.Xts:
                _calendar.Store(_stack);
                operandReady = _calendar.Read(stackRead ? (_stack + 1) & 0x7fff : effective);
                break;
            case Opcode.Its:
                operandReady = _calendar.Store(_stack); break;
            case Opcode.Sti:
                operandReady = _calendar.Read((effective & 15) == 15 ?
                    (uint)(_accumulator & 0x7fff) : (_stack - 1) & 0x7fff);
                break;
            default:
                if ((uint)opcode is >= 4 and <= 0x17 || opcode == Opcode.Wtc)
                    operandReady = _calendar.Read(readAddress);
                break;
        }

        if (Besm6Timing.IsExtracode(opcode))
        {
            // HostedMathTiming values are complete per-call service estimates
            // (not a reconstruction of guest handler microcode). The explicit
            // flag selects only the calibrated math-function class for MathFactor.
            var estimate = HostedMathTiming.Lookup(opcode, effective);
            ulong duration = estimate.ApplyMathCalibration
                ? (ulong)Math.Round(estimate.Nanoseconds * _parameters.MathFactor)
                : estimate.Nanoseconds;
            _calendar.Service(duration);
            return;
        }
        if (!BookTimingSpecification.TryGet(opcode, out var timing))
        {
            if (ToIxTimingSpecification.TryGet(opcode, out var toIx))
            {
                ulong toIxFirst = ToIxCycles(toIx.ControlCycles);
                ulong toIxSecond = toIx.ControlSecondCycles is { } secondCycles ? ToIxCycles(secondCycles) : toIxFirst;
                ulong toIxControl = _branchTaken ? Math.Max(toIxFirst, toIxSecond) : Math.Min(toIxFirst, toIxSecond);
                ulong toIxArithmetic = toIx.ArithmeticAverageCycles is { } average ? ToIxCycles(average) :
                    toIx.ArithmeticMinimumCycles is { } minimum ? ToIxCycles(minimum) : 0;
                _calendar.Execute((ulong)Math.Round(toIxControl * _parameters.ControlFactor), toIxArithmetic, operandReady);
                return;
            }
            // 046/047 and unknown opcodes have no published TO-IX/book timing.
            // Explicit fallback uses the same 110 ns cycle basis as the rest of this model.
            _calendar.Execute(BookTimingSpecification.Cycles((ulong)Besm6Timing.DefaultCycles).Nanoseconds, 0, operandReady);
            return;
        }
        ulong control = timing.ControlFirst.Nanoseconds;
        if (timing.ControlSecond is { } alternative)
            control = _branchTaken ? Math.Max(control, alternative.Nanoseconds) : Math.Min(control, alternative.Nanoseconds);
        ulong arithmetic = timing.Arithmetic is { } envelope ?
            (envelope.Average ?? envelope.Minimum).Nanoseconds : 0;
        if (_parameters.UseUnnormalizedMinimum && (_mode & (uint)RFlags.NormDisable) != 0 &&
            timing.Arithmetic is { } unnormalized && opcode is
                Opcode.APlusX or Opcode.AMinusX or Opcode.XMinusA or Opcode.Amx or Opcode.AMulX)
            arithmetic = unnormalized.Minimum.Nanoseconds;
        if (opcode is Opcode.Asn or Opcode.Asx)
        {
            // Immediate shifts have a known distance. Memory shifts use the
            // published upper bound; timing never performs extra guest reads.
            arithmetic = opcode == Opcode.Asn ?
                ToIxCycles((ulong)(4 + Math.Abs((int)(effective & 127) - 64))) : ToIxCycles(68);
        }
        _calendar.Execute((ulong)Math.Round(control * _parameters.ControlFactor), arithmetic, operandReady);
        // Modifier writes from AU cannot be consumed early by following UU commands.
        if (opcode is Opcode.Ati or Opcode.Sti or Opcode.Wtc) _calendar.WaitForArithmetic();
    }

    private static ulong ToIxCycles(ulong cycles) => BookTimingSpecification.Cycles(cycles).Nanoseconds;

    public void Dispose()
    {
        if (!_attached) return;
        _diagnostics.TraceInstruction -= Begin;
        _diagnostics.InstructionExecuted -= Complete;
        _attached = false;
    }
}

/// <summary>Separate logical UU/AU clocks and eight-bank memory reservations.
/// The shadow organization follows the documented 16 fast registers: four
/// instruction-word entries (BRS), four operand entries (BRCh) and eight pending
/// stores (BRZ). Replacement is FIFO; these are statistical shadow buffers, never
/// guest storage. A buffer hit takes the published 0.33 us BRZ cycle (TO-IX 4.2).</summary>
internal sealed class HostedTimingCalendar
{
    private const ulong HitNanoseconds = 330;
    private readonly HostedTimingParameters _parameters;
    private readonly uint[] _instructions = Enumerable.Repeat(uint.MaxValue, 4).ToArray();
    private readonly uint[] _operands;
    private readonly ulong[] _banks = new ulong[8];
    private readonly uint[] _storeAddresses = Enumerable.Repeat(uint.MaxValue, 8).ToArray();
    private readonly ulong[] _stores = new ulong[8];
    private int _instructionSlot, _operandSlot, _storeSlot;
    private ulong _control, _arithmetic;
    internal ulong ControlNanoseconds => _control;
    internal ulong Nanoseconds => Math.Max(_control, _arithmetic);

    internal HostedTimingCalendar(HostedTimingParameters? parameters = null)
    {
        _parameters = parameters ?? HostedTimingParameters.Default;
        if (!double.IsFinite(_parameters.ControlFactor) || _parameters.ControlFactor <= 0 ||
            !double.IsFinite(_parameters.MathFactor) || _parameters.MathFactor <= 0 ||
            !double.IsFinite(_parameters.ModelTimeFactor) || _parameters.ModelTimeFactor <= 0 ||
            _parameters.InstructionFetchOverlapNanoseconds > 900 ||
            _parameters.OperandBufferCapacity is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(parameters));
        _operands = Enumerable.Repeat(uint.MaxValue, _parameters.OperandBufferCapacity).ToArray();
    }

    internal void Fetch(uint address)
    {
        ulong ready = BufferedRead(address, _instructions, ref _instructionSlot);
        // The selected portion of the buffer fetch overlaps UU processing.
        _control = ready - Math.Min(ready - _control, _parameters.InstructionFetchOverlapNanoseconds);
    }
    internal ulong Read(uint address) => BufferedRead(address, _operands, ref _operandSlot);

    private ulong BufferedRead(uint address, uint[] buffer, ref int slot)
    {
        if (address == 0 || Array.IndexOf(buffer, address) >= 0)
            return _control + HitNanoseconds;
        // Forward a pending store without a second MRAM transaction.
        for (int index = 0; index < 8; index++)
            if (_storeAddresses[index] == address && _stores[index] > _control)
                return _control + HitNanoseconds;
        ulong ready = Reserve(address, false);
        buffer[slot] = address;
        slot = (slot + 1) % buffer.Length;
        return ready;
    }

    internal ulong Store(uint address)
    {
        if (address == 0) return _control;
        _control = Math.Max(_control, _stores[_storeSlot]);
        ulong ready = Reserve(address, true);
        _stores[_storeSlot] = ready;
        _storeAddresses[_storeSlot] = address;
        _storeSlot = (_storeSlot + 1) & 7;
        Invalidate(_instructions, address);
        if (_parameters.RetainStoredOperands)
        {
            if (Array.IndexOf(_operands, address) < 0)
            {
                _operands[_operandSlot] = address;
                _operandSlot = (_operandSlot + 1) % _operands.Length;
            }
        }
        else Invalidate(_operands, address);
        return _control + HitNanoseconds;
    }

    private static void Invalidate(uint[] buffer, uint address)
    {
        int index = Array.IndexOf(buffer, address);
        if (index >= 0) buffer[index] = uint.MaxValue;
    }

    private ulong Reserve(uint address, bool write)
    {
        int bank = (int)(address & 7);
        ulong start = Math.Max(_control, _banks[bank]);
        _banks[bank] = start + 2000;
        return start + (write ? 2000UL : 900UL);
    }

    internal void WaitForArithmetic() => _control = Math.Max(_control, _arithmetic);

    internal void Execute(ulong controlDuration, ulong arithmeticDuration, ulong operandReady)
    {
        ulong issue = _control;
        _control = _parameters.OperandTransfersOverlapControl && arithmeticDuration != 0 ?
            issue + controlDuration : Math.Max(issue + controlDuration, operandReady);
        if (arithmeticDuration != 0)
            _arithmetic = Math.Max(Math.Max(issue, operandReady), _arithmetic) + arithmeticDuration;
    }

    internal void Service(ulong duration)
    {
        WaitForArithmetic();
        _control += duration;
        _arithmetic = _control;
        // Hosted OS services can replace arbitrary guest code/data, outside the
        // CPU store path. Forget shadow buffers at every service boundary.
        Array.Fill(_instructions, uint.MaxValue);
        Array.Fill(_operands, uint.MaxValue);
    }
}

/// <summary>Explicit statistical overlap parameters, calibrated independently of
/// functional execution. A factor applies to UU throughput, not book AU latency.</summary>
internal sealed record HostedTimingParameters(double ControlFactor = 1,
    ulong InstructionFetchOverlapNanoseconds = 0, double MathFactor = 1,
    bool OperandTransfersOverlapControl = false, bool UseUnnormalizedMinimum = false,
    bool RetainStoredOperands = false, int OperandBufferCapacity = 4, double ModelTimeFactor = 1)
{
    internal static double PositiveFinite(double value, string name) =>
        double.IsFinite(value) && value > 0 ? value :
            throw new ArgumentOutOfRangeException(name, "Timing coefficient must be finite and positive.");
    // Empirical fit to the cited 2017 Whetstone total and combined N5/N8 time,
    // refitted after the documented buffer-hit, 4+4+8 shadow buffer, and 55-90 us
    // math-envelope corrections. Calibration evidence, not physical validation.
    internal static HostedTimingParameters Default { get; } = new(
        InstructionFetchOverlapNanoseconds: 900, MathFactor: 1.736145,
        OperandTransfersOverlapControl: true, UseUnnormalizedMinimum: true,
        RetainStoredOperands: true, ModelTimeFactor: 0.613647);
}

/// <summary>
/// Hosted per-call software-service estimates, in nanoseconds.
/// The book explicitly documents elementary functions at 55–90 µs and [x] at
/// 25 µs. FLOOR uses its documented 25 µs; SQRT/SIN/COS/EXP/ATAN/LOG/ASIN use
/// explicit per-function assumptions inside the published 55–90 µs envelope.
/// Generic hosted OS services use an unassessed 5 µs tariff. See docs/original-timing.md.
/// </summary>
internal static class HostedMathTiming
{
    internal const ulong UnassessedServiceNanoseconds = 5_000;
    internal const ulong DocumentedFloorNanoseconds = 25_000;

    internal readonly record struct Estimate(ulong Nanoseconds, bool ApplyMathCalibration);

    internal static Estimate Lookup(Opcode opcode, uint address)
    {
        int function = (uint)opcode switch
        {
            0x28 when address <= 7 => (int)address,
            0x29 when address <= 1 => address == 0 ? 1 : 2,
            0x2a when address == 0 => 2,
            0x2b when address == 0 => 3,
            0x2c when address == 0 => 4,
            0x2d when address == 0 => 5,
            0x2e when address == 0 => 6,
            0x2f when address == 0 => 7, // *57 0 = FLOOR
            _ => -1,
        };
        return function switch
        {
            // Assumption values within the book's published 55–90 µs envelope;
            // the book gives only the overall range, not per-function values.
            0 => new(55_000, true), // SQRT
            1 or 2 => new(60_000, true), // SIN/COS
            3 => new(75_000, true), // ATAN
            4 => new(85_000, true), // ASIN
            5 => new(80_000, true), // LOG
            6 => new(65_000, true), // EXP
            // Book §6 documents [x] at 25 µs; not part of the Whetstone math fit.
            7 => new(DocumentedFloorNanoseconds, false),
            // Parse/format/CTIME/print/tape/device/all other hosted services:
            // a documented unassessed tariff, not a historical timing.
            _ => new(UnassessedServiceNanoseconds, false),
        };
    }

    internal static ulong Nanoseconds(Opcode opcode, uint address) => Lookup(opcode, address).Nanoseconds;
}
