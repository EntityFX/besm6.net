using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Supervisor;
using Besm6.Processor.Memory;
using Besm6.Processor.Supervisor;
using Besm6.Runtime.Devices;
using Besm6.Runtime.Execution;
using System.Buffers.Binary;

namespace Besm6.Tests;
using Processor = global::Besm6.Processor.Cpu.Processor;

/// <summary>
/// Device DMA is an external physical exchange: it must not consume or
/// invalidate the CPU BRZ/BRS, and SIMH media parity tag 0 is a distinct class
/// that the product only accepts with an explicit opt-in.
/// </summary>
[TestClass]
public sealed class DmaBypassMediaTagTests
{
    private static MemoryWord50[] Image(int zones = 2) =>
        Enumerable.Range(0, zones * SupervisorIoController.ZoneWords)
            .Select(i => MemoryWord50.Form(new((ulong)i), (i & 1) != 0, (i & 1) != 0))
            .ToArray();

    [TestMethod]
    public void DiskDmaBypassesSupervisorOperandBuffer()
    {
        var memory = new MappedMemoryBackend();
        var scheduler = new EventScheduler();
        var io = new SupervisorIoController(memory, scheduler, () => { });
        var cpu = new Processor(memory, ProcessorProfile.Supervisor);
        for (uint page = 0; page < 32; page++) memory.Assignment.SetPhysicalPage(page, page);
        memory.AssignmentBlocked = false;
        memory.ProtectionBlocked = false;
        ((SupervisorControl)cpu.Supervisor!).Mode = SupervisorMode.Mathematical;
        var image = Image();
        io.AttachDisk(0, image);
        memory.HostMemory.Write(1024, new(321));   // stale physical
        memory.Write(1024, new(888));              // buffered operand (sheet 1)
        var buffered = memory.GetOperandSnapshot();

        io.WriteDevice(3, new(0x60000 | (1U << 12))); // read page 1
        io.WriteDevice(19, new(0x800));               // unit 0, zone 0, half 0
        scheduler.AdvanceTo(20);

        Assert.AreEqual(image[8], memory.PhysicalMemory.ReadRaw(1024),
            "DMA writes physical MRAM directly");
        Assert.AreEqual(888UL, memory.Read(1024).Value,
            "the buffered operand still wins over the DMA result");
        CollectionAssert.AreEqual(buffered, memory.GetOperandSnapshot());
    }

    [TestMethod]
    public void TagZeroParityClassIsRejectedUnlessExplicitlyAccepted()
    {
        var memory = new MappedMemoryBackend();
        var scheduler = new EventScheduler();
        var io = new SupervisorIoController(memory, scheduler, () => { });
        var bytes = new byte[SupervisorIoController.ZoneWords * 8 * 2];
        for (int i = 0; i < bytes.Length / 8; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * 8, 8), (ulong)i);

        Assert.ThrowsExactly<ArgumentException>(() => io.AttachSimhDiskImage(0, bytes));
        io.AttachSimhDiskImage(0, bytes, readOnly: true, allowZeroParityClass: true);
        var words = io.SnapshotDisk(0);
        Assert.AreEqual(17UL, words[17].Data.Value);
    }

    [TestMethod]
    [Ignore("known gap: SIMH keeps parity class 0 (zero parity) distinct from class 1; " +
            "C# folds an accepted tag-0 slot into the same MemoryWord50 control mapping " +
            "as tag 1")]
    public void TagZeroClassKeepsItsOwnParitySemantics()
    {
        Assert.Fail("tag 0 is not modelled as a distinct parity class");
    }
}
