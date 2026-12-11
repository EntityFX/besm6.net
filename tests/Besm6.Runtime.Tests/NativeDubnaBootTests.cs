using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Processor.Memory;
using Besm6.Runtime.Loading;

namespace Besm6.Runtime.Tests;

[TestClass]
public sealed class NativeDubnaBootTests
{
    private static string? MediaDirectory => NativeDubnaBoot.FindOsDubnaMediaDirectory();

    [TestMethod]
    public void PowerOnInstallsBootSwitchesAndProgram9Rom()
    {
        var machine = MachineCore.CreateNativeDubna128K();
        var boot = new NativeDubnaBoot(machine);

        Assert.AreEqual(MemoryConfiguration.Dubna128K, machine.MappedMemory!.PhysicalMemory.Configuration);
        Assert.AreEqual(128U * 1024, machine.MappedMemory.PhysicalMemory.CapacityWords);
        Assert.AreEqual(0U, machine.MappedMemory.Assignment.GetPhysicalPage(0));
        Assert.AreEqual(0U, machine.MappedMemory.Assignment.GetPhysicalPage(31));
        Assert.IsTrue(machine.MappedMemory.ProtectionBlocked);

        boot.PowerOn();
        Assert.AreEqual(Pult.BootSwitchDefaults[0], boot.Pult.GetSwitch(1));
        Assert.AreEqual(Pult.BootSwitchDefaults[6], boot.Pult.GetSwitch(7));
        Assert.AreEqual(0, boot.Pult.Program);

        // Program 9 maps its words into physical 1..6 while ТР7 stays the KUS.
        boot.Pult.SetSwitch(7, Pult.Drum25Kus);
        boot.Pult.SelectProgram(9);
        Assert.AreEqual(Pult.Program9[1], machine.MappedMemory.GetPanel(1).Data.Value);
        Assert.AreEqual(Pult.Program9[6], machine.MappedMemory.GetPanel(6).Data.Value);
        Assert.AreEqual(Pult.Drum25Kus, machine.MappedMemory.GetPanel(7).Data.Value);
        boot.Pult.SelectProgram(0);
        Assert.AreEqual(Pult.BootSwitchDefaults[0], machine.MappedMemory.GetPanel(1).Data.Value);
    }

    [TestMethod]
    public void ClearPageZeroRunsTheSwitchProgramToStop()
    {
        var machine = MachineCore.CreateNativeDubna128K();
        var boot = new NativeDubnaBoot(machine);
        boot.PowerOn();

        var result = boot.ClearPageZero(200_000);

        Assert.IsTrue(result.Stopped, result.ToString());
        Assert.AreEqual(0U, machine.Cpu.GetM(1));
        Assert.AreEqual(0UL, machine.MappedMemory!.PhysicalMemory.ReadRaw(0).Data.Value);
        Assert.AreEqual(0UL, machine.MappedMemory.PhysicalMemory.ReadRaw(1023).Data.Value);
        Assert.AreEqual(Pult.BootSwitchDefaults[6], boot.Pult.GetSwitch(7));
    }

    [TestMethod]
    public void Program9RunsItsRomToStopWithoutMedia()
    {
        var machine = MachineCore.CreateNativeDubna128K();
        var boot = new NativeDubnaBoot(machine);
        boot.PowerOn();

        var result = boot.RunProgram9(2_000_000);

        Assert.IsTrue(result.Stopped, result.ToString());
        // With no drum attached the controller honestly reports an error and
        // records no completed transfers.
        Assert.AreEqual(0, machine.SupervisorIo!.CompletedDrumTransfers);
        Assert.AreEqual(0, boot.Pult.Program);
    }

    [TestMethod]
    public void Program9CopiesDrum25IntoPhysicalPagesZeroToThirtyOne()
    {
        string? directory = MediaDirectory;
        if (directory is null) Assert.Inconclusive("os-dubna pristine media are not available; set BESM6_OSDUBNA_IMAGES.");

        var machine = MachineCore.CreateNativeDubna128K();
        var boot = new NativeDubnaBoot(machine);
        boot.PowerOn();
        boot.AttachMedia(directory);
        Assert.IsTrue(boot.DrumsAttached);

        var result = boot.RunProgram9(3_000_000);

        Assert.IsTrue(result.Stopped, result.ToString());
        Assert.AreEqual(32, machine.SupervisorIo!.CompletedDrumTransfers);
        // DD zone 0 begins at drum-25 file zone 0o240; its data word 0 is copied
        // to physical page 0. Read the source independently from the raw image.
        byte[] raw = File.ReadAllBytes(Path.Combine(directory, "dubdrum2.bin"));
        int zoneOffset = 160 * 1032;
        ulong expected = BitConverter.ToUInt64(raw, (zoneOffset + 8) * 8) & Word48.Mask48;
        Assert.AreEqual(expected, machine.MappedMemory!.PhysicalMemory.ReadRaw(0).Data.Value);
        ulong expectedPageOne = BitConverter.ToUInt64(raw, ((zoneOffset + 1032) + 8) * 8) & Word48.Mask48;
        Assert.AreEqual(expectedPageOne, machine.MappedMemory.PhysicalMemory.ReadRaw(1024).Data.Value);
    }

    [TestMethod]
    public void NativeColdBootReachesTheDiscPageVerifyPathWithMedia()
    {
        string? directory = MediaDirectory;
        if (directory is null) Assert.Inconclusive("os-dubna pristine media are not available; set BESM6_OSDUBNA_IMAGES.");

        var machine = MachineCore.CreateNativeDubna128K();
        var boot = new NativeDubnaBoot(machine);
        boot.PowerOn();
        boot.AttachMedia(directory);
        Assert.IsTrue(boot.DrumsAttached);

        Assert.IsTrue(boot.ClearPageZero().Stopped);
        Assert.IsTrue(boot.RunProgram9().Stopped);
        Assert.IsTrue(machine.SupervisorIo!.CompletedDrumTransfers >= 32);
        boot.LoadSwitchRegisters();
        boot.PatchDiscChecksum();
        boot.StartDispatcher();
        boot.ConfigureConsole();

        var result = boot.Run(200_000);

        Assert.AreNotEqual(0x200U, machine.Cpu.K,
            "DD must leave the dispatcher entry; " + result);
        Assert.IsTrue(machine.SupervisorIo.CompletedDrumTransfers >= 32);
        // This is the furthest honest native milestone in the C# reference:
        // the DD page-verify/checksum path. No console banner is claimed.
    }

    [TestMethod]
    public void NativeDispatcherStartsAtOctal1000()
    {
        var machine = MachineCore.CreateNativeDubna128K();
        var boot = new NativeDubnaBoot(machine);
        boot.PowerOn();
        boot.LoadSwitchRegisters();
        boot.PatchDiscChecksum();
        boot.StartDispatcher();

        Assert.AreEqual(0x200U, machine.Cpu.K);
        Assert.IsFalse(machine.Cpu.RightInstruction);
        Assert.AreEqual(Pult.BootSwitchDefaults[6], boot.Pult.GetSwitch(7));
        Assert.AreEqual(Word48.Mask48, machine.MappedMemory!.PhysicalMemory.ReadRaw(0x4AF).Data.Value);
    }
}
