using Besm6.Processor.Memory;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

namespace Besm6.Tests;

[TestClass]
public sealed class NativeDispakBootTests
{
    private static string DispakConfigPath => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "examples", "machines", "native-dispak.json"));

    private static MachineJobConfiguration LoadDispakConfig()
    {
        string path = DispakConfigPath;
        Assert.IsTrue(File.Exists(path), path);
        return MachineJobConfiguration.Load(path);
    }

    [TestMethod]
    public void DispakHardwareSessionUsesExtended512KGeometryAndHardwareTiming()
    {
        var configuration = LoadDispakConfig();
        configuration.Devices = null; // Geometry/boot-image check only; no external media needed.
        var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Hardware,
            Speed = ExecutionSpeed.Max,
            InstructionBudget = 40_000_000,
            PrinterUnits = 1
        });

        Assert.AreEqual(MemoryConfiguration.Extended512K,
            session.Machine.MappedMemory!.PhysicalMemory.Configuration);
        Assert.AreEqual(512U * 1024, session.Machine.MappedMemory.PhysicalMemory.CapacityWords);
        Assert.AreEqual(MachineExecutionModel.Hardware, session.Machine.ExecutionModel);
        Assert.IsTrue(session.Machine.SupervisorIo!.UsesHardwareTiming);
        var steps = session.Prepare();
        Assert.IsTrue(steps.Any(step => step.Name == "boot-image" && step.Success));
        Assert.AreEqual(Convert.ToUInt32("2000", 8), session.Machine.Cpu.K);
    }

    [TestMethod]
    public void DispakColdBootReachesReadyMarkerWithConfiguredMedia()
    {
        var configuration = LoadDispakConfig();
        var media = configuration.Devices?.Media ?? [];
        var missing = media
            .Where(entry => !string.IsNullOrWhiteSpace(entry.File))
            .Where(entry => !File.Exists(Path.GetFullPath(entry.File, configuration.AssetDirectory)))
            .Select(entry => entry.File)
            .ToArray();
        if (missing.Length != 0)
            Assert.Inconclusive("DISPAK media are not available at the configured relative paths: " +
                string.Join(", ", missing));

        var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Functional,
            Speed = ExecutionSpeed.Max,
            InstructionBudget = 50_000_000,
            ChunkInstructions = 100_000,
            PrinterUnits = 1
        });
        Assert.AreEqual(MemoryConfiguration.Extended512K,
            session.Machine.MappedMemory!.PhysicalMemory.Configuration);
        Assert.IsTrue(session.DisksAttached);

        session.Prepare();
        var result = session.RunOperator();

        Assert.IsTrue(session.PlannerReached,
            $"DISPAK did not reach '{configuration.ReadyMarker}': {result}; console={session.ConsoleText}");
        Assert.AreEqual(NativeOsBootPhase.Planner, session.Phase);
        StringAssert.Contains(session.ConsoleText, configuration.ReadyMarker!);
        StringAssert.Contains(session.ConsoleText, "ECT");
    }

    [TestMethod]
    public void DispakPaperTapeJobBootsPrintsAndCompletes()
    {
        var configuration = LoadDispakConfig();
        var media = configuration.Devices?.Media ?? [];
        var missing = media
            .Where(entry => !string.IsNullOrWhiteSpace(entry.File))
            .Where(entry => !File.Exists(Path.GetFullPath(entry.File, configuration.AssetDirectory)))
            .Select(entry => entry.File)
            .ToArray();
        if (missing.Length != 0)
            Assert.Inconclusive("DISPAK media are not available at the configured relative paths: " +
                string.Join(", ", missing));

        string deckPath = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(DispakConfigPath)!, "..", "decks", "hello.dub"));
        string tapePath = Path.Combine(Path.GetTempPath(), "dispak-tape-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(tapePath, DispakJobTape.Encode(File.ReadAllText(deckPath)));
        try
        {
            configuration.Devices!.PaperTapes.Add(new MachinePaperTape
            {
                Reader = 0,
                File = tapePath,
                Sha256 = "",
            });
            var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
            {
                ExecutionModel = MachineExecutionModel.Functional,
                Speed = ExecutionSpeed.Max,
                InstructionBudget = 150_000_000,
                ChunkInstructions = 10_000,
                PrinterUnits = 1,
            });
            Assert.IsTrue(session.RunDispakJob);
            session.Prepare();
            var result = session.RunOperator();

            Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
            Assert.IsTrue(session.PlannerReached, session.ConsoleText);
            Assert.IsTrue(session.DispakJobStarted);
            Assert.IsTrue(session.DispakJobCompleted);
            Assert.IsTrue(session.DispakPrinterCompleted, "DISPAK printer output did not reach its done marker.");
            Assert.AreEqual(NativeOsBootPhase.Completed, session.Phase);
            Assert.IsTrue(session.PrinterLines.Any(line =>
                line.Trim().Equals("HELLO FROM OS DUBNA", StringComparison.OrdinalIgnoreCase)),
                string.Join("\n", session.PrinterLines));
        }
        finally { File.Delete(tapePath); }
    }
}
