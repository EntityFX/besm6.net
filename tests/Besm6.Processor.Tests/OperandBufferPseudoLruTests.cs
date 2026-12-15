using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Memory;
using Besm6.Processor.Supervisor;

namespace Besm6.Tests;
using Processor = global::Besm6.Processor.Cpu.Processor;

/// <summary>
/// Supervisor operand buffering (reference BRZ/BAZ write cache): hit/miss reads,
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

    private static ulong Instruction(Opcode opcode, uint address, byte register = 0) =>
        (ulong)(((uint)register << 20) | ((uint)opcode << 12) | (address & 0xFFF)) << 24;

    [TestMethod]
    public void InstructionBufferReusesFourBrsSlotsInLruOrder()
    {
        var memory = new MappedMemoryBackend();
        for (uint address = 100; address <= 104; address++)
            memory.PhysicalMemory.WriteRaw(address,
                MemoryWord50.Form(new(Instruction(Opcode.Vtm, address, 1)), false, false));
        for (uint address = 100; address <= 103; address++)
            memory.FetchInstruction(address, false);
        CollectionAssert.AreEqual(new uint[] { 103, 102, 101, 100 },
            memory.GetInstructionSnapshot().Select(entry => entry.Request.Address).ToArray());
        memory.FetchInstruction(100, false); // hit promotes the oldest entry
        memory.FetchInstruction(104, false); // miss evicts 101, not 100
        CollectionAssert.AreEqual(new uint[] { 104, 100, 103, 102 },
            memory.GetInstructionSnapshot().Select(entry => entry.Request.Address).ToArray());
    }

    [TestMethod]
    public void InstructionBufferHitReturnsCachedWordUntilInvalidated()
    {
        var memory = new MappedMemoryBackend();
        ulong first = Instruction(Opcode.Vtm, 11, 1);
        ulong second = Instruction(Opcode.Vtm, 22, 1);
        memory.PhysicalMemory.WriteRaw(200, MemoryWord50.Form(new(first), false, false));
        Assert.AreEqual(first, memory.FetchInstruction(200, false).Value);
        memory.PhysicalMemory.WriteRaw(200, MemoryWord50.Form(new(second), false, false));
        Assert.AreEqual(first, memory.FetchInstruction(200, false).Value,
            "BRS hit serves the cached instruction");
        memory.ClearInstructionBuffer();
        Assert.AreEqual(second, memory.FetchInstruction(200, false).Value);
    }
}
