using Besm6.Runtime.Configuration;
using Besm6.Session.Hosting;
using Besm6.Tui;
using SharpConsoleUI.Drivers;

namespace Besm6.Tui.Tests;

[TestClass]
public sealed class TuiScreenSmokeTests
{
    [TestMethod]
    public async Task Screen_BuildsAndRendersHeadlessDashboard()
    {
        using var driver = new HeadlessConsoleDriver(120, 35);
        var store = new TuiSessionStore();
        await using var client = new TuiSessionClient(new Config(), store, MachineProfileCatalog.Load());
        var screen = new TuiScreen(client, store, MachineProfileCatalog.Load(), driver);

        using var session = screen.StartBackground();
        await Task.Delay(250);
        var snapshot = driver.CaptureComposed();
        Assert.IsNotNull(snapshot);
        string output = string.Join("\n", snapshot.ToLines());
        StringAssert.Contains(output, "BESM-6");
        StringAssert.Contains(output, "такты:");
        StringAssert.Contains(output, "Разделы");
        StringAssert.Contains(output, "Запуск");
        StringAssert.Contains(output, "Профиль:");
    }

    [TestMethod]
    public async Task Screen_CyclesAllSectionsHeadlessWithoutErrors()
    {
        using var driver = new HeadlessConsoleDriver(120, 35);
        var store = new TuiSessionStore();
        await using var client = new TuiSessionClient(new Config(), store, MachineProfileCatalog.Load());
        var screen = new TuiScreen(client, store, MachineProfileCatalog.Load(), driver);

        using var session = screen.StartBackground();
        await Task.Delay(250);
        for (int section = 0; section < 16; section++)
        {
            driver.SimulateKeyPress(new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, true));
            await Task.Delay(120);
            var snapshot = driver.CaptureComposed();
            Assert.IsNotNull(snapshot, $"section {section + 1}");
            string output = string.Join("\n", snapshot.ToLines());
            Assert.IsFalse(string.IsNullOrWhiteSpace(output));
            Assert.IsFalse(output.Contains('✖'), $"section {section + 2}: {output}");

        }
    }
}
