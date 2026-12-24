using System.Diagnostics;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Session.Hosting;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Protocol;
using Besm6.Session.Sessions;
using Besm6.Tui;

namespace Besm6.Tui.Tests;

[TestClass]
public sealed class TuiLaunchAndQueueTests
{
    private const string TinyJob = "*assem\natx 1234\nstop\n*end file\n";

    [TestMethod]
    public void ScenarioCatalog_ExposesFourScenariosAndKeepsAllLegacyProfiles()
    {
        MachineProfileCatalog catalog = MachineProfileCatalog.Load();
        var scenarios = new TuiLaunchScenarioCatalog(catalog);

        Assert.AreEqual(4, scenarios.Scenarios.Count);
        CollectionAssert.AreEqual(
            new[]
            {
                LaunchScenario.HostedDubna, LaunchScenario.OsDubna,
                LaunchScenario.OsDispak, LaunchScenario.StandaloneMachine,
            },
            scenarios.Scenarios.Select(entry => entry.Scenario).ToArray());
        StringAssert.Contains(scenarios.Scenarios[0].Title, "Программа Дубны");
        Assert.AreEqual("ОС Дубна", scenarios.Scenarios[1].Title);
        Assert.AreEqual("ОС Диспак", scenarios.Scenarios[2].Title);
        Assert.AreEqual("Самостоятельная машина", scenarios.Scenarios[3].Title);
        Assert.AreEqual(LaunchEnvironment.HostedSession, scenarios.Scenarios[0].Environment);
        Assert.AreEqual(LaunchEnvironment.NativeOsSession, scenarios.Scenarios[1].Environment);
        Assert.AreEqual(LaunchOsFamily.Dubna, scenarios.Scenarios[1].OsFamily);
        Assert.AreEqual(LaunchEnvironment.NativeOsSession, scenarios.Scenarios[2].Environment);
        Assert.AreEqual(LaunchOsFamily.Dispak, scenarios.Scenarios[2].OsFamily);
        Assert.AreEqual(LaunchEnvironment.StandaloneMachine, scenarios.Scenarios[3].Environment);
        Assert.IsFalse(scenarios.Scenarios.Any(entry => entry.IsAdvanced));
        Assert.IsTrue(scenarios.Advanced.Count > 0);
        Assert.IsTrue(scenarios.Advanced.All(entry => entry.IsAdvanced));

        var covered = scenarios.AllEntries.Select(entry => entry.ProfileId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (MachineProfile profile in catalog.Profiles)
            Assert.IsTrue(covered.Contains(profile.Id), "Legacy profile is not reachable: " + profile.Id);
        Assert.AreEqual(catalog.Profiles.Count, scenarios.AllEntries.Count);

        // Legacy aliases and IDs resolve to the same entries.
        Assert.IsTrue(scenarios.TryResolveEntry("os-dispak", out TuiLaunchScenarioEntry dispakAlias));
        Assert.AreEqual(scenarios.Scenarios[2].ProfileId, dispakAlias.ProfileId);
        Assert.IsFalse(dispakAlias.IsAdvanced);
        Assert.IsTrue(scenarios.TryResolveEntry("dubna", out TuiLaunchScenarioEntry legacyDubna));
        Assert.IsTrue(legacyDubna.IsAdvanced);
        Assert.AreEqual("dubna", legacyDubna.ProfileId);
        Assert.AreEqual("os-dubna", scenarios.Scenarios[1].ProfileId);
        Assert.IsTrue(scenarios.TryResolveEntry("supervisor-hardware", out _));
        Assert.IsTrue(scenarios.TryResolveEntry("native", out _));
    }

    [TestMethod]
    public void PlanPreview_DefaultHostedShowsEnvironmentModelLimitsAndUnavailableReasons()
    {
        MachineProfileCatalog catalog = MachineProfileCatalog.Load();
        var scenarios = new TuiLaunchScenarioCatalog(catalog);
        TuiLaunchPlanPreview preview = TuiLaunchPlanning.Preview(catalog, new TuiLaunchPlanInput(
            scenarios.DefaultProfileId, null, "max", "full", 20_000_000, 0,
            GuestClock: false, Statistics: false, Jit: false, DecodeMemory: true,
            AutoRefresh: false, KeepOsReady: false));

        Assert.IsTrue(preview.Succeeded, Describe(preview));
        Assert.AreEqual(LaunchScenario.HostedDubna, preview.Plan!.Scenario);
        Assert.AreEqual(LaunchEnvironment.HostedSession, preview.Plan.Environment);
        string text = string.Join('\n', TuiLaunchPlanFormatting.FormatSummary(preview));
        StringAssert.Contains(text, "Hosted-Дубна");
        StringAssert.Contains(text, "функциональная");
        StringAssert.Contains(text, "32K");
        StringAssert.Contains(text, "максимальный");
        StringAssert.Contains(text, "JIT:[/] выключен");
        StringAssert.Contains(text, "команд за запуск: 20000000");
        StringAssert.Contains(text, "время хоста: без лимита");
        StringAssert.Contains(text, "после очереди:[/] не применимо (гостевая ОС не используется)");
        StringAssert.Contains(text, "только для сценариев гостевой ОС");
        StringAssert.Contains(text, "не поддерживается выбранным путём исполнения");
        Assert.IsFalse(text.Contains('✖'), text);
    }

    [TestMethod]
    public void PlanPreview_OsDubnaWithQueuedJobsShowsNativeQueueAndKeepOsReady()
    {
        MachineProfileCatalog catalog = MachineProfileCatalog.Load();
        var scenarios = new TuiLaunchScenarioCatalog(catalog);
        string dubnaProfile = scenarios.Scenarios.Single(entry => entry.Scenario == LaunchScenario.OsDubna).ProfileId;
        TuiLaunchPlanPreview preview = TuiLaunchPlanning.Preview(catalog, new TuiLaunchPlanInput(
            dubnaProfile, null, "max", "full", 1_000_000_000, 0,
            GuestClock: false, Statistics: false, Jit: false, DecodeMemory: false,
            AutoRefresh: false, KeepOsReady: true,
            QueuedJobs: ["hello.dub", "calculation.dub"]));

        Assert.IsTrue(preview.Succeeded, Describe(preview));
        ResolvedLaunchPlan plan = preview.Plan!;
        Assert.AreEqual(LaunchScenario.OsDubna, plan.Scenario);
        Assert.AreEqual(LaunchEnvironment.NativeOsSession, plan.Environment);
        Assert.AreEqual(LaunchOsFamily.Dubna, plan.OsFamily);
        Assert.AreEqual(LaunchAction.LoadOsAndRunQueue, plan.Action);
        Assert.IsTrue(plan.KeepOsReady);
        Assert.AreEqual(2, plan.Resources.Count);

        string text = string.Join('\n', TuiLaunchPlanFormatting.FormatSummary(preview));
        StringAssert.Contains(text, "настоящая гостевая ОС Дубна");
        StringAssert.Contains(text, "функциональная");
        StringAssert.Contains(text, "128K");
        StringAssert.Contains(text, "считыватель перфокарт");
        StringAssert.Contains(text, "бюджет ОС на сеанс: 1000000000");
        StringAssert.Contains(text, "загрузить ОС и выполнить очередь");
        StringAssert.Contains(text, "оставить ОС загруженной");
        StringAssert.Contains(text, "поддерживается: до загрузки, во время загрузки, во время работы, повторно после опустошения");
    }

    [TestMethod]
    public void PlanPreview_NativeDebugWithJitShowsStructuredReasonsInsteadOfSilentSwitch()
    {
        MachineProfileCatalog catalog = MachineProfileCatalog.Load();
        var scenarios = new TuiLaunchScenarioCatalog(catalog);
        string dubnaProfile = scenarios.Scenarios.Single(entry => entry.Scenario == LaunchScenario.OsDubna).ProfileId;
        TuiLaunchPlanPreview preview = TuiLaunchPlanning.Preview(catalog, new TuiLaunchPlanInput(
            dubnaProfile, null, "max", "debug", 1_000_000_000, 0,
            GuestClock: false, Statistics: false, Jit: true, DecodeMemory: false,
            AutoRefresh: false, KeepOsReady: false));

        Assert.IsFalse(preview.Succeeded);
        Assert.IsNull(preview.Plan);
        Assert.IsNotNull(preview.Resolution);
        Assert.IsTrue(preview.Resolution.Errors.Any(issue => issue.Code == LaunchIssueCode.JitRequiresFullMode));
        Assert.IsTrue(preview.Resolution.Errors.Any(issue => issue.Code == LaunchIssueCode.DebugUnsupportedForNativeOs));
        string text = string.Join('\n', TuiLaunchPlanFormatting.FormatSummary(preview));
        StringAssert.Contains(text, "JIT доступен только в полном режиме");
        StringAssert.Contains(text, "отладка недоступна для сценария гостевой ОС");
        StringAssert.Contains(text, "Ошибки плана");
    }

    [TestMethod]
    public void PlanPreview_DispakMachineFileAndMemoryMismatchUseStructuredIssues()
    {
        MachineProfileCatalog catalog = MachineProfileCatalog.Load();
        var examples = new ExampleCatalog();
        Assert.IsTrue(examples.TryGetPath("machines/native-dispak.json", out string dispakPath));
        Assert.IsTrue(examples.TryGetPath("machines/native-dubna-media.json", out string dubnaPath));
        MachineFileParameters dispakFile = TuiMachineFileDescriptor.Describe(MachineJobConfiguration.Load(dispakPath));
        MachineFileParameters dubnaFile = TuiMachineFileDescriptor.Describe(MachineJobConfiguration.Load(dubnaPath));
        Assert.AreEqual(LaunchOsFamily.Dispak, dispakFile.NativeOsFamily);
        Assert.AreEqual(LaunchOsFamily.Dubna, dubnaFile.NativeOsFamily);

        var scenarios = new TuiLaunchScenarioCatalog(catalog);
        string dispakProfile = scenarios.Scenarios.Single(entry => entry.Scenario == LaunchScenario.OsDispak).ProfileId;
        TuiLaunchPlanPreview dispak = TuiLaunchPlanning.Preview(catalog, new TuiLaunchPlanInput(
            dispakProfile, null, "max", "full", 1_000_000_000, 0,
            GuestClock: false, Statistics: false, Jit: false, DecodeMemory: false,
            AutoRefresh: false, KeepOsReady: true, MachineFile: dispakFile));
        Assert.IsTrue(dispak.Succeeded, Describe(dispak));
        Assert.AreEqual(LaunchScenario.OsDispak, dispak.Plan!.Scenario);
        Assert.AreEqual(LaunchOsFamily.Dispak, dispak.Plan.OsFamily);
        Assert.AreEqual(LaunchMemoryConfiguration.Extended512K, dispak.Plan.Machine.Memory);
        Assert.IsTrue(dispak.Plan.Machine.Devices.IncludesPaperTapeReader);
        Assert.IsTrue(dispak.Plan.Machine.Devices.HasBootImage);
        Assert.IsTrue(dispak.Plan.Machine.Devices.HasReadyMarker);
        string text = string.Join('\n', TuiLaunchPlanFormatting.FormatSummary(dispak));
        StringAssert.Contains(text, "настоящая гостевая ОС Диспак");
        StringAssert.Contains(text, "512K");
        StringAssert.Contains(text, "считыватель перфоленты");
        StringAssert.Contains(text, "загрузочный образ");
        StringAssert.Contains(text, "маркер готовности");

        string dubnaProfile = scenarios.Scenarios.Single(entry => entry.Scenario == LaunchScenario.OsDubna).ProfileId;
        TuiLaunchPlanPreview mismatch = TuiLaunchPlanning.Preview(catalog, new TuiLaunchPlanInput(
            dubnaProfile, null, "max", "full", 1_000_000_000, 0,
            GuestClock: false, Statistics: false, Jit: false, DecodeMemory: false,
            AutoRefresh: false, KeepOsReady: false,
            MachineFile: dubnaFile with { MemoryConfiguration = LaunchMemoryConfiguration.Extended512K }));
        Assert.IsFalse(mismatch.Succeeded);
        Assert.IsTrue(mismatch.Resolution!.Errors.Any(issue =>
            issue.Code == LaunchIssueCode.MemoryConfigurationNotSupportedForOs));
        string mismatchText = string.Join('\n', TuiLaunchPlanFormatting.FormatSummary(mismatch));
        StringAssert.Contains(mismatchText, "не поддерживается ОС Dubna");
        StringAssert.Contains(mismatchText, "512K");
    }

    [TestMethod]
    public void SessionQueueStore_FormatsStatusesRevisionReceiptsAndClosedState()
    {
        var store = new TuiSessionStore();
        var jobs = new JobSnapshot[]
        {
            new("job-1", 1, "a", "pending.dub", "a.dub", JobStatus.Pending, null, 0, 0, null, 1),
            new("job-2", 2, "b", "running.dub", "b.dub", JobStatus.Running, 0, 10, 0, null, 2),
            new("job-3", 3, "c", "done.dub", "c.dub", JobStatus.Succeeded, 1, 10, 20, null, 3),
            new("job-4", 4, "d", "failed.dub", "d.dub", JobStatus.Failed, 2, 20, 25, "timeout", 4),
            new("job-5", 5, "e", "removed.dub", "e.dub", JobStatus.Cancelled, null, 0, 0, "Removed", 5),
            new("job-6", 6, "f", "interrupted.dub", "f.dub", JobStatus.Interrupted, 3, 30, 0, "stopped", 6),
        };
        var paused = new SessionSnapshot("session-1", 7, JobQueueState.Paused, false, false, true,
            PendingCount: 1, ActiveCount: 1, SucceededCount: 1, FailedCount: 1, CancelledCount: 1,
            InterruptedCount: 1, jobs);
        store.Apply(new WorkerEvent("queueState", paused));
        store.Apply(new WorkerEvent("queueReceipt", new QueueReceiptData("cmd-1",
            EnqueueJobsStatus.Rejected, null,
            [new QueueIssue(QueueIssueCode.ContentRejected, "bad deck", "Jobs[0].ContentId", "a.dub")])));

        TuiSnapshot captured = store.Capture();
        Assert.IsNotNull(captured.QueueSnapshot);
        Assert.AreEqual(7, captured.QueueSnapshot.Revision);
        Assert.AreEqual(JobQueueState.Paused, captured.QueueSnapshot.QueueState);
        Assert.AreEqual("cmd-1", captured.LastQueueReceipt!.CommandId);
        Assert.AreEqual("bad deck", store.Error);
        string text = string.Join('\n', TuiFormatting.FormatSessionQueue(captured));
        StringAssert.Contains(text, "ревизия");
        StringAssert.Contains(text, "7");
        StringAssert.Contains(text, "приостановлена");
        StringAssert.Contains(text, "pending.dub");
        StringAssert.Contains(text, "ожидает");
        StringAssert.Contains(text, "running.dub");
        StringAssert.Contains(text, "выполняется");
        StringAssert.Contains(text, "done.dub");
        StringAssert.Contains(text, "выполнено");
        StringAssert.Contains(text, "failed.dub");
        StringAssert.Contains(text, "timeout");
        StringAssert.Contains(text, "removed.dub");
        StringAssert.Contains(text, "удалено из очереди");
        StringAssert.Contains(text, "interrupted.dub");
        StringAssert.Contains(text, "прервано");
        StringAssert.Contains(text, "ContentRejected");
        StringAssert.Contains(text, "bad deck");

        var closed = paused with
        {
            Revision = 8,
            QueueState = JobQueueState.Closed,
            IsClosed = true,
            HasLiveJobs = false,
            PendingCount = 0,
            ActiveCount = 0,
        };
        store.Apply(new WorkerEvent("sessionSnapshot", closed));
        TuiSnapshot afterClose = store.Capture();
        Assert.AreEqual(8, afterClose.QueueSnapshot!.Revision);
        Assert.IsTrue(afterClose.QueueSnapshot.IsClosed);
        string closedText = string.Join('\n', TuiFormatting.FormatSessionQueue(afterClose));
        StringAssert.Contains(closedText, "закрыта");
        StringAssert.Contains(closedText, "Сеанс закрыт для новых заданий");
    }

    [TestMethod]
    public void ParsePathList_SplitsMultipleSemicolonSeparatedInputs()
    {
        IReadOnlyList<string> values = TuiFormatting.ParsePathList(" first.dub ; \"second.dub\" \r\n third.dub;; ");
        CollectionAssert.AreEqual(new[] { "first.dub", "second.dub", "third.dub" }, values.ToArray());
        Assert.AreEqual(0, TuiFormatting.ParsePathList("   ").Count);
    }

    [TestMethod]
    public async Task QueueJobs_StagesMultipleTasksBeforeStartInOrder()
    {
        var store = new TuiSessionStore();
        await using var client = new TuiSessionClient(new Config(), store, MachineProfileCatalog.Load());
        string first = Path.Combine(client.SessionDirectory, "first.dub");
        string second = Path.Combine(client.SessionDirectory, "second.dub");
        await File.WriteAllTextAsync(first, TinyJob);
        await File.WriteAllTextAsync(second, TinyJob + "\n");

        await client.QueueJobsAsync([first, second], "os-dubna-card");

        CollectionAssert.AreEqual(new[] { "first.dub", "second.dub" }, store.Capture().Queue);
        string machine = await File.ReadAllTextAsync(Path.Combine(client.SessionDirectory, "machine.json"));
        int firstIndex = machine.IndexOf("first.dub", StringComparison.Ordinal);
        int secondIndex = machine.IndexOf("second.dub", StringComparison.Ordinal);
        Assert.IsTrue(firstIndex >= 0 && secondIndex > firstIndex, machine);
    }

    [TestMethod]
    public async Task QueueExamples_StagesMultipleBundledTasksBeforeStart()
    {
        var store = new TuiSessionStore();
        await using var client = new TuiSessionClient(new Config(), store, MachineProfileCatalog.Load());

        await client.QueueExamplesAsync(["fortran.dub", "decks/hello.dub"], "os-dubna-card");

        string[] queue = store.Capture().Queue;
        Assert.AreEqual(2, queue.Length);
        Assert.AreEqual("fortran.dub", queue[0]);
        StringAssert.EndsWith(queue[1], "hello.dub");
        string machine = await File.ReadAllTextAsync(Path.Combine(client.SessionDirectory, "machine.json"));
        StringAssert.Contains(machine, "fortran.dub");
        StringAssert.Contains(machine, "hello.dub");
    }

    [TestMethod]
    public async Task EnqueueLiveJobs_BeforeNativeOsStart_QueuesPendingJob()
    {
        var store = new TuiSessionStore();
        await using var client = new TuiSessionClient(new Config(), store, MachineProfileCatalog.Load());
        string jobPath = Path.Combine(client.SessionDirectory, "before-start.dub");
        await File.WriteAllTextAsync(jobPath, TinyJob);
        Assert.IsFalse(string.IsNullOrWhiteSpace(client.SessionId));

        QueueReceiptData receipt = await client.EnqueueLiveJobAsync(jobPath);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, receipt.Status);
        Assert.IsNotNull(receipt.Receipt);
        Assert.AreEqual("before-start.dub", receipt.Receipt.Jobs.Single().DisplayName);
        Assert.AreEqual(JobStatus.Pending, receipt.Receipt.Jobs.Single().Status);

        await WaitUntilAsync(() => store.Capture().LastQueueReceipt is not null &&
                                   store.Capture().QueueSnapshot is not null,
            TimeSpan.FromSeconds(5), () => "Queue receipt/state was not delivered to the TUI store.");
        TuiSnapshot snapshot = store.Capture();
        Assert.IsNotNull(snapshot.LastQueueReceipt);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, snapshot.LastQueueReceipt.Status);
        Assert.IsNotNull(snapshot.QueueSnapshot);
        Assert.AreEqual(client.SessionId, snapshot.QueueSnapshot.SessionId);
        Assert.AreEqual(1, snapshot.QueueSnapshot.PendingCount);
        Assert.IsTrue(string.IsNullOrWhiteSpace(store.Error), store.Error);
        string text = string.Join('\n', TuiFormatting.FormatSessionQueue(snapshot));
        StringAssert.Contains(text, "before-start.dub");
    }

    [TestMethod]
    public async Task QueueControlCommands_BeforeNativeOs_UpdateSnapshotsAndReportMissingPending()
    {
        var store = new TuiSessionStore();
        await using var client = new TuiSessionClient(new Config(), store, MachineProfileCatalog.Load());

        await client.PauseQueueAsync();
        await WaitUntilAsync(() => store.Capture().QueueSnapshot?.QueueState == JobQueueState.Paused,
            TimeSpan.FromSeconds(5), () => "Queue was not paused in the TUI store.");
        await client.ResumeQueueAsync();
        await WaitUntilAsync(() => store.Capture().QueueSnapshot?.QueueState == JobQueueState.Running,
            TimeSpan.FromSeconds(5), () => "Queue was not resumed in the TUI store.");
        await client.RequestSessionSnapshotAsync();
        await WaitUntilAsync(() => store.Capture().QueueSnapshot is { Revision: >= 2 } snapshot &&
                                   snapshot.QueueState == JobQueueState.Running,
            TimeSpan.FromSeconds(5), () => "Session snapshot was not delivered to the TUI store.");
        await client.RemovePendingJobAsync("job-missing");
        await WaitUntilAsync(() => store.Error.Contains("job-missing", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5), () => "Missing pending job error was not delivered to the TUI store.");
    }

    private static string Describe(TuiLaunchPlanPreview preview) =>
        preview.InputError ?? string.Join("; ", preview.Resolution?.Issues.Select(issue =>
            issue.Code + "@" + issue.Field) ?? Enumerable.Empty<string>());

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> failure)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed >= timeout) Assert.Fail(failure());
            await Task.Delay(10);
        }
    }
}
