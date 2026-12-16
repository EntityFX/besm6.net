using Besm6.Architecture.Isa;
using Besm6.Jit.Contracts;

namespace Besm6.Jit;

/// <summary>
/// Builds a straight-line block plan from guest memory. Decoding stops before the
/// first unsupported instruction, at any control-flow instruction (the block still
/// includes that terminator), at address zero or at the configured instruction cap.
/// Supported opcodes are intentionally a narrow, easily verifiable subset.
/// </summary>
public sealed class JitBlockBuilder
{
    public const int DefaultMaxInstructions = 32;

    public JitBlockBuilder(int maxInstructions = DefaultMaxInstructions)
    {
        if (maxInstructions < 1)
            throw new ArgumentOutOfRangeException(nameof(maxInstructions));
        MaxInstructions = maxInstructions;
    }

    public int MaxInstructions { get; }

    public static bool IsSupported(Opcode opcode) => opcode is
        Opcode.Atx or Opcode.Stx or Opcode.Xts or
        Opcode.APlusX or Opcode.AMinusX or Opcode.XMinusA or Opcode.Amx or
        Opcode.Xta or Opcode.Aax or Opcode.Aex or Opcode.Arx or Opcode.Avx or
        Opcode.Aox or Opcode.ADivX or Opcode.AMulX or Opcode.Apx or Opcode.Aux or
        Opcode.Acx or Opcode.Anx or Opcode.EPlusX or Opcode.EMinusX or Opcode.Asx or
        Opcode.Xtr or Opcode.Rte or Opcode.Yta or Opcode.EPlusN or Opcode.EMinusN or
        Opcode.Asn or Opcode.Ntr or
        Opcode.Ati or Opcode.Sti or Opcode.Ita or Opcode.Its or Opcode.Mtj or Opcode.JPlusM or
        Opcode.Utc or Opcode.Wtc or Opcode.Vtm or Opcode.Utm or
        Opcode.Uza or Opcode.U1a or Opcode.Uj or Opcode.Vjm or Opcode.Stop or
        Opcode.Vzm or Opcode.V1m or Opcode.Op36 or Opcode.Vlm;

    public static bool IsTerminator(Opcode opcode) => opcode is
        Opcode.Uza or Opcode.U1a or Opcode.Uj or Opcode.Vjm or Opcode.Stop or
        Opcode.Vzm or Opcode.V1m or Opcode.Op36 or Opcode.Vlm;

    public JitBlockPlan? Build(JitBlockKey key, IJitMemory memory)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (string.IsNullOrEmpty(key.Profile))
            return null;

        uint pc = key.NormalizedAddress;
        bool rightHalf = key.RightHalf;
        if (pc == 0 || pc >= (uint)memory.Size)
            return null;

        var instructions = new List<JitInstruction>();
        uint firstWord = pc;
        uint lastWordExclusive = pc + 1;

        while (instructions.Count < MaxInstructions)
        {
            if (pc == 0 || pc >= (uint)memory.Size)
                break;

            ulong word = memory.ReadInstruction(pc).Value;
            uint rawHalf = rightHalf
                ? (uint)(word & 0xFFFFFFUL)
                : (uint)((word >> 24) & 0xFFFFFFUL);
            var decoded = InstructionCodec.DecodeHalf(rawHalf);
            if (!IsSupported(decoded.Opcode))
                break;
            if (decoded.Opcode == Opcode.Stop && !memory.SupportsNativeStop)
                break;

            instructions.Add(new JitInstruction(
                pc,
                rightHalf,
                decoded.Opcode,
                decoded.Register,
                decoded.Address,
                decoded.Format,
                rawHalf));

            if (pc < firstWord)
                firstWord = pc;
            if (pc + 1 > lastWordExclusive)
                lastWordExclusive = pc + 1;

            AdvanceHalf(ref pc, ref rightHalf);
            if (IsTerminator(decoded.Opcode))
                break;
        }

        if (instructions.Count == 0)
            return null;

        ulong fingerprint = JitCodeFingerprint.Compute(memory, firstWord, lastWordExclusive);
        return new JitBlockPlan(
            new JitBlockKey(key.NormalizedAddress, key.RightHalf, key.Profile),
            instructions.ToArray(),
            firstWord,
            lastWordExclusive,
            fingerprint,
            pc,
            rightHalf,
            memory.RequiresExplicitInstructionFetch,
            memory.RequiresInstructionCompletionNotification);
    }

    private static void AdvanceHalf(ref uint pc, ref bool rightHalf)
    {
        if (rightHalf)
        {
            pc = (pc + 1) & 0x7FFF;
            rightHalf = false;
        }
        else
        {
            rightHalf = true;
        }
    }
}
