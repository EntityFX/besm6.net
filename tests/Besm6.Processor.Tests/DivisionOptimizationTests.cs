using Besm6.Architecture.Machine;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Processor.Arithmetic;
using Besm6.Processor.Cpu;

namespace Besm6.Tests;

[TestClass]
public sealed class DivisionOptimizationTests
{
    private const ulong Low40 = (1UL << 40) - 1;
    private const ulong PreviousY = 0xAB1234567890UL;

    private static ulong Hex(string value) => Convert.ToUInt64(value, 16);

    [TestMethod]
    [DataRow("82FFFFFFFFFF", "828000000000", "82FFFFFFFFFF")] // all-ones
    [DataRow("88F000000000", "88F000000000", "828000000000")] // one
    [DataRow("8EB38F0F8000", "88F000000000", "86BF87880000")] // large positive
    [DataRow("8EB38F0F8000", "810000000000", "8F4C70F08000")] // large / denormal
    [DataRow("000000000000", "828000000000", "000000000000")] // zero dividend
    [DataRow("889000000000", "86C000000000", "82C000000000")] // 9 / 6
    [DataRow("897000000000", "86C000000000", "834000000000")] // -9 / 6
    [DataRow("889000000000", "874000000000", "834000000000")] // 9 / -6
    [DataRow("897000000000", "874000000000", "82C000000000")] // -9 / -6
    [DataRow("828000000000", "848000000000", "808000000000")] // 1 / 2
    [DataRow("78CCCCCCCCCD", "88A000000000", "72A3D70A3D71")] // div10 chain 1
    [DataRow("72A3D70A3D71", "88A000000000", "6C83126E978E")] // div10 chain 2
    [DataRow("6C83126E978E", "88A000000000", "64D1B71758E4")] // div10 chain 3
    [DataRow("3946BDD640FB", "7D168B9D2434", "3CCB263D7E75")] // normalized random
    [DataRow("D91707A0CA6E", "6F6B8B8148F6", "ECC8DEC06BD4")] // normalized random
    [DataRow("70C796DA1DAC", "036CB2B9437A", "F152906AF96B")] // normalized random
    [DataRow("AEB727CD8130", "AD6117BE3111", "856C77D059CC")] // normalized random
    [DataRow("30D8D8F56413", "8775BACFB3D0", "2D37425D4A6B")] // normalized random
    [DataRow("3E8B11CE5DD2", "7494FC377A4C", "4AEEF6457646")] // normalized random
    [DataRow("7747614FF3D7", "E8DE29A3B2E9", "0F2B42C8FC50")] // normalized random
    [DataRow("B544AB9099A4", "25293EABEDCB", "10DF4EB580FA")] // normalized random
    [DataRow("ECBA0E51F30D", "10C466B2BC5B", "5CF283F59E0A")] // normalized random
    [DataRow("2150B7C93ACF", "6CA4757750A9", "3777937FAAE4")] // normalized random
    [DataRow("876D95A76D79", "CCA3FF5E9FF0", "3B1B7217F75C")] // normalized random
    [DataRow("FD0CC17AF08A", "3928A0A04DC4", "4690908D82E3")] // normalized random
    [DataRow("D96162801C45", "EE9DB88139B9", "6D7F4628208E")] // normalized random
    [DataRow("88CB1C8EAEE9", "DF0074273CA3", "2B34871F5BB0")] // normalized random
    [DataRow("874CA013AC6E", "6500EB2263DD", "A2B405455928")] // normalized random
    [DataRow("A49C04FC6D82", "B88E3D4CBF37", "6E8C6688750E")] // normalized random
    [DataRow("7B20C40DB9B4", "40C32A45C2AB", "BD6D973DA1E2")] // normalized random
    [DataRow("D933B09B2A5C", "9EDFA65E688E", "BB16231D6F3C")] // normalized random
    [DataRow("E0BF1EFA2197", "7305568CC69B", "EF3CCF137A28")] // normalized random
    [DataRow("751201D74256", "1F125496F63C", "D8802C90C152")] // normalized random
    [DataRow("78FCAB4220A7", "6D7993829B43", "8F0F67CC67FE")] // normalized random
    [DataRow("7CE8CEB81F9D", "615A6E595ED3", "9F4C04B7B93B")] // normalized random
    [DataRow("D88DBAA4B71A", "331BDC96925E", "2760F64B5978")] // normalized random
    [DataRow("7F2372D8567D", "D976474EBC19", "28CCFBAFA2D0")] // normalized random
    [DataRow("7F198CE21EA3", "1917F8102383", "E6FE415C8AD8")] // normalized random
    public void DivisionMatchesReferenceAuDivideReferenceVectors(string accumulator, string operand,
        string expectedA)
    {
        var previousY = new Word48(PreviousY);
        var result = MultiplicativeOperations.EvaluateDivide(new Word48(Hex(accumulator)),
            previousY, (uint)(RFlags.OvfDisable | RFlags.Log), new Word48(Hex(operand)));

        Assert.AreEqual(new Word48(Hex(expectedA)), result.A);
        Assert.AreEqual(PreviousY & ~Low40, result.Y.Value,
            "normalize_and_round preserves RMR bits 41..48 and rewrites 1..40");
    }

    [TestMethod]
    public void DivisionOverflowUnderflowAndOvfDisableMatchReference()
    {
        // 127/0 exponents -> 127 - 0 + 64 = 191, right-normalized to 192:
        // overflow bit 0x80 is set; ACC keeps exponent 64 (192 & 0x7f).
        var overflowA = new Word48(0xFE8000000000UL);
        var overflowOperand = new Word48(0x008000000000UL);
        var expectedOverflow = new Word48(0x808000000000UL);
        var overflow = MultiplicativeOperations.EvaluateDivide(overflowA, new Word48(PreviousY),
            0, overflowOperand);
        Assert.AreEqual(expectedOverflow, overflow.A);
        Assert.IsTrue(overflow.Overflow);

        var state = new ProcessorState
        {
            A = new Word48(123), Y = new Word48(PreviousY), R = 0
        };
        var normalizer = new NormalizationAndRounding(state);
        Assert.ThrowsExactly<ProcessorException>(() => normalizer.Publish(overflow));
        Assert.AreEqual(expectedOverflow, state.A, "overflow publishes A before faulting");
        Assert.AreEqual(PreviousY & ~Low40, state.Y.Value);

        var suppressed = MultiplicativeOperations.EvaluateDivide(overflowA, new Word48(PreviousY),
            (uint)RFlags.OvfDisable, overflowOperand);
        Assert.AreEqual(expectedOverflow, suppressed.A);
        Assert.IsFalse(suppressed.Overflow, "RAU_OVF_DISABLE suppresses the overflow fault");

        // 0/127 exponents -> 0 - 127 + 64 = -63 wraps with bit 15 set: zero.
        var underflow = MultiplicativeOperations.EvaluateDivide(
            new Word48(0x008000000000UL), new Word48(PreviousY), 0,
            new Word48(0xFE8000000000UL));
        Assert.AreEqual(Word48.Zero, underflow.A);
        Assert.AreEqual(PreviousY & ~Low40, underflow.Y.Value);
        Assert.IsFalse(underflow.Overflow);
    }

    [TestMethod]
    public void DivisionImmediateAndPreparedModesAgreeWithReferenceFlags()
    {
        var random = new Random(6480);
        var state = new ProcessorState();
        var normalizer = new NormalizationAndRounding(state);
        var operations = new MultiplicativeOperations(state, normalizer);
        Word48 Normalized()
        {
            ulong mantissa = random.Next(2) == 0
                ? (1UL << 39) | ((ulong)random.NextInt64(1L << 39))
                : (1UL << 40) | ((ulong)random.NextInt64(1L << 39));
            return new(((ulong)random.Next(128) << 41) | mantissa);
        }
        for (uint flags = 0; flags < 8; flags++)
        for (int i = 0; i < 1000; i++)
        {
            uint mode = (flags & 3) | ((flags & 4) << 3) | ((uint)RFlags.OvfDisable);
            var a = Normalized();
            var operand = Normalized();
            var y = new Word48((ulong)random.NextInt64(1L << 48));
            var evaluated = MultiplicativeOperations.EvaluateDivide(a, y, mode, operand);

            state.A = a; state.Y = y; state.R = mode;
            string? actualException = null;
            try { operations.Divide(operand); }
            catch (ProcessorException ex) { actualException = ex.Message; }

            string? expectedException = evaluated.Overflow ? "Arithmetic overflow" : null;
            Assert.AreEqual(expectedException, actualException);
            Assert.AreEqual(evaluated.A, state.A);
            Assert.AreEqual(evaluated.Y, state.Y);
            Assert.AreEqual(mode, state.R);
        }
    }
}
