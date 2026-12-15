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
/// invalidate the CPU BRZ/BRS, and reference media parity tag 0 is a distinct class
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

        Assert.ThrowsExactly<ArgumentException>(() => io.AttachDiskImage(0, bytes));
        io.AttachDiskImage(0, bytes, readOnly: true, allowZeroParityClass: true);
        var words = io.SnapshotDisk(0);
        Assert.AreEqual(17UL, words[17].Data.Value);
    }

    [TestMethod]
    public void TagZeroClassKeepsItsOwnParitySemantics()
    {
        var memory = new MappedMemoryBackend();
        var scheduler = new EventScheduler();
        var io = new SupervisorIoController(memory, scheduler, () => { });
        var zeroBytes = new byte[SupervisorIoController.ZoneWords * 8 * 2];
        var oneBytes = new byte[zeroBytes.Length];
        for (int i = 0; i < zeroBytes.Length / 8; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(zeroBytes.AsSpan(i * 8, 8), (ulong)(uint)i);          // tag 0
            BinaryPrimitives.WriteUInt64LittleEndian(oneBytes.AsSpan(i * 8, 8), (ulong)(uint)i | (1UL << 48)); // tag 1
        }
        io.AttachDiskImage(0, zeroBytes, readOnly: true, allowZeroParityClass: true);
        io.AttachDiskImage(1, oneBytes, readOnly: true);
        var zero = io.SnapshotDisk(0)[17];
        var one = io.SnapshotDisk(1)[17];
        // Class 0 and class 1 stay distinct for the same 48-bit payload.
        Assert.AreNotEqual(one.RawValue, zero.RawValue);
        // reference tag 0 is not IS_INSN (fails instruction control on both halves);
        // reference runs with NOCHECK by default, so its payload stays readable as an
        // operand instead of being folded into the tag-1 command class.
        Assert.IsTrue(zero.HasValidOperandControl);
        Assert.IsFalse(zero.HasValidInstructionControl(false));
        Assert.IsFalse(zero.HasValidInstructionControl(true));
        // reference tag 1: command class, both halves instruction-valid and operand-valid.
        Assert.IsTrue(one.HasValidOperandControl);
        Assert.IsTrue(one.HasValidInstructionControl(false));
        Assert.IsTrue(one.HasValidInstructionControl(true));
    }
}
