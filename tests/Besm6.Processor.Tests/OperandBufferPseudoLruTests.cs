using Besm6.Architecture.Machine;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Memory;
using Besm6.Processor.Supervisor;

namespace Besm6.Tests;
using Processor = global::Besm6.Processor.Cpu.Processor;

/// <summary>
/// Supervisor operand buffering (SIMH BRZ/BAZ write cache): hit/miss reads,
/// pseudo-LRU eviction on the ninth distinct sheet and explicit publication.
/// </summary>
[TestClass]
[TestCategory("Supervisor")]
public sealed class OperandBufferPseudoLruTests
{
    private static (Processor Cpu, MappedMemoryBackend Memory) Create()
    {
        var memory = new MappedMemoryBackend();
        var cpu = new Processor(memory, ProcessorProfile.Supervisor);
        for (uint page = 0; page < 32; page++) memory.Assignment.SetPhysicalPage(page, page);
        memory.AssignmentBlocked = false;
        memory.ProtectionBlocked = false;
        ((SupervisorControl)cpu.Supervisor!).Mode = SupervisorMode.Mathematical;
        return (cpu, memory);
    }

    [TestMethod]
    public void WrittenOperandIsReadFromTheBufferBeforePublication()
    {
        var (_, memory) = Create();
        memory.Write(1024, new(111)); // sheet 1
        Assert.AreEqual(111UL, memory.Read(1024).Value);
        // The BRZ/BAZ identity is visible as a hit, not through MRAM yet.
        Assert.AreEqual(1, memory.PendingWriteCount);
    }

    [TestMethod]
    public void UnwrittenOperandMissesToPhysicalMemory()
    {
        var (_, memory) = Create();
        memory.HostMemory.Write(2048, new(4242)); // sheet 2
        Assert.AreEqual(4242UL, memory.Read(2048).Value);
        Assert.AreEqual(0, memory.PendingWriteCount);
    }

    [TestMethod]
    public void NinthDistinctSheetEvictsThePseudoLruOldest()
    {
        var (_, memory) = Create();
        for (uint page = 1; page <= 9; page++)
            memory.Write(page * 1024, new(page));
        int published = 0;
        for (uint page = 1; page <= 9; page++)
            if (memory.PhysicalMemory.ReadRaw(page * 1024).Data.Value != 0) published++;
        Assert.IsTrue(published >= 1,
            "filling past the eight BRZ entries must publish the pseudo-LRU oldest");
        Assert.IsTrue(published <= 8,
            "at most eight operand sheets may stay buffered");
        // Every buffered/hit read still returns the last written value.
        for (uint page = 1; page <= 9; page++)
            Assert.AreEqual((ulong)page, memory.Read(page * 1024).Value);
    }

    [TestMethod]
    public void ExplicitFlushPublishesEveryBufferedSheet()
    {
        var (_, memory) = Create();
        for (uint page = 1; page <= 9; page++)
            memory.Write(page * 1024, new(page));
        memory.FlushOperands();
        for (uint page = 1; page <= 9; page++)
            Assert.AreEqual((ulong)page, memory.PhysicalMemory.ReadRaw(page * 1024).Data.Value);
        Assert.AreEqual(0, memory.PendingWriteCount);
    }
}
