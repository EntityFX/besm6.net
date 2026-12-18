using Besm6.Architecture.Machine;
using Besm6.Runtime;
using Besm6.Session.Hosting;
using Besm6.Session.Protocol;
using Besm6.Tui;

namespace Besm6.Tui.Tests;

[TestClass]
public sealed class TuiFormattingTests
{
    private static TuiSnapshot SnapshotWithRegisters()
    {
        var store = new TuiSessionStore();
        store.Apply(new WorkerEvent("state", new StateData("Paused")));
        store.Apply(new WorkerEvent("registers", new RegisterData(
            "1000", false, "000000001234", "000000005678", "12", "3456",
            ["1", "2", "3", "4", "5", "6", "7", "10", "11", "12", "13", "14", "15", "16", "17", "20"],
            42, "XTA 1000")));
        store.Apply(new WorkerEvent("memory", new MemoryData(
        [
            new MemoryWord("1000", "100200000000", "XTA 1000"),
            new MemoryWord("1001", "000000000001", null),
        ])));
        return store.Capture();
    }

    [TestMethod]
    public void FormatNumber_ConvertsBasesAndPads()
    {
        Assert.AreEqual("01000", TuiFormatting.FormatNumber("512", 10, 15, 8));
        Assert.AreEqual("0200", TuiFormatting.FormatNumber("512", 10, 15, 16));
        Assert.AreEqual("512", TuiFormatting.FormatNumber("1000", 8, 15, 10));
    }

    [TestMethod]
    public void FormatRegisters_ShowsCoreRegistersAndDisassembly()
    {
        List<string> lines = TuiFormatting.FormatRegisters(SnapshotWithRegisters(), 8);
        string text = string.Join('\n', lines);
        StringAssert.Contains(text, "01000 L");
        StringAssert.Contains(text, "0000000000011064");
        StringAssert.Contains(text, "Y");
        StringAssert.Contains(text, "M0");
        StringAssert.Contains(text, "00001");
        StringAssert.Contains(text, "M15");
        StringAssert.Contains(text, "00020");
        StringAssert.Contains(text, "XTA");
        StringAssert.Contains(text, "1000");
        StringAssert.Contains(text, "42");
    }

    [TestMethod]
    public void FormatRegisters_WithoutSnapshotShowsPlaceholder()
    {
        string text = string.Join('\n', TuiFormatting.FormatRegisters(new TuiSessionStore().Capture(), 8));
        StringAssert.Contains(text, "нет снимка");
    }

    [TestMethod]
    public void FormatMemory_UsesSelectedBaseAndDisassembly()
    {
        List<string> lines = TuiFormatting.FormatMemory(SnapshotWithRegisters(), 16);
        string text = string.Join('\n', lines);
        StringAssert.Contains(text, "0200");
        StringAssert.Contains(text, "100200000000");
        StringAssert.Contains(text, "XTA");
        StringAssert.Contains(text, "1000");
        StringAssert.Contains(text, "0201");
    }

    [TestMethod]
    public void FormatOutput_EscapesMarkupBracketsAndKeepsChannels()
    {
        var store = new TuiSessionStore();
        store.Apply(new WorkerEvent("output", new OutputData("print", "[red]not markup[/]\nsecond")));
        store.Apply(new WorkerEvent("output", new OutputData("print:1", "unit one")));
        List<string> lines = TuiFormatting.FormatOutput(store.Capture(), "print");
        string text = string.Join('\n', lines);
        StringAssert.Contains(text, "print:1");
        StringAssert.Contains(text, "unit one");
        Assert.IsFalse(text.Contains("[red]not markup[/]", StringComparison.Ordinal));
    }

    [TestMethod]
    public void FormatPunchCards_RendersAsciiGridFromCardRows()
    {
        var rows = Enumerable.Range(0, 12).Select(row => row == 1 ? "1" + new string('0', 79) : new string('0', 80)).ToArray();
        var store = new TuiSessionStore();
        store.Apply(new WorkerEvent("punchcard", new PunchCardData(rows)));
        string text = string.Join('\n', TuiFormatting.FormatPunchCards(store.Capture(), "ascii"));
        StringAssert.Contains(text, "Карта 1");
        StringAssert.Contains(text, "11 |O");
    }

    [TestMethod]
    public void FormatTicks_ShowsModelCyclesOrPlaceholder()
    {
        Assert.AreEqual("такты: —", TuiFormatting.FormatTicks(new TuiSessionStore().Capture()));
        var store = new TuiSessionStore();
        store.Apply(new WorkerEvent("registers", new RegisterData(
            "1000", false, "0", "0", "0", "0", ["1", "2"], 42, "XTA 1000", 123456)));
        Assert.AreEqual("такты: 123456", TuiFormatting.FormatTicks(store.Capture()));
    }

    [TestMethod]
    public void FormatSidebarParameters_ShowsStateProfileAndProgress()
    {
        var store = new TuiSessionStore();
        store.Apply(new WorkerEvent("peripherals", new PeripheralProfileData("dubna",
            [new PeripheralUnitData("adpu", 0, "print")], [0], [0], [1], [0], [0], [1],
            ["clc"], false, false, false, true)));
        store.Apply(new WorkerEvent("state", new StateData("Running")));
        store.Apply(new WorkerEvent("registers", new RegisterData(
            "1000", false, "0", "0", "0", "0", ["1", "2"], 42, "XTA 1000")));
        string text = string.Join('\n', TuiFormatting.FormatSidebarParameters(store.Capture()));
        StringAssert.Contains(text, "Выполняется");
        StringAssert.Contains(text, "dubna");
        StringAssert.Contains(text, "Темп:");
        StringAssert.Contains(text, "лимит");
    }

    [TestMethod]
    public void FormatSidebarRegisters_GroupsRegistersForNarrowPanel()
    {
        string text = string.Join('\n', TuiFormatting.FormatSidebarRegisters(SnapshotWithRegisters(), 8));
        StringAssert.Contains(text, "K 01000 L  C 03456");
        StringAssert.Contains(text, "R 12  A 0000000000011064");
        StringAssert.Contains(text, "Y 0000000000053170");
        StringAssert.Contains(text, "0:00001 1:00002 2:00003 3:00004");
        StringAssert.Contains(text, "12:00015 13:00016 14:00017 15:00020");
        StringAssert.Contains(text, "42 команд");
    }

    [TestMethod]
    public void FormatMachineState_RendersLampsAsCircleSymbols()
    {
        var store = new TuiSessionStore();
        store.Apply(new WorkerEvent("registers", new RegisterData(
            "1000", false, "0", "0", "0", "0", ["1", "2"], 42, "XTA 1000")));
        store.Apply(new WorkerEvent("machineRegisters", new DetailedMachineState(
            "M-10", "Hardware", [], [], 5UL, 0UL, 100UL, [], [], null, "base", "Native",
            [new MachineRegisterView("X", "Supervisor", 8, 1, MachineRegisterAccess.ReadWrite)])));
        string text = string.Join('\n', TuiFormatting.FormatMachineState(store.Capture(), 8));
        StringAssert.Contains(text, "● 1 / ○ 0");
        StringAssert.Contains(text, "●");
        StringAssert.Contains(text, "○");
        StringAssert.Contains(text, "М17 control flags");
    }

    [TestMethod]
    public void FormatLiveStatus_ShowsPlatformReadiness()
    {
        MachineProfileCatalog catalog = MachineProfileCatalog.Load();
        TuiSnapshot snapshot = new TuiSessionStore().Capture() with { State = "Completed" };
        string notLive = TuiFormatting.FormatLiveStatus(snapshot, catalog.Get("dubna"), null);
        StringAssert.Contains(notLive, "не поддерживает");
        string notStarted = TuiFormatting.FormatLiveStatus(snapshot, catalog.Get("os-dubna"), null);
        StringAssert.Contains(notStarted, "ОС не запущена");
        string ready = TuiFormatting.FormatLiveStatus(snapshot, catalog.Get("os-dubna"), "os-dubna");
        StringAssert.Contains(ready, "ОС работает");
        StringAssert.Contains(ready, "готова");
        string failed = TuiFormatting.FormatLiveStatus(snapshot with { State = "Failed" }, catalog.Get("os-dubna"), "os-dubna");
        StringAssert.Contains(failed, "остановлена из-за ошибки");
    }

    [TestMethod]
    public void FormatLiveJobs_ShowsQueueStates()
    {
        var store = new TuiSessionStore();
        store.Apply(new WorkerEvent("nativeOsJobs", new NativeJobData[]
        {
            new(0, "card", "first.dub", true, true, false, 10, 20, null),
            new(1, "card", "second.dub", true, false, false, 20, 20, null),
            new(2, "card", "third.dub", false, false, false, 0, 0, null),
            new(3, "card", "broken.dub", true, false, true, 30, 31, "timeout"),
        }));
        string text = string.Join('\n', TuiFormatting.FormatLiveJobs(store.Capture()));
        StringAssert.Contains(text, "first.dub");
        StringAssert.Contains(text, "выполнено");
        StringAssert.Contains(text, "second.dub");
        StringAssert.Contains(text, "выполняется");
        StringAssert.Contains(text, "third.dub");
        StringAssert.Contains(text, "в очереди");
        StringAssert.Contains(text, "broken.dub");
        StringAssert.Contains(text, "timeout");
    }

    [TestMethod]
    public void FormatPaperTapeAndStorageShowProfileAndBytes()
    {
        var store = new TuiSessionStore();
        store.Apply(new WorkerEvent("peripherals", new PeripheralProfileData("dubna",
            [new PeripheralUnitData("adpu", 0, "print")], [0], [0], [1], [0], [0], [1],
            ["clc"], false, false, false, true)));
        store.Apply(new WorkerEvent("paperPunch", new PaperTapePunchData(0, 0xAB)));
        string paper = string.Join('\n', TuiFormatting.FormatPaperTape(store.Capture()));
        StringAssert.Contains(paper, "считыватель 1: подключён");
        StringAssert.Contains(paper, "AB");
        string storage = string.Join('\n', TuiFormatting.FormatStorage(store.Capture(), 8));
        StringAssert.Contains(storage, "Смонтированные устройства");
    }
}
