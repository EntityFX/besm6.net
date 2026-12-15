using Besm6.Architecture.Numerics;
using Besm6.Processor.Memory;
using Besm6.Runtime;
using Besm6.Runtime.Execution;

namespace Besm6.Tests;

[TestClass]
public sealed class NativeDksTransportTests
{
    private const int BufS = 0x60;
    private const int BufH = 0x66;
    private const int FosS = 0x6C;
    private const int FosH = 0x6F;
    private const int AreaBase = 0x200;
    private const int AreaSize = 0x300;
    private const int AreaInbuf = 0x288;

    private static (EventScheduler Scheduler, SupervisorIoController Io) Create()
    {
        var memory = new MappedMemoryBackend();
        var scheduler = new EventScheduler();
        return (scheduler, new SupervisorIoController(memory, scheduler, () => { }));
    }

    private static int Area(int line) => AreaBase + line * AreaSize;
    private static uint Mem(SupervisorIoController io, int address) => io.DksRead(address);

    [TestMethod]
    public void DksRingConnectInputOutputAndDisconnectMatchReferenceProtocol()
    {
        var (scheduler, io) = Create();
        var output = new List<(int Line, byte Value)>();
        io.DksLineOutput += (line, value) => output.Add((line, value));
        io.ConfigureDks(true);
        io.WriteDevice(28, new(1UL << 5)); // MPRP: open DKS channel 2 interrupt (PRP_DKS_CHAN(2))
        io.DksWrite(0, 2); // select E-60 channel 2
        Assert.AreEqual(0x1000, io.DksRead(0)); // status and os_polled
        io.DksWrite(BufS + 1, 0); // ring initially empty

        io.ConfigureDksLine(5, true);
        string connected = System.Text.Encoding.ASCII.GetString(output.Where(o => o.Line == 5).Select(o => o.Value).ToArray());
        Assert.AreEqual("Connected to DKS\r\n", connected);
        Assert.IsTrue(io.PendingPeripheralInterrupt);
        Assert.AreEqual(1UL, Mem(io, FosS)); // system request: connect
        Assert.AreEqual(5UL, Mem(io, FosS + 1));
        Assert.AreEqual((uint)(Area(5) << 1), Mem(io, FosS + 2));
        Assert.AreEqual(1UL, Mem(io, BufS)); // ring source advanced
        Assert.AreEqual(48UL, Mem(io, BufS + 2)); // ABONENT_OS posted

        // OS takes the ring request and replies FOSH=2, term=5, result=0.
        io.DksWrite(BufS + 1, 1);
        io.DksWrite(FosH, 2);
        io.DksWrite(FosH + 1, 5);
        io.DksWrite(FosH + 2, 0);
        io.PumpDks();
        Assert.AreEqual(0UL, Mem(io, FosH));

        // Typed line is echoed, then passed as one input array into the area.
        io.DksLineInput(5, "HI\r");
        string echo = System.Text.Encoding.ASCII.GetString(output.Where(o => o.Line == 5).Select(o => o.Value).ToArray());
        Assert.AreEqual("Connected to DKS\r\nHI\n", echo);
        Assert.AreEqual(4UL, Mem(io, Area(5) + 2)); // AR_CMD_IN = 4
        Assert.AreNotEqual(0UL, Mem(io, Area(5)) & 0x2000); // AR_STATUS0 flag
        Assert.AreEqual('H' | ('I' << 8), (int)Mem(io, Area(5) + AreaInbuf));
        Assert.AreEqual(2UL, Mem(io, BufS)); // next ring slot
        Assert.AreEqual(5UL, Mem(io, BufS + 3)); // abonent = terminal 5

        // OS acknowledges the input event; line becomes ready for the next line.
        io.DksWrite(Area(5), 0);
        io.DksWrite(BufS + 1, 2);
        io.PumpDks();

        // OS posts an output array for terminal 5 through BUFH ring.
        io.DksWrite(BufH, 1);
        io.DksWrite(BufH + 2, 5);
        int outWord = 6000;
        io.DksWrite(outWord, (uint)('A' | ('B' << 8)));
        io.DksWrite(Area(5) + 5, 4); // AR_CMD_OUT = 4
        io.DksWrite(Area(5) + 6, (uint)(outWord << 1));
        io.DksWrite(Area(5) + 7, 1);
        io.PumpDks();
        var bytes = output.Where(o => o.Line == 5).Select(o => (char)o.Value).ToArray();
        Assert.IsTrue(new string(bytes).EndsWith("HI\nAB", StringComparison.Ordinal));
        Assert.AreEqual(0UL, Mem(io, Area(5) + 5)); // command consumed
        Assert.AreEqual(5UL, Mem(io, Area(5) + 2)); // output done command posted
        Assert.AreEqual(1UL, Mem(io, BufH + 1));

        // Disconnect posts a system request code 3; with DKS enabled 0153 does
        // not touch PRP bits 7/6.
        io.WriteDevice(107, Word48.Zero);
        Assert.AreNotEqual(0U, io.PeripheralInterrupts & (1U << 5));
        io.DksWrite(Area(5), 0);
        io.DksWrite(BufH + 1, 1);
        io.PumpDks(); // clears pending output event via status ack
        io.ConfigureDksLine(5, false);
        Assert.AreEqual(3UL, Mem(io, FosS));
        Assert.AreEqual(5UL, Mem(io, FosS + 1));
        Assert.AreEqual(0UL, Mem(io, FosS + 2));
    }

    [TestMethod]
    public void DksDoorbellEventAndMuxClearPreserveChannelInterruptBits()
    {
        var (scheduler, io) = Create();
        io.ConfigureDks(true);
        io.DksWrite(0, 2);
        io.DksWrite(BufS + 1, 0);
        io.WriteDevice(107, Word48.Zero); // mux_clear with DKS enabled must not set bit 6 / clear bit 7
        Assert.AreEqual(0U, io.PeripheralInterrupts);
        io.DksWrite(0x7FFF, 0x100); // ring doorbell schedules 20-tick service
        scheduler.AdvanceTo(20);
        Assert.AreEqual(0x100, (int)Mem(io, 0x7FFF)); // memory readback in selected channel
        io.WriteDevice(107, Word48.Zero);
        Assert.AreEqual(0U, io.PeripheralInterrupts);
    }
}
