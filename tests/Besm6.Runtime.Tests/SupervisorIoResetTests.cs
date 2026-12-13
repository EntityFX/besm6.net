using Besm6.Architecture.Machine;
using Besm6.Architecture.Numerics;
using Besm6.Runtime.Devices;

namespace Besm6.Tests;

[TestClass]
public sealed class SupervisorIoResetTests
{
    [TestMethod]
    public void ResetClearsExternalInterruptsAndMask()
    {
        var io = new MachineCore(ProcessorProfile.Supervisor).SupervisorIo!;
        io.RaiseInterrupts(SupervisorIoController.Drum1Free);
        io.WriteRegister(30, new(SupervisorIoController.Drum1Free));
        Assert.AreNotEqual(0UL, io.ExternalInterrupts);
        Assert.AreNotEqual(0UL, io.ExternalInterruptMask);

        io.Reset();

        Assert.AreEqual(0UL, io.ExternalInterrupts);
        Assert.AreEqual(0UL, io.ExternalInterruptMask);
    }
}
