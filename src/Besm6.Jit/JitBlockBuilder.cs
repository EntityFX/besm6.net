using Besm6.Architecture.Isa;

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
        Opcode.Atx or Opcode.Xta or Opcode.Ntr or
        Opcode.Ati or Opcode.Ita or Opcode.Mtj or Opcode.JPlusM or
        Opcode.Vtm or Opcode.Utm or Opcode.Uj or Opcode.Vjm or
        Opcode.Vzm or Opcode.V1m or Opcode.Vlm or Opcode.Stop;

    public static bool IsTerminator(Opcode opcode) => opcode is
        Opcode.Uj or Opcode.Vjm or Opcode.Vzm or Opcode.V1m or Opcode.Vlm or Opcode.Stop;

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

            ulong word = memory.Read(pc).Value;
            uint rawHalf = rightHalf
                ? (uint)(word & 0xFFFFFFUL)
                : (uint)((word >> 24) & 0xFFFFFFUL);
            var decoded = InstructionCodec.DecodeHalf(rawHalf);
            if (!IsSupported(decoded.Opcode))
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
            rightHalf);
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
