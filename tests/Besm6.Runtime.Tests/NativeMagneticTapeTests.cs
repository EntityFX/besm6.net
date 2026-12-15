using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Runtime;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Storage;
using System.Buffers.Binary;

namespace Besm6.Tests;

[TestClass]
public sealed class NativeMagneticTapeTests
{
    private static (MappedMemoryBackend Memory, EventScheduler Scheduler, SupervisorIoController Io) Create()
    {
        var memory = new MappedMemoryBackend();
        var scheduler = new EventScheduler();
        return (memory, scheduler, new(memory, scheduler, () => { }));
    }

    private static byte[] Zone(params (int Index, ulong Value)[] words)
    {
        var record = new byte[(8 + 1024) * 8];
        foreach (var (index, value) in words)
            BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(index * 8, 8),
                MemoryWord50.Form(new(value), true, true).RawValue);
        return record;
    }

    private static ulong ReadWord(byte[] record, int index) =>
        BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(index * 8, 8)) & MemoryWord50.Mask50;

    [TestMethod]
    public void TapeRecordImageRoundTripsRecordsTapeMarksAndOddPadding()
    {
        var source = TapeRecordImage.FromRecords(new byte[]?[]
        {
            new byte[] { 1, 2, 3 },
            null,
            new byte[] { 4, 5 }
        });
        byte[] bytes = source.ToBytes();
        var parsed = new TapeRecordImage(bytes);
        Assert.AreEqual(TapeRecordStatus.Ok, parsed.ReadForward(out byte[]? first));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, first);
        Assert.AreEqual(TapeRecordStatus.TapeMark, parsed.ReadForward(out byte[]? mark));
        Assert.IsNull(mark);
        Assert.AreEqual(TapeRecordStatus.Ok, parsed.ReadForward(out byte[]? second));
        CollectionAssert.AreEqual(new byte[] { 4, 5 }, second);
        Assert.AreEqual(TapeRecordStatus.Eom, parsed.ReadForward(out _));
        parsed.Rewind();
        Assert.IsTrue(parsed.AtBot);
        Assert.AreEqual(TapeRecordStatus.Bot, parsed.SpaceReverse());
        Assert.AreEqual(TapeRecordStatus.Ok, parsed.SpaceForward());
        Assert.AreEqual(TapeRecordStatus.TapeMark, parsed.SpaceForward());
        Assert.AreEqual(TapeRecordStatus.Ok, parsed.SpaceForward());
        Assert.AreEqual(TapeRecordStatus.Ok, parsed.SpaceReverse());
        Assert.AreEqual(TapeRecordStatus.TapeMark, parsed.SpaceReverse());
        Assert.ThrowsExactly<ArgumentException>(() => new TapeRecordImage(new byte[] { 1, 2, 3 }));
        Assert.ThrowsExactly<ArgumentException>(() =>
            new TapeRecordImage(new byte[] { 4, 0, 0, 0, 1, 2, 3, 4, 5, 0, 0, 0 }));
        Assert.ThrowsExactly<ArgumentException>(() =>
            new TapeRecordImage(new byte[] { 4, 0, 0, 0, 1, 2, 3, 4, 6, 0, 0, 0 }));
    }

    [TestMethod]
    public void MgTransportReadsAndWritesBesmZonesWithReferenceStatusAndInterrupts()
    {
        var (memory, scheduler, io) = Create();
        byte[] zone = Zone((0, 0x123), (8, 0x4567), (9, 0x89AB));
        byte[] tape = TapeRecordImage.FromRecords(new byte[]?[] { zone, null }).ToBytes();
        io.AttachTapeImage(0, tape, readOnly: false);
        Assert.AreEqual(0xFE00UL, io.ReadDevice(2115).Value); // online bit cleared
        Assert.AreNotEqual(0UL, io.ExternalInterrupts & (1UL << 26)); // MG attach raises mask_free
        Assert.AreEqual(0UL, io.ReadDevice(2077).Value);
        Assert.AreEqual(0xFE00UL, io.ReadDevice(2115).Value);

        // 033 005 affects the MG3/MG4 pair (controllers 0/1): read page 01000 into
        // memory page 04000 (page 1024) on unit 0.
        io.WriteDevice(5, new(0x20000UL | (1024UL << 2) | (0UL << 7)));
        Assert.AreEqual(0UL, io.ExternalInterrupts & (1UL << 26)); // mg_io clears mask_free
        io.WriteDevice(64, new(1)); // 0100: unit 0 forward move (read armed)
        Assert.AreEqual(0xFE01UL, io.ReadDevice(2115).Value); // moving bit 0
        scheduler.AdvanceTo(39_999);
        Assert.AreEqual(0UL, memory.PhysicalMemory.ReadRaw(1024).Data.Value);
        scheduler.AdvanceTo(40_000);
        Assert.AreEqual(0x123UL, memory.PhysicalMemory.ReadRaw(0x28).Data.Value);
        Assert.AreEqual(0x4567UL, memory.PhysicalMemory.ReadRaw(1024).Data.Value);
        Assert.AreEqual(0x89ABUL, memory.PhysicalMemory.ReadRaw(1025).Data.Value);
        Assert.AreNotEqual(0UL, io.ExternalInterrupts & (1UL << 26)); // mask_free after I/O
        Assert.AreEqual(0UL, io.ExternalInterrupts & (1UL << 35));
        scheduler.AdvanceTo(42_000);
        Assert.AreEqual(0xFE00UL, io.ReadDevice(2115).Value); // stopped
        Assert.AreNotEqual(0UL, io.ExternalInterrupts & (1UL << 35)); // mask_done
        Assert.AreEqual(0UL, io.ReadDevice(2077).Value);
        io.WriteDevice(64, new(0x800000)); // clear GRP done only
        Assert.AreEqual(0UL, io.ExternalInterrupts & (1UL << 35));

        // Write a fresh zone at the current position (after the read the tape is at the TMK).
        byte[] writtenZone = Zone((0, 0x77), (8, 0xCAFE));
        memory.PhysicalMemory.WriteRaw(0x28, new MemoryWord50(ReadWord(writtenZone, 0)));
        memory.PhysicalMemory.WriteRaw(1024, new MemoryWord50(ReadWord(writtenZone, 8)));
        io.WriteDevice(5, new((1024UL << 2) | (0UL << 7))); // write page 04000 on unit 0
        io.WriteDevice(64, new(1));
        scheduler.AdvanceTo(scheduler.Now + 40_000);
        scheduler.AdvanceTo(scheduler.Now + 2_000);
        var records = io.SnapshotMagneticTapeRecords(0);
        Assert.AreEqual(2, records.Count);
        Assert.IsNotNull(records[1]);
        Assert.AreEqual((8 + 1024) * 8, records[1]!.Length);
        Assert.AreEqual(0x77UL, ReadWord(records[1]!, 0) & Word48.Mask48);
        Assert.AreEqual(0xCAFEUL, ReadWord(records[1]!, 8) & Word48.Mask48);
        Assert.AreEqual(0UL, io.ReadDevice(2077).Value);
    }

    [TestMethod]
    public void MgBackspaceForwardAndReadOnlyErrorsMatchReferenceTransport()
    {
        var (_, scheduler, io) = Create();
        byte[] z0 = Zone((8, 0x10));
        byte[] z1 = Zone((8, 0x20));
        byte[] tape = TapeRecordImage.FromRecords(new byte[]?[] { z0, z1 }).ToBytes();
        io.AttachTapeImage(0, tape, readOnly: true);
        Assert.AreEqual(0xFE00UL | (1UL << 16), io.ReadDevice(2115).Value); // readonly bit 16
        // Unarmed move passes one record forward without transferring memory.
        io.WriteDevice(64, new(1));
        scheduler.AdvanceTo(20_000);
        Assert.AreEqual(2, io.SnapshotMagneticTapeRecords(0).Count);
        Assert.AreEqual(0UL, io.ReadDevice(2077).Value);
        // Backspace from after record 0 returns to BOT; next back move uses gap delay.
        io.WriteDevice(64, new(3)); // MG_MOVE | MG_BACK
        scheduler.AdvanceTo(40_000);
        io.WriteDevice(64, new(3));
        scheduler.AdvanceTo(42_000);
        Assert.AreEqual(0UL, io.ReadDevice(2077).Value);

        // A write on a read-only tape latches the controller failure bit.
        io.WriteDevice(5, new(0x1000UL));
        io.WriteDevice(64, new(1));
        Assert.AreEqual(4UL, io.ReadDevice(2077).Value);
        Assert.AreEqual(0UL, io.ReadDevice(2115).Value & 1UL); // rejected before moving bit
        scheduler.AdvanceTo(100_000);
        io.WriteDevice(5, new(0x80)); // mg_io clears controller fail mask
        Assert.AreEqual(0UL, io.ReadDevice(2077).Value);
    }

    [TestMethod]
    public void Es5017StatusReadCountAndErrorsFollowReference()
    {
        var (memory, scheduler, io) = Create();
        io.ConfigureMgEs(true);
        byte[] zone = Zone((8, 0x1357));
        byte[] tape = TapeRecordImage.FromRecords(new byte[]?[] { zone, null }).ToBytes();
        io.AttachTapeImage(8, tape, readOnly: false); // MG4 controller 1, unit 0
        Assert.AreEqual(0xB0UL, io.ReadDevice(2125).Value); // READY|WRITE|BOT
        Assert.AreEqual(0UL, io.ExternalInterrupts & (1UL << 26)); // ES attach does not raise mask_free

        // Arm a ES read: 033 005 sets pair 0/1 command word; 033 0110 selects unit 0
        // and moves forward (ES_FWD bit 2).
        io.WriteDevice(5, new(0x20000UL | (1024UL << 2)));
        io.WriteDevice(72, new(4));
        Assert.AreEqual(0xB1UL, io.ReadDevice(2125).Value); // MOVING|READY|WRITE|BOT
        scheduler.AdvanceTo(40_000);
        Assert.AreEqual(0x1357UL, memory.PhysicalMemory.ReadRaw(1024).Data.Value);
        Assert.AreEqual(0UL, io.ReadDevice(2058).Value); // 1024 & 01777 (reference es_count mask) == 0
        Assert.AreEqual(0UL, io.ReadDevice(2127).Value); // es_errors
        scheduler.AdvanceTo(42_000);
        Assert.AreEqual(0x90UL, io.ReadDevice(2125).Value); // READY|WRITE, no BOT after record
        Assert.AreNotEqual(0UL, io.ExternalInterrupts & (1UL << 34)); // MG4 mask_done

        // ES WTM at the TMK position writes another TMK and completes.
        io.WriteDevice(72, new(0x40)); // ES_WTM
        scheduler.AdvanceTo(62_000);
        Assert.AreEqual(0UL, io.ReadDevice(2127).Value);

        // Rewind returns BOT and sets ES_ST_REWIND while delayed.
        io.WriteDevice(72, new(0x100)); // ES_REWIND
        Assert.AreNotEqual(0UL, io.ReadDevice(2125).Value & 0x100UL);
        scheduler.AdvanceTo(102_000);
        Assert.AreEqual(0xB0UL, io.ReadDevice(2125).Value);
    }

    [TestMethod]
    public void Es5017PackedSixByteModeReadsAndWrites256Words()
    {
        var (memory, scheduler, io) = Create();
        io.ConfigureMgEs(true);
        io.AttachTapeImage(8, Array.Empty<byte>(), readOnly: false);
        memory.PhysicalMemory.WriteRaw(1024, MemoryWord50.Form(new(0x123456789ABCUL), true, true));
        memory.PhysicalMemory.WriteRaw(1025, MemoryWord50.Form(new(0x0000000000FFUL), true, true));
        // ES_MODE_ES bit 3, page bits 12..16 for memory address 04000 octal.
        io.WriteDevice(5, new(0x1008UL));
        io.WriteDevice(72, new(4));
        scheduler.AdvanceTo(40_000);
        scheduler.AdvanceTo(42_000);
        Assert.AreEqual(256UL, io.ReadDevice(2058).Value);
        var records = io.SnapshotMagneticTapeRecords(8);
        Assert.AreEqual(1, records.Count);
        Assert.AreEqual(256 * 6, records[0]!.Length);
        CollectionAssert.AreEqual(new byte[] { 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC },
            records[0]!.AsSpan(0, 6).ToArray());
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 0, 0, 0xFF },
            records[0]!.AsSpan(6, 6).ToArray());

        io.WriteDevice(72, new(0x100)); // rewind
        scheduler.AdvanceTo(82_000);
        memory.PhysicalMemory.WriteRaw(1024, MemoryWord50.Form(new(0), true, true));
        memory.PhysicalMemory.WriteRaw(1025, MemoryWord50.Form(new(0), true, true));
        io.WriteDevice(5, new(0x21008UL)); // read + ES_MODE_ES
        io.WriteDevice(72, new(4));
        scheduler.AdvanceTo(122_000);
        Assert.AreEqual(0x123456789ABCUL, memory.PhysicalMemory.ReadRaw(1024).Data.Value);
        Assert.AreEqual(0xFFUL, memory.PhysicalMemory.ReadRaw(1025).Data.Value);
        Assert.AreEqual(256UL, io.ReadDevice(2058).Value);
        Assert.AreEqual(0UL, io.ReadDevice(2127).Value);
    }

    [TestMethod]
    public void Mg6FormatMode3WritesPendingZoneOrZeroSynchrotrack()
    {
        var (memory, scheduler, io) = Create();
        io.AttachTapeImage(24, Array.Empty<byte>(), readOnly: false); // controller 3 (MG6), unit 0
        memory.PhysicalMemory.WriteRaw(0x30, MemoryWord50.Form(new(0x11), true, true)); // sysdata 060
        memory.PhysicalMemory.WriteRaw(1024, MemoryWord50.Form(new(0x333), true, true));
        io.WriteDevice(6, new(1024UL << 2)); // 033 6: write page 04000 on pair 2/3
        io.WriteDevice(97, new(2)); // 0141: erasing format
        io.WriteDevice(88, new(1)); // 0130 (0100+24): MG6 unit 0 move -> format2 runoff pending
        Assert.AreNotEqual(0UL, io.ReadDevice(2118).Value & 1UL); // controller 3 moving bit 0
        io.WriteDevice(97, new(3)); // write pending zone + synchrotrack, self-sustaining
        var records = io.SnapshotMagneticTapeRecords(24);
        Assert.AreEqual(1, records.Count);
        Assert.AreEqual((8 + 1024) * 8, records[0]!.Length);
        Assert.AreEqual(0x11UL, ReadWord(records[0]!, 0) & Word48.Mask48);
        Assert.AreEqual(0x333UL, ReadWord(records[0]!, 8) & Word48.Mask48);
        Assert.AreNotEqual(0UL, io.ExternalInterrupts & (1UL << 25)); // MG6 CHAN6_FREE
        Assert.AreEqual(0UL, io.ExternalInterrupts & (1UL << 32)); // self-sustaining: no DONE yet
        scheduler.AdvanceTo(100_000);
        Assert.AreNotEqual(0UL, io.ReadDevice(2118).Value & 1UL); // still moving (no runoff event)

        // Without an armed write, mode 3 writes a zero synchrotrack zone.
        io.WriteDevice(6, new(0x20000UL | (1024UL << 2))); // read flag: not a pending write
        io.WriteDevice(97, new(2));
        io.WriteDevice(97, new(3));
        var all = io.SnapshotMagneticTapeRecords(24);
        Assert.AreEqual(2, all.Count);
        Assert.AreEqual(0UL, ReadWord(all[1]!, 8) & Word48.Mask48);
        io.WriteDevice(97, Word48.Zero);
        Assert.AreEqual(0UL, io.ReadDevice(2077).Value); // mg_io/format path latched no failure
    }

    [TestMethod]
    public void MachineConfigurationAttachesTapeMediaAndReportsResolution()
    {
        string directory = Path.Combine(Path.GetTempPath(), "besm6-mg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            byte[] tape = TapeRecordImage.FromRecords(new byte[]?[] { Zone((8, 0x10)), null }).ToBytes();
            string tapePath = Path.Combine(directory, "tape.tap");
            File.WriteAllBytes(tapePath, tape);
            var job = new MachineJobConfiguration
            {
                ExecutionModel = "functional",
                Devices = new()
                {
                    Media = new()
                    {
                        new()
                        {
                            Role = "mg3-unit0",
                            Kind = "tape",
                            Unit = 0,
                            File = "tape.tap",
                            Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(tape)),
                            ReadOnly = false
                        }
                    }
                }
            };
            string configPath = Path.Combine(directory, "job.json");
            File.WriteAllText(configPath, System.Text.Json.JsonSerializer.Serialize(job));
            var loaded = MachineJobConfiguration.Load(configPath);
            var machine = loaded.CreateMachine();
            var io = machine.SupervisorIo!;
            var records = io.SnapshotMagneticTapeRecords(0);
            Assert.AreEqual(2, records.Count);
            Assert.IsNotNull(records[0]);
            Assert.IsNull(records[1]);
            Assert.AreEqual(0xFE00UL, io.ReadDevice(2115).Value); // online, r/w bit 16 clear
            var attached = loaded.Devices!.AttachMedia(io, directory);
            Assert.IsTrue(attached.Single().Attached);
            Assert.AreEqual("tape", attached.Single().Kind);
        }
        finally { Directory.Delete(directory, true); }
    }
}
