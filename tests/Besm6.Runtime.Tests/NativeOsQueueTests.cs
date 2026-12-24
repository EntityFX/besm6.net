using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

namespace Besm6.Runtime.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeOsQueueTests
{
    private static string DispakConfigPath =>
        Path.Combine(RepositoryPaths.Root, "examples", "machines", "native-dispak.json");

    private static string DubnaMediaConfigPath =>
        Path.Combine(RepositoryPaths.Root, "examples", "machines", "native-dubna-media.json");

    private static string HelloDeckPath =>
        Path.Combine(RepositoryPaths.Root, "examples", "decks", "hello.dub");

    private static string DispakMediaDirectory =>
        Path.Combine(RepositoryPaths.Root, "media", "dispak");

    private static string OsDubnaMediaDirectory =>
        Path.Combine(RepositoryPaths.Root, "media", "os-dubna");

    private static MachineJobConfiguration LoadDispakConfig()
    {
        Assert.IsTrue(File.Exists(DispakConfigPath), DispakConfigPath);
        var configuration = MachineJobConfiguration.Load(DispakConfigPath);
        var media = configuration.Devices?.Media ?? [];
        var missing = media
            .Where(entry => !string.IsNullOrWhiteSpace(entry.File))
            .Where(entry => !File.Exists(Path.GetFullPath(entry.File, configuration.AssetDirectory)))
            .Select(entry => entry.File)
            .ToArray();
        if (missing.Length != 0)
            Assert.Inconclusive("DISPAK media are not available at the configured relative paths: " +
                string.Join(", ", missing));
        return configuration;
    }

    private static MachineJobConfiguration LoadDubnaMediaConfig()
    {
        Assert.IsTrue(File.Exists(DubnaMediaConfigPath), DubnaMediaConfigPath);
        var configuration = MachineJobConfiguration.Load(DubnaMediaConfigPath);
        var media = configuration.Devices?.Media ?? [];
        var missing = media
            .Where(entry => !string.IsNullOrWhiteSpace(entry.File))
            .Where(entry => !File.Exists(Path.GetFullPath(entry.File, configuration.AssetDirectory)))
            .Select(entry => entry.File)
            .ToArray();
        if (missing.Length != 0)
            Assert.Inconclusive("OS Dubna media are not available at the configured relative paths: " +
                string.Join(", ", missing));
        return configuration;
    }

    private static string HelloTape()
    {
        Assert.IsTrue(File.Exists(HelloDeckPath), HelloDeckPath);
        return DispakJobTape.Encode(File.ReadAllText(HelloDeckPath));
    }

    private static NativeOsBootOptions DispakOptions(MachineExecutionModel model = MachineExecutionModel.Functional,
        long budget = 300_000_000, int chunk = 100_000) => new()
    {
        ExecutionModel = model,
        Speed = ExecutionSpeed.Max,
        InstructionBudget = budget,
        ChunkInstructions = chunk,
        PrinterUnits = 1,
    };

    private static Dictionary<string, string> HashMedia(string directory)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(directory)) return result;
        foreach (string file in Directory.EnumerateFiles(directory, "*.bin"))
            result[Path.GetFileName(file)] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        return result;
    }

    private static void AssertMediaUnchanged(string directory, Dictionary<string, string> before)
    {
        var after = HashMedia(directory);
        Assert.AreEqual(before.Count, after.Count, directory);
        foreach (var (name, hash) in before)
        {
            Assert.IsTrue(after.TryGetValue(name, out string? actual), $"Media file disappeared: {name}");
            Assert.AreEqual(hash, actual, $"Pristine media file changed: {name}");
        }
    }

    private static void AssertJobPrintedHello(NativeOsBootSession session, NativeOsJobResult job)
    {
        Assert.IsTrue(job.PrinterLineEnd >= job.PrinterLineStart,
            $"Invalid printer line range for job {job.Index}");
        var lines = session.PrinterLines
            .Skip(job.PrinterLineStart)
            .Take(job.PrinterLineEnd - job.PrinterLineStart);
        Assert.IsTrue(lines.Any(line => line.Contains("HELLO FROM OS DUBNA", StringComparison.OrdinalIgnoreCase)),
            $"Job {job.Index} produced no HELLO listing: {string.Join(" | ", lines)}");
    }

    private static void AssertNonDecreasingSamples(IReadOnlyList<long> samples)
    {
        for (int index = 1; index < samples.Count; index++)
            Assert.IsTrue(samples[index] >= samples[index - 1],
                $"Instructions decreased: {samples[index - 1]} -> {samples[index]}");
    }

    [TestMethod]
    public void DubnaFunctionalLongCardDeckCompletesWithoutCardDriverTimeout()
    {
        var configuration = LoadDubnaMediaConfig();
        string hello = File.ReadAllText(HelloDeckPath);
        var lines = new List<string> { "*NAME LONG", "*FORTRAN" };
        for (int index = 0; index < 140; index++) lines.Add("C PAD CARD");
        lines.AddRange(hello.Replace("\r\n", "\n").Split('\n').Skip(2));
        string deck = string.Join('\n', lines);
        var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Functional,
            Speed = ExecutionSpeed.Max,
            InstructionBudget = 500_000_000,
            ChunkInstructions = 100_000,
            PrinterUnits = 1,
            AdditionalJobs = [new NativeOsJobInput("card", deck, 0, "long-hello")],
        });
        session.Prepare();
        var result = session.RunOperator(500_000_000);
        Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
        Assert.IsTrue(session.CardJobCompleted, session.ConsoleText);
        Assert.AreEqual(NativeOsBootPhase.Completed, session.Phase);
        AssertJobPrintedHello(session, session.Jobs[0]);
        Assert.IsFalse(session.ConsoleText.Contains("ОШ ВУ", StringComparison.Ordinal), session.ConsoleText);
    }

    [TestMethod]
    public void DispakPrequeuedTapeJobsRunSequentiallyOnOneBoot()
    {
        var mediaBefore = HashMedia(DispakMediaDirectory);
        var configuration = LoadDispakConfig();
        string tape = HelloTape();
        var options = new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Functional,
            Speed = ExecutionSpeed.Max,
            InstructionBudget = 400_000_000,
            ChunkInstructions = 100_000,
            PrinterUnits = 1,
            AdditionalJobs =
            [
                new NativeOsJobInput("paperTape", tape, 0, "pre-one"),
                new NativeOsJobInput("paperTape", tape, 0, "pre-two"),
            ],
        };
        var session = NativeOsBootSession.Create(configuration, options);
        Assert.AreEqual(2, session.Jobs.Count);
        var instructionSamples = new List<long>();
        int readyEvents = 0;
        session.Prepare();
        var result = session.RunOperator(progress: progress =>
        {
            instructionSamples.Add(progress.Instructions);
            if (progress.State == "dispak-ready") readyEvents++;
        });

        Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
        Assert.IsTrue(session.PlannerReached, session.ConsoleText);
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.IsTrue(session.DispakJobStarted);
        Assert.IsTrue(session.DispakJobCompleted);
        Assert.IsTrue(session.DispakPrinterCompleted);
        Assert.AreEqual(NativeOsBootPhase.Completed, session.Phase);
        Assert.AreEqual(2, session.Jobs.Count);
        Assert.IsTrue(session.Jobs.All(job => job.Started && job.Completed && !job.Failed),
            string.Join("; ", session.Jobs));
        Assert.AreEqual("pre-one", session.Jobs[0].Name);
        Assert.AreEqual("pre-two", session.Jobs[1].Name);
        Assert.IsTrue(session.Jobs[0].EndInstruction >= session.Jobs[0].StartInstruction);
        Assert.IsTrue(session.Jobs[1].StartInstruction >= session.Jobs[0].EndInstruction);
        Assert.IsTrue(session.Jobs[1].EndInstruction >= session.Jobs[1].StartInstruction);
        AssertJobPrintedHello(session, session.Jobs[0]);
        AssertJobPrintedHello(session, session.Jobs[1]);
        Assert.IsTrue(session.PrinterLines.Count(line =>
            line.Contains("HELLO FROM OS DUBNA", StringComparison.OrdinalIgnoreCase)) >= 2);
        Assert.AreEqual(1, readyEvents);
        Assert.AreEqual(1, Regex.Matches(session.ConsoleText, "13\\.10\\.99").Count);
        AssertNonDecreasingSamples(instructionSamples);
        AssertMediaUnchanged(DispakMediaDirectory, mediaBefore);
    }

    [TestMethod]
    public void DispakHardwarePrequeuedTapeJobsRunSequentiallyOnOneBoot()
    {
        var mediaBefore = HashMedia(DispakMediaDirectory);
        var configuration = LoadDispakConfig();
        string tape = HelloTape();
        var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Hardware,
            Speed = ExecutionSpeed.Max,
            InstructionBudget = 200_000_000,
            ChunkInstructions = 100_000,
            PrinterUnits = 1,
            AdditionalJobs =
            [
                new NativeOsJobInput("paperTape", tape, 0, "hw-one"),
                new NativeOsJobInput("paperTape", tape, 0, "hw-two"),
            ],
        });
        session.Prepare();
        var result = session.RunOperator();
        Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
        Assert.AreEqual(MachineExecutionModel.Hardware, session.Machine.ExecutionModel);
        Assert.IsTrue(session.PlannerReached, session.ConsoleText);
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.IsTrue(session.DispakJobCompleted);
        Assert.IsTrue(session.DispakPrinterCompleted);
        Assert.AreEqual(NativeOsBootPhase.Completed, session.Phase);
        Assert.AreEqual(2, session.Jobs.Count);
        AssertJobPrintedHello(session, session.Jobs[0]);
        AssertJobPrintedHello(session, session.Jobs[1]);
        AssertMediaUnchanged(DispakMediaDirectory, mediaBefore);
    }

    [TestMethod]
    public void DispakOriginalTempoPrequeuedTapeJobsRunSequentiallyOnOneBoot()
    {
        var configuration = LoadDispakConfig();
        string tape = HelloTape();
        var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Functional,
            Speed = ExecutionSpeed.Original,
            InstructionBudget = 400_000_000,
            ChunkInstructions = 100_000,
            PrinterUnits = 1,
            AdditionalJobs =
            [
                new NativeOsJobInput("paperTape", tape, 0, "orig-one"),
                new NativeOsJobInput("paperTape", tape, 0, "orig-two"),
            ],
        });
        session.Prepare();
        var result = session.RunOperator();
        Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.IsTrue(session.DispakPrinterCompleted);
        Assert.AreEqual(NativeOsBootPhase.Completed, session.Phase);
        Assert.AreEqual(2, session.Jobs.Count);
        AssertJobPrintedHello(session, session.Jobs[0]);
        AssertJobPrintedHello(session, session.Jobs[1]);
    }

    [TestMethod]
    public void DubnaHardwarePrequeuedCardJobsRunSequentiallyOnOneBoot()
    {
        var mediaBefore = HashMedia(OsDubnaMediaDirectory);
        var configuration = LoadDubnaMediaConfig();
        string deck = File.ReadAllText(HelloDeckPath);
        var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Hardware,
            Speed = ExecutionSpeed.Max,
            InstructionBudget = 150_000_000,
            ChunkInstructions = 100_000,
            PrinterUnits = 1,
            AdditionalJobs =
            [
                new NativeOsJobInput("card", deck, 0, "hw-one"),
                new NativeOsJobInput("card", deck, 0, "hw-two"),
            ],
        });
        session.Prepare();
        var result = session.RunOperator();
        Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
        Assert.AreEqual(MachineExecutionModel.Hardware, session.Machine.ExecutionModel);
        Assert.IsTrue(session.PlannerReached, session.ConsoleText);
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.IsTrue(session.CardJobCompleted);
        Assert.AreEqual(NativeOsBootPhase.Completed, session.Phase);
        Assert.AreEqual(2, session.Jobs.Count);
        AssertJobPrintedHello(session, session.Jobs[0]);
        AssertJobPrintedHello(session, session.Jobs[1]);
        AssertMediaUnchanged(OsDubnaMediaDirectory, mediaBefore);
    }

    [TestMethod]
    public void DubnaOriginalTempoPrequeuedCardJobsRunSequentiallyOnOneBoot()
    {
        var configuration = LoadDubnaMediaConfig();
        string deck = File.ReadAllText(HelloDeckPath);
        var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Functional,
            Speed = ExecutionSpeed.Original,
            InstructionBudget = 150_000_000,
            ChunkInstructions = 100_000,
            PrinterUnits = 1,
            AdditionalJobs =
            [
                new NativeOsJobInput("card", deck, 0, "orig-one"),
                new NativeOsJobInput("card", deck, 0, "orig-two"),
            ],
        });
        session.Prepare();
        var result = session.RunOperator();
        Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.IsTrue(session.CardJobCompleted);
        Assert.AreEqual(NativeOsBootPhase.Completed, session.Phase);
        Assert.AreEqual(2, session.Jobs.Count);
        AssertJobPrintedHello(session, session.Jobs[0]);
        AssertJobPrintedHello(session, session.Jobs[1]);
    }

    [TestMethod]
    public void DispakBootThenDrainAndRefillTwiceWithoutReboot()
    {
        var mediaBefore = HashMedia(DispakMediaDirectory);
        var configuration = LoadDispakConfig();
        string tape = HelloTape();
        var session = NativeOsBootSession.Create(configuration, DispakOptions(budget: 200_000_000));
        session.Prepare();
        var booted = session.RunOperator();

        Assert.IsNull(booted.ErrorMessage, booted.ErrorMessage);
        Assert.IsTrue(session.PlannerReached, session.ConsoleText);
        Assert.AreEqual(NativeOsBootPhase.Planner, session.Phase);
        Assert.IsTrue(session.IsLive);
        Assert.AreEqual(0, session.Jobs.Count);
        Assert.IsFalse(session.DispakJobCompleted);
        Assert.IsFalse(session.DispakPrinterCompleted);
        long bootInstructions = session.Instructions;
        Assert.IsTrue(bootInstructions > 0);

        session.EnqueueJob(new NativeOsJobInput("paperTape", tape, 0, "live-one"));
        Assert.AreEqual(1, session.Jobs.Count);
        Assert.IsFalse(session.DispakJobCompleted);
        Assert.IsFalse(session.DispakPrinterCompleted);
        var first = session.RunOperator();
        Assert.IsNull(first.ErrorMessage, first.ErrorMessage);
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.IsTrue(session.DispakJobStarted);
        Assert.IsTrue(session.DispakJobCompleted);
        Assert.IsTrue(session.DispakPrinterCompleted);
        Assert.AreEqual(NativeOsBootPhase.Completed, session.Phase);
        Assert.IsTrue(session.IsLive);
        Assert.IsTrue(session.Instructions >= bootInstructions);
        Assert.IsTrue(session.Jobs[0].Completed && !session.Jobs[0].Failed);
        AssertJobPrintedHello(session, session.Jobs[0]);
        long firstEnd = session.Jobs[0].EndInstruction;

        session.EnqueueJob(new NativeOsJobInput("paperTape", tape, 0, "live-two"));
        Assert.AreEqual(2, session.Jobs.Count);
        Assert.IsFalse(session.DispakJobCompleted,
            "A new queued job must not inherit the previous completion flag.");
        Assert.IsFalse(session.DispakPrinterCompleted,
            "A new queued job must not inherit the previous printer completion flag.");
        var second = session.RunOperator();
        Assert.IsNull(second.ErrorMessage, second.ErrorMessage);
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.IsTrue(session.DispakJobCompleted);
        Assert.IsTrue(session.DispakPrinterCompleted);
        Assert.AreEqual(NativeOsBootPhase.Completed, session.Phase);
        Assert.IsTrue(session.IsLive);
        Assert.AreEqual(2, session.Jobs.Count);
        Assert.IsTrue(session.Jobs.All(job => job.Started && job.Completed && !job.Failed),
            string.Join("; ", session.Jobs));
        Assert.AreEqual("live-two", session.Jobs[1].Name);
        Assert.IsTrue(session.Jobs[1].StartInstruction >= firstEnd);
        Assert.IsTrue(session.Jobs[1].EndInstruction >= session.Jobs[1].StartInstruction);
        AssertJobPrintedHello(session, session.Jobs[1]);
        Assert.IsTrue(session.PrinterLines.Count(line =>
            line.Contains("HELLO FROM OS DUBNA", StringComparison.OrdinalIgnoreCase)) >= 2);
        Assert.AreEqual(1, Regex.Matches(session.ConsoleText, "13\\.10\\.99").Count);
        AssertMediaUnchanged(DispakMediaDirectory, mediaBefore);
    }

    [TestMethod]
    public void DispakAcceptsJobDuringLoadingAndDuringFirstJob()
    {
        var mediaBefore = HashMedia(DispakMediaDirectory);
        var configuration = LoadDispakConfig();
        string tape = HelloTape();
        var session = NativeOsBootSession.Create(configuration, DispakOptions(budget: 400_000_000));
        session.Prepare();
        session.EnqueueJob(new NativeOsJobInput("paperTape", tape, 0, "loading-one"));
        bool addedDuringJob = false;
        int readyEvents = 0;
        var result = session.RunOperator(progress: progress =>
        {
            if (progress.State == "dispak-ready") readyEvents++;
            if (!addedDuringJob && progress.State == "dispak-job" &&
                progress.Phase == NativeOsBootPhase.Operator)
            {
                var jobs = session.Jobs;
                if (jobs.Count == 1 && jobs[0].Started && !jobs[0].Completed)
                {
                    session.EnqueueJob(new NativeOsJobInput("paperTape", tape, 0, "busy-two"));
                    addedDuringJob = true;
                }
            }
        });

        Assert.IsTrue(addedDuringJob, "The first job never exposed a running checkpoint.");
        Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
        Assert.IsTrue(session.PlannerReached, session.ConsoleText);
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.AreEqual(2, session.Jobs.Count);
        Assert.IsTrue(session.Jobs.All(job => job.Started && job.Completed && !job.Failed),
            string.Join("; ", session.Jobs));
        Assert.AreEqual("loading-one", session.Jobs[0].Name);
        Assert.AreEqual("busy-two", session.Jobs[1].Name);
        Assert.IsTrue(session.Jobs[1].StartInstruction >= session.Jobs[0].EndInstruction);
        AssertJobPrintedHello(session, session.Jobs[0]);
        AssertJobPrintedHello(session, session.Jobs[1]);
        Assert.AreEqual(1, readyEvents);
        AssertMediaUnchanged(DispakMediaDirectory, mediaBefore);
    }

    [TestMethod]
    public void DispakInstructionsAndJobCounterAreMonotonicAcrossBudgetedCalls()
    {
        var mediaBefore = HashMedia(DispakMediaDirectory);
        var configuration = LoadDispakConfig();
        string tape = HelloTape();
        var session = NativeOsBootSession.Create(configuration, DispakOptions(budget: 100_000_000, chunk: 10_000));
        session.Prepare();
        var booted = session.RunOperator();
        Assert.IsNull(booted.ErrorMessage, booted.ErrorMessage);
        Assert.IsTrue(session.PlannerReached, session.ConsoleText);
        Assert.AreEqual(NativeOsBootPhase.Planner, session.Phase);
        long previousInstructions = session.Instructions;

        session.EnqueueJob(new NativeOsJobInput("paperTape", tape, 0, "budgeted"));
        int calls = 0;
        while (!session.AllJobsCompleted && calls < 500)
        {
            var result = session.RunOperator(2_000_000);
            Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
            Assert.AreNotEqual(NativeOsBootPhase.Failed, session.Phase);
            Assert.IsTrue(session.Instructions >= previousInstructions,
                $"Instructions went backwards: {previousInstructions} -> {session.Instructions}");
            previousInstructions = session.Instructions;
            calls++;
        }

        Assert.IsTrue(calls > 1, "The job should need more than one budgeted operator call.");
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.IsTrue(session.DispakJobCompleted);
        Assert.IsTrue(session.DispakPrinterCompleted);
        Assert.AreEqual(NativeOsBootPhase.Completed, session.Phase);
        Assert.IsTrue(session.IsLive);
        Assert.IsTrue(session.Jobs[0].Completed && !session.Jobs[0].Failed);
        Assert.IsTrue(session.Jobs[0].EndInstruction >= session.Jobs[0].StartInstruction);
        Assert.IsTrue(session.Instructions >= session.Jobs[0].EndInstruction);
        AssertJobPrintedHello(session, session.Jobs[0]);
        AssertMediaUnchanged(DispakMediaDirectory, mediaBefore);
    }

    [TestMethod]
    public void DispakHardwareModelReachesReadyMarkerSmoke()
    {
        var mediaBefore = HashMedia(DispakMediaDirectory);
        var configuration = LoadDispakConfig();
        var session = NativeOsBootSession.Create(configuration,
            DispakOptions(MachineExecutionModel.Hardware, budget: 60_000_000, chunk: 100_000));
        Assert.AreEqual(MachineExecutionModel.Hardware, session.Machine.ExecutionModel);
        session.Prepare();
        var result = session.RunOperator();

        Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
        Assert.IsTrue(session.PlannerReached, session.ConsoleText);
        Assert.AreEqual(NativeOsBootPhase.Planner, session.Phase);
        Assert.IsTrue(session.IsLive);
        AssertMediaUnchanged(DispakMediaDirectory, mediaBefore);
    }

    [TestMethod]
    public void DubnaAcceptsJobDuringBootBusyAndAfterDrainWithoutReboot()
    {
        var mediaBefore = HashMedia(OsDubnaMediaDirectory);
        var configuration = LoadDubnaMediaConfig();
        Assert.IsTrue(File.Exists(HelloDeckPath), HelloDeckPath);
        string deck = File.ReadAllText(HelloDeckPath);
        var options = new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Functional,
            Speed = ExecutionSpeed.Max,
            InstructionBudget = 150_000_000,
            ChunkInstructions = 100_000,
            PrinterUnits = 1,
        };
        var session = NativeOsBootSession.Create(configuration, options);
        session.Prepare();
        bool addedDuringBoot = false;
        bool addedDuringJob = false;
        var result = session.RunOperator(progress: progress =>
        {
            if (!addedDuringBoot && !session.PlannerReached && progress.State == "catalog")
            {
                session.EnqueueJob(new NativeOsJobInput("card", deck, 0, "boot-one"));
                addedDuringBoot = true;
            }
            else if (!addedDuringJob && progress.Phase == NativeOsBootPhase.CardJob)
            {
                var jobs = session.Jobs;
                if (jobs.Count == 1 && jobs[0].Started && !jobs[0].Completed)
                {
                    session.EnqueueJob(new NativeOsJobInput("card", deck, 0, "busy-two"));
                    addedDuringJob = true;
                }
            }
        });

        Assert.IsTrue(addedDuringBoot, "The boot operator never exposed a catalog checkpoint.");
        Assert.IsTrue(addedDuringJob, "The first card job never exposed a running checkpoint.");
        Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
        Assert.IsTrue(session.PlannerReached, session.ConsoleText);
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.IsTrue(session.CardJobCompleted);
        Assert.AreEqual(2, session.Jobs.Count);
        Assert.IsTrue(session.Jobs.All(job => job.Started && job.Completed && !job.Failed),
            string.Join("; ", session.Jobs));
        Assert.AreEqual("boot-one", session.Jobs[0].Name);
        Assert.AreEqual("busy-two", session.Jobs[1].Name);
        AssertJobPrintedHello(session, session.Jobs[0]);
        AssertJobPrintedHello(session, session.Jobs[1]);
        long instructionsAfterDrain = session.Instructions;
        Assert.AreEqual(1, Regex.Matches(session.ConsoleText, "ПЛАНИРОВЩИК").Count);
        Assert.AreEqual(1, Regex.Matches(session.ConsoleText, "W23").Count);

        session.EnqueueJob(new NativeOsJobInput("card", deck, 0, "after-drain"));
        Assert.IsFalse(session.CardJobCompleted,
            "A queued live card job must not inherit the previous completion flag.");
        var live = session.RunOperator();
        Assert.IsNull(live.ErrorMessage, live.ErrorMessage);
        Assert.IsTrue(session.AllJobsCompleted, string.Join("; ", session.Jobs));
        Assert.IsTrue(session.CardJobCompleted);
        Assert.AreEqual(3, session.Jobs.Count);
        Assert.IsTrue(session.Jobs[2].Completed && !session.Jobs[2].Failed);
        Assert.AreEqual("after-drain", session.Jobs[2].Name);
        Assert.IsTrue(session.Jobs[2].StartInstruction >= session.Jobs[1].EndInstruction);
        Assert.IsTrue(session.Instructions >= instructionsAfterDrain);
        Assert.IsTrue(session.PrinterLines.Count(line =>
            line.Contains("HELLO FROM OS DUBNA", StringComparison.OrdinalIgnoreCase)) >= 6);
        Assert.AreEqual(1, Regex.Matches(session.ConsoleText, "ПЛАНИРОВЩИК").Count);
        Assert.AreEqual(1, Regex.Matches(session.ConsoleText, "W23").Count);
        AssertMediaUnchanged(OsDubnaMediaDirectory, mediaBefore);
    }

    [TestMethod]
    public void ConcurrentEnqueueDuringRunOperatorKeepsJobSnapshotConsistent()
    {
        var configuration = LoadDubnaMediaConfig();
        var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
        {
            ExecutionModel = MachineExecutionModel.Functional,
            Speed = ExecutionSpeed.Max,
            InstructionBudget = 200_000,
            ChunkInstructions = 10_000,
            PrinterUnits = 0,
        });
        session.Prepare();
        const int workers = 8;
        const int perWorker = 25;
        const int total = workers * perWorker;
        using var startGate = new ManualResetEventSlim(false);
        using var allDone = new CountdownEvent(workers);
        var errors = new ConcurrentBag<Exception>();
        var returnedIndices = new ConcurrentBag<int>();
        var tasks = Enumerable.Range(0, workers).Select(worker => Task.Run(() =>
        {
            try
            {
                if (!startGate.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("RunOperator checkpoint was not reached.");
                for (int index = 0; index < perWorker; index++)
                {
                    returnedIndices.Add(session.EnqueueJob(
                        new NativeOsJobInput("card", "HELLO\n``````", 0, $"worker-{worker}-{index}")));
                    var snapshot = session.Jobs;
                    Assert.AreEqual(snapshot.Count, snapshot.Select(job => job.Index).Distinct().Count());
                }
            }
            catch (Exception error)
            {
                errors.Add(error);
            }
            finally
            {
                allDone.Signal();
            }
        })).ToArray();

        bool checkpointEntered = false;
        var result = session.RunOperator(200_000, _ =>
        {
            if (checkpointEntered) return;
            checkpointEntered = true;
            startGate.Set();
            if (!allDone.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Concurrent enqueue tasks did not finish.");
        });
        Assert.IsTrue(Task.WaitAll(tasks, TimeSpan.FromSeconds(30)));
        Assert.IsTrue(checkpointEntered);
        Assert.IsNull(result.ErrorMessage, result.ErrorMessage);
        Assert.AreEqual(0, errors.Count, string.Join(" | ", errors.Select(error => error.ToString())));
        Assert.AreEqual(total, returnedIndices.Count);
        Assert.AreEqual(total, returnedIndices.Distinct().Count());
        var jobs = session.Jobs;
        Assert.AreEqual(total, jobs.Count);
        CollectionAssert.AreEqual(Enumerable.Range(0, total).ToArray(), jobs.Select(job => job.Index).ToArray());
        Assert.AreEqual(total, jobs.Select(job => job.Name).Distinct().Count());
        Assert.IsTrue(jobs.All(job => !job.Started && !job.Completed && !job.Failed));
    }
}
