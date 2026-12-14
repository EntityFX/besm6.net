using Besm6.Architecture.Memory;
using Besm6.Processor.Cpu;
using Besm6.Architecture.Numerics;

namespace Besm6.Tests;
using Processor = global::Besm6.Processor.Cpu.Processor;

/// <summary>
/// Focused division edge vectors: large magnitudes, all sign combinations,
/// zero dividend and rounding-disabled mode. Values are the printed book
/// results; RMR bits 41..48 are preserved from the initial RMR as SIMH
/// normalize_and_round does, so the low 40 bits are the book Y.
/// </summary>
[TestClass]
[TestCategory("BookConformance")]
public sealed class DivisionEdgeVectorTests
{
    private sealed class LinearMemory : IOperandMemory
    {
        private readonly Word48[] _words = new Word48[32768];
        public Word48 Read(uint address) => _words[address & 0x7FFF];
        public void Write(uint address, Word48 word) => _words[address & 0x7FFF] = word;
        public int Size => _words.Length;
    }

    private const ulong InitialY = 0xAB1234567890UL;
    private const ulong PreservedUpper = InitialY & ~((1UL << 40) - 1);

    private static ulong Hex(string value) => Convert.ToUInt64(value, 16);

    [TestMethod]
    [DataRow("889000000000", "86C000000000", "82C000000000", 36u, 40u)] // 9 / 6
    [DataRow("897000000000", "86C000000000", "834000000000", 36u, 40u)] // -9 / 6
    [DataRow("889000000000", "874000000000", "834000000000", 36u, 40u)] // 9 / -6
    [DataRow("897000000000", "874000000000", "82C000000000", 36u, 40u)] // -9 / -6
    [DataRow("828000000000", "848000000000", "808000000000", 36u, 40u)] // 1 / 2
    [DataRow("000000000000", "86C000000000", "000000000000", 36u, 40u)] // 0 / 6
    [DataRow("889000000000", "86C000000000", "82C000000000", 38u, 42u)] // round-disabled input
    public void DivisionMatchesPrintedBookResult(string accumulator, string operand,
        string expectedA, uint initialR, uint expectedR)
    {
        var memory = new LinearMemory();
        // Left half: ADivX 2000 (oct), right half STOP; the same encoded program
        // word as the book vector.
        memory.Write(8, new(0x00E4000D8000UL));
        memory.Write(1024, new(Hex(operand)));
        var cpu = new Processor(memory);
        cpu.StartAt(8);
        cpu.SetA(Hex(accumulator));
        cpu.SetY(InitialY);
        cpu.SetR(initialR);

        cpu.Step();

        Assert.AreEqual(Hex(expectedA), cpu.A.Value);
        Assert.AreEqual(expectedR, cpu.R);
        Assert.AreEqual(PreservedUpper, cpu.Y.Value & ~((1UL << 40) - 1),
            "RMR bits 41..48 come from the initial Y");
    }

    [TestMethod]
    public void DivisionByZeroRaisesProcessorException()
    {
        var memory = new LinearMemory();
        memory.Write(8, new(0x00E4000D8000UL));
        memory.Write(1024, new(0UL));
        var cpu = new Processor(memory);
        cpu.StartAt(8);
        cpu.SetA(0x889000000000UL);
        cpu.SetY(InitialY);
        cpu.SetR(36);

        var error = Assert.ThrowsExactly<ProcessorException>(() => cpu.Step());
        Assert.AreEqual("Division by zero", error.Message);
        // SIMH suppresses the exception while AVOST (RUU bit 5) is disabled;
        // the C# processor mode flag has no AVOST counterpart yet.
    }

    [TestMethod]
    [Ignore("known gap: SIMH suppresses division-by-zero/overflow entry when " +
            "RUU_AVOST_DISABLE (0o40) is set (besm6_cpu.c STOP_DIVZERO/STOP_OVFL); " +
            "C# raises ProcessorException and the supervisor path latches a cause")]
    public void AvostDisabledSuppressesDivisionByZero()
    {
        var memory = new LinearMemory();
        memory.Write(8, new(0x00E4000D8000UL));
        memory.Write(1024, new(0UL));
        var cpu = new Processor(memory);
        cpu.StartAt(8);
        cpu.SetA(0x889000000000UL);
        cpu.SetR(6);
        cpu.Step();
    }
}
