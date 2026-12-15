using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Processor.Arithmetic;
using Besm6.Processor.Cpu;

namespace Besm6.Tests;

[TestClass]
[TestCategory("HardwareTiming")]
public sealed class ArithmeticResultPublicationTests
{
    private const long Half = 1L << 39;
    private const ulong Exponent64 = 64UL << 41;
    private const ulong Low40 = (1UL << 40) - 1;
    private const ulong UpperY = ~Low40 & 0xFFFFFFFFFFFFUL;

    [TestMethod]
    public void OutputOverlayDoesNotChangeStoredMantissa()
    {
        var result = NormalizationAndRounding.Evaluate(new(64, Half), 5, true, 0, Word48.Zero);
        Assert.AreEqual(Exponent64 | (ulong)Half, result.UnroundedA.Value);
        Assert.AreEqual(Exponent64 | (ulong)Half | 1UL, result.A.Value);
        Assert.AreEqual(5UL, result.Y.Value);
        Assert.IsTrue(result.RoundOnOutput);
        Assert.IsFalse(result.Overflow);
    }

    [TestMethod]
    public void RoundingDisabledKeepsUnroundedOutput()
    {
        var result = NormalizationAndRounding.Evaluate(new(64, Half), 5, true,
            (uint)RFlags.RoundDisable, Word48.Zero);
        Assert.AreEqual(Exponent64 | (ulong)Half, result.A.Value);
        Assert.AreEqual(result.UnroundedA, result.A);
        Assert.IsFalse(result.RoundOnOutput);
    }

    [TestMethod]
    public void NormalizationTransfersLowBitAndCancelsOverlay()
    {
        // One left shift transfers Y's top bit into A and decrements the exponent.
        var result = NormalizationAndRounding.Evaluate(new(64, Half >> 1), (ulong)Half,
            true, 0, Word48.Zero);
        Assert.AreEqual((63UL << 41) | (ulong)Half | 1UL, result.A.Value);
        Assert.AreEqual(result.UnroundedA, result.A);
        Assert.AreEqual(0UL, result.Y.Value);
        Assert.IsFalse(result.RoundOnOutput);
    }

    [TestMethod]
    public void NonZeroResultPreservesUpperYBits()
    {
        var previousY = new Word48(0xAB1234567890);
        var result = NormalizationAndRounding.Evaluate(new(64, Half), 5, true, 0, previousY);
        Assert.AreEqual(0xAB0000000005UL, result.Y.Value);
    }

    [TestMethod]
    public void AddPreservesUpperYBits()
    {
        var previousY = new Word48(0xC31234567890);
        var one = new Word48(Exponent64 | (ulong)Half);
        var result = AdditiveOperations.EvaluateAdd(one, previousY, 0, one, false, false);
        Assert.AreEqual(previousY.Value & UpperY, result.Y.Value & UpperY);
    }

    [TestMethod]
    public void MultiplyPreservesUpperYBits()
    {
        var previousY = new Word48(0xD41234567890);
        var one = new Word48(Exponent64 | (ulong)Half);
        var result = MultiplicativeOperations.EvaluateMultiply(one, previousY, 0, one);
        Assert.AreEqual(previousY.Value & UpperY, result.Y.Value & UpperY);
    }

    [TestMethod]
    public void DividePreservesUpperYBits()
    {
        var previousY = new Word48(0xE51234567890);
        var one = new Word48(Exponent64 | (ulong)Half);
        var result = MultiplicativeOperations.EvaluateDivide(one, previousY, 0, one);
        Assert.AreEqual(previousY.Value & UpperY, result.Y.Value & UpperY);
    }

    [TestMethod]
    public void SubtractPreservesUpperYBits()
    {
        var previousY = new Word48(0xB41234567890);
        var one = new Word48(Exponent64 | (ulong)Half);
        var result = AdditiveOperations.EvaluateAdd(one, previousY, 0, one, false, true);
        Assert.AreEqual(previousY.Value & UpperY, result.Y.Value & UpperY);
    }

    [TestMethod]
    public void RoundPreservesUpperYBits()
    {
        // Rounding is published through NormalizationAndRounding with the previous
        // RMR as the source of bits 41..48 (reference normalize_and_round).
        var previousY = new Word48(0xC61234567890);
        var result = NormalizationAndRounding.Evaluate(new(64, Half), 0, false, 0, previousY);
        Assert.AreEqual(0xC60000000000UL, result.Y.Value);
    }

    /// <summary>
    /// Add-exponent and change-sign are documented as clearing the low register:
    /// the published RMR becomes zero, including bits 41..48.
    /// </summary>
    [TestMethod]
    public void AddExponentClearsUpperYBits()
    {
        var result = AdditiveOperations.EvaluateAddExponent(
            new Word48(Exponent64 | (ulong)Half), 0, 1);
        Assert.AreEqual(Word48.Zero, result.Y);
    }

    [TestMethod]
    public void ChangeSignClearsUpperYBits()
    {
        var result = AdditiveOperations.EvaluateChangeSign(
            new Word48(Exponent64 | (ulong)Half), 0, true);
        Assert.AreEqual(Word48.Zero, result.Y);
    }

    /// <summary>
    /// Logical AND/OR/pack/unpack clear the whole RMR; XOR (aex) replaces it with
    /// the old accumulator, so its bits 41..48 come from ACC.
    /// </summary>
    [TestMethod]
    [DataRow((int)LogicalArithmeticOperation.And)]
    [DataRow((int)LogicalArithmeticOperation.Or)]
    [DataRow((int)LogicalArithmeticOperation.Pack)]
    [DataRow((int)LogicalArithmeticOperation.Unpack)]
    public void LogicalOperationsClearRmr(int operation)
    {
        var accumulator = new Word48(0xAB1234567890);
        var result = LogicalArithmeticOperations.Evaluate(accumulator, new Word48(0x1234),
            (LogicalArithmeticOperation)operation);
        Assert.AreEqual(Word48.Zero, result.Y);
    }

    [TestMethod]
    public void XorPublishesOldAccumulatorInRmr()
    {
        var accumulator = new Word48(0xAB1234567890);
        var result = LogicalArithmeticOperations.Evaluate(accumulator, new Word48(0x1234),
            LogicalArithmeticOperation.Xor);
        Assert.AreEqual(accumulator, result.Y);
    }

    [TestMethod]
    public void ZeroAndUnderflowPreserveLegacyUpperYBits()
    {
        var previousY = new Word48(0xAB1234567890);
        foreach (var input in new[] { new MantissaExponent(64, 0), new MantissaExponent(uint.MaxValue, Half) })
        {
            var result = NormalizationAndRounding.Evaluate(input, 0, true, 0, previousY);
            Assert.AreEqual(Word48.Zero, result.A);
            Assert.AreEqual(0xAB0000000000UL, result.Y.Value);
            Assert.IsFalse(result.RoundOnOutput);
            Assert.IsFalse(result.Overflow);
        }
    }

    [TestMethod]
    public void EvaluationDefersOverflowAndPublicationWritesRegistersBeforeFault()
    {
        var result = NormalizationAndRounding.Evaluate(new(128, Half), 7, true, 0, Word48.Zero);
        Assert.AreEqual((ulong)Half | 1UL, result.A.Value);
        Assert.AreEqual(7UL, result.Y.Value);
        Assert.IsTrue(result.Overflow);
        var state = new ProcessorState { A = new Word48(123), Y = new Word48(456), R = 0 };
        var normalizer = new NormalizationAndRounding(state);
        Assert.ThrowsExactly<ProcessorException>(() => normalizer.NormalizeAndRound(new(128, Half), 7, true));
        Assert.AreEqual(result.A, state.A);
        Assert.AreEqual(result.Y, state.Y);
    }

    [TestMethod]
    public void OverflowDisabledKeepsWrappedExponentWithoutFault()
    {
        var result = NormalizationAndRounding.Evaluate(new(128, Half), 7, false,
            (uint)RFlags.OvfDisable, Word48.Zero);
        Assert.AreEqual((ulong)Half, result.A.Value);
        Assert.IsFalse(result.Overflow);
    }
}
