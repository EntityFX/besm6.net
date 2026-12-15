using Besm6.Architecture.Machine;
using Besm6.Runtime.Devices;

namespace Besm6.Tests;

[TestClass]
public sealed class SupervisorIoConsoleTests
{
    [TestMethod]
    public void ConsoleConfigureAssertsCanPrintOnBothChannels()
    {
        var io = new MachineCore(ProcessorProfile.Supervisor).SupervisorIo!;
        io.ConfigureConsole(0);

        // reference tty_reset asserts CONS_CAN_PRINT[0]=0o1000 and [1]=0o400,
        // and CONS_READY[0]=0o200 / CONS_READY[1]=0o40 in READY2.
        Assert.AreEqual(0x200u, io.PeripheralInterrupts & 0x200u);
        Assert.AreEqual(0x100u, io.PeripheralInterrupts & 0x100u);
        Assert.AreEqual(0xA0u, io.ReadDevice(0x842).Value & 0xA0u);
    }

    [TestMethod]
    public void MuxClearAssertsPrpMuxDoneAndClearsPrpMuxInput()
    {
        var io = new MachineCore(ProcessorProfile.Supervisor).SupervisorIo!;

        // увв 0142: software set of PRP bits — establish a pending mux syllable.
        io.WriteDevice(0x62, new(1U << 6)); // PRP_MUX_INPUT (bit 6)
        Assert.AreNotEqual(0u, io.PeripheralInterrupts & (1U << 6));

        // увв 0153: гашение аппаратуры сопряжения (reference mux_clear).
        io.WriteDevice(0x6B, new(0));
        Assert.AreEqual(0u, io.PeripheralInterrupts & (1U << 6));   // PRP_MUX_INPUT released
        Assert.AreNotEqual(0u, io.PeripheralInterrupts & (1U << 5)); // PRP_MUX_DONE re-asserted
    }

    [TestMethod]
    public void SoftwarePrpSetOrsCommandIntoPrp()
    {
        var io = new MachineCore(ProcessorProfile.Supervisor).SupervisorIo!;

        // увв 0142: PRP |= ACC (low 24 bits).
        io.WriteDevice(0x62, new(0x0F0F));
        Assert.AreEqual(0x0F0Fu, io.PeripheralInterrupts & 0x0F0Fu);
    }
}
