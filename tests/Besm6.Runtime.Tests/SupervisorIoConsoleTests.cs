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

        // SIMH tty_reset asserts CONS_CAN_PRINT[0]=0o1000 and [1]=0o400.
        Assert.AreEqual(0x200u, io.PeripheralInterrupts & 0x200u);
        Assert.AreEqual(0x100u, io.PeripheralInterrupts & 0x100u);
    }
}
