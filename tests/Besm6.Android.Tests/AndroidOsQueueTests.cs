using System.Text;
using Besm6.Android.Services;
using Besm6.Runtime.Loading;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Sessions;

namespace Besm6.Android.Tests;

[TestClass]
public sealed class AndroidOsQueueTests
{
    private const string ValidDeck = """
        *name test
        *fortran
                program hello
                print 1000
                stop
         1000   format('Hello, World!')
                end
        *execute
        *end file
        ``````
        """;

    [TestMethod]
    public async Task DubnaPreloadedJobsRunFifoOnOneBootAndCloseWithoutKeep()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDubna);
        string a = fixture.WriteJob("a.dub", "A");
        string b = fixture.WriteJob("b.dub", "B");
        string originalA = await File.ReadAllTextAsync(a);

        EnqueueJobsResult added = await fixture.Session.AddJobsAsync([a, b]);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, added.Status,
            string.Join("; ", added.Issues.Select(issue => issue.Message)));
        Assert.AreEqual(2, added.Receipt!.JobIds.Count);
        AndroidOsStatus created = fixture.Session.GetStatus();
        Assert.AreEqual(AndroidOsSessionState.Created, created.State);
        Assert.AreEqual(2, created.Queue.PendingCount);
        Assert.AreEqual(0, createCallCount(fixture));

        Task run = fixture.Session.RunAsync();
        AndroidOsStatus stopped = await WaitForStatusAsync(fixture.Session,
            status => status.State == AndroidOsSessionState.Stopped);
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(1, fixture.Factory.Calls);
        Assert.AreEqual(1, fixture.Native.PrepareCount);
        CollectionAssert.AreEqual(new[] { "a.dub", "b.dub" }, fixture.Native.SubmittedNames);
        CollectionAssert.AreEqual(new[] { "card", "card" }, fixture.Native.SubmittedKinds);
        Assert.AreEqual(originalA, fixture.Native.SubmittedTexts[0]);
        Assert.IsTrue(stopped.Queue.IsClosed);
        Assert.AreEqual(2, stopped.Queue.SucceededCount);
        Assert.IsTrue(stopped.Queue.Jobs.All(job => job.Status == JobStatus.Succeeded));
        Assert.AreEqual(1, fixture.Native.DisposeCount);
        Assert.AreEqual(originalA, await File.ReadAllTextAsync(a));
        Assert.IsFalse(Directory.Exists(fixture.SessionDirectory));

        EnqueueJobsResult late = await fixture.Session.AddJobsAsync([a]);
        Assert.AreEqual(EnqueueJobsStatus.Rejected, late.Status);
        Assert.AreEqual(QueueIssueCode.SessionClosed, late.Issues.Single().Code);
        await fixture.Session.DisposeAsync();
    }

    private static int createCallCount(SessionFixture fixture) => fixture.Factory.Calls;

    [TestMethod]
    public async Task DispakJobsAreEncodedAsPaperTapeAndMappedToRuntimeStates()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDispak);
        string a = fixture.WriteJob("a.dub", "ALPHA");
        string b = fixture.WriteJob("b.dub", "BETA");
        string originalA = await File.ReadAllTextAsync(a);
        var output = new List<string>();
        fixture.Session.OutputAppended += (channel, text) =>
        {
            lock (output) output.Add(channel + ":" + text);
        };

        EnqueueJobsResult added = await fixture.Session.AddJobsAsync([a, b]);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, added.Status);
        Task run = fixture.Session.RunAsync();
        AndroidOsStatus stopped = await WaitForStatusAsync(fixture.Session,
            status => status.State == AndroidOsSessionState.Stopped);
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsTrue(fixture.Session.IsDispak);
        Assert.IsTrue(stopped.IsDispak);
        Assert.AreEqual(1, fixture.Native.PrepareCount);
        CollectionAssert.AreEqual(new[] { "paperTape", "paperTape" }, fixture.Native.SubmittedKinds);
        Assert.AreEqual(2, fixture.Native.SubmittedTexts.Count);
        foreach (string payload in fixture.Native.SubmittedTexts)
        {
            StringAssert.StartsWith(payload, "ШИФР 419999");
            StringAssert.Contains(payload, "\u001DЕКОНЕЦ");
        }
        StringAssert.Contains(fixture.Native.SubmittedTexts[0], "*name ALPHA");
        StringAssert.Contains(fixture.Native.SubmittedTexts[1], "*name BETA");
        StringAssert.Contains(originalA, "*name ALPHA");
        Assert.AreEqual(2, stopped.Queue.SucceededCount);
        Assert.IsTrue(stopped.Queue.IsClosed);
        lock (output)
        {
            Assert.IsTrue(output.Any(entry => entry.StartsWith("print:LISTING a.dub", StringComparison.Ordinal)));
            Assert.IsTrue(output.Any(entry => entry.StartsWith("print:LISTING b.dub", StringComparison.Ordinal)));
            Assert.IsTrue(output.Any(entry => entry.StartsWith("terminal:", StringComparison.Ordinal)));
        }
        await fixture.Session.DisposeAsync();
    }

    [TestMethod]
    public async Task JobsAcceptedDuringBootAndBusyAndAfterDrainKeepSameBootedSession()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDubna, keepOsReady: true);
        string a = fixture.WriteJob("a.dub", "A");
        string b = fixture.WriteJob("b.dub", "B");
        string c = fixture.WriteJob("c.dub", "C");
        string d = fixture.WriteJob("d.dub", "D");
        string e = fixture.WriteJob("e.dub", "E");
        fixture.Native.PrepareGate = new ManualResetEventSlim(false);
        fixture.Native.MidJobGate = new ManualResetEventSlim(false);

        Assert.AreEqual(EnqueueJobsStatus.Accepted, (await fixture.Session.AddJobsAsync([a, b])).Status);
        Task run = fixture.Session.RunAsync();
        Assert.IsTrue(fixture.Native.PrepareEntered.Wait(TimeSpan.FromSeconds(5)), "Prepare was not called");
        EnqueueJobsResult duringBoot = await fixture.Session.AddJobsAsync([c]);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, duringBoot.Status);
        fixture.Native.PrepareGate.Set();
        Assert.IsTrue(fixture.Native.MidJobEntered.Wait(TimeSpan.FromSeconds(5)), "RunOperator was not called");

        AndroidOsStatus busy = await WaitForStatusAsync(fixture.Session, status =>
            status.Queue.Jobs.Any(job => job.DisplayName == "a.dub" && job.Status == JobStatus.Running));
        Assert.AreEqual(AndroidOsSessionState.Busy, busy.State);
        EnqueueJobsResult duringBusy = await fixture.Session.AddJobsAsync([d]);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, duringBusy.Status);
        fixture.Native.MidJobGate.Set();

        AndroidOsStatus ready = await WaitForStatusAsync(fixture.Session, status =>
            status.State == AndroidOsSessionState.Ready && status.Queue.PendingCount == 0 &&
            status.Queue.SucceededCount == 4);
        Assert.AreEqual(1, fixture.Factory.Calls);
        Assert.AreEqual(1, fixture.Native.PrepareCount);
        CollectionAssert.AreEqual(new[] { "a.dub", "b.dub", "c.dub", "d.dub" },
            fixture.Native.SubmittedNames);
        Assert.IsTrue(ready.KeepOsReady);

        EnqueueJobsResult afterDrain = await fixture.Session.AddJobsAsync([e]);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, afterDrain.Status);
        AndroidOsStatus readyAgain = await WaitForStatusAsync(fixture.Session, status =>
            status.State == AndroidOsSessionState.Ready && status.Queue.PendingCount == 0 &&
            status.Queue.SucceededCount == 5);
        Assert.AreEqual(1, fixture.Native.PrepareCount);
        Assert.AreEqual(1, fixture.Factory.Calls);
        CollectionAssert.AreEqual(new[] { "a.dub", "b.dub", "c.dub", "d.dub", "e.dub" },
            fixture.Native.SubmittedNames);
        Assert.AreEqual(5, readyAgain.Queue.Jobs.Count(job => job.Status == JobStatus.Succeeded));
        Assert.IsFalse(readyAgain.Queue.IsClosed);

        await fixture.Session.StopAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        AndroidOsStatus stopped = fixture.Session.GetStatus();
        Assert.AreEqual(AndroidOsSessionState.Stopped, stopped.State);
        Assert.IsTrue(stopped.Queue.IsClosed);
        Assert.AreEqual(1, fixture.Native.DisposeCount);
        await fixture.Session.DisposeAsync();
    }

    [TestMethod]
    public async Task PauseDuringActiveJobLetsCurrentFinishAndHoldsNextUntilResume()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDubna);
        string a = fixture.WriteJob("a.dub", "A");
        string b = fixture.WriteJob("b.dub", "B");
        fixture.Native.MidJobGate = new ManualResetEventSlim(false);

        Assert.AreEqual(EnqueueJobsStatus.Accepted, (await fixture.Session.AddJobsAsync([a, b])).Status);
        Task run = fixture.Session.RunAsync();
        Assert.IsTrue(fixture.Native.MidJobEntered.Wait(TimeSpan.FromSeconds(5)));
        await WaitForStatusAsync(fixture.Session, status =>
            status.Queue.Jobs.Any(job => job.DisplayName == "a.dub" && job.Status == JobStatus.Running));

        QueueOperationResult paused = fixture.Session.PauseQueue();
        Assert.AreEqual(QueueOperationStatus.Applied, paused.Status);
        Assert.AreEqual(JobQueueState.Paused, paused.Snapshot.QueueState);
        Assert.IsTrue(fixture.Session.GetSnapshot().Jobs.Any(job =>
            job.DisplayName == "a.dub" && job.Status == JobStatus.Running));
        fixture.Native.MidJobGate.Set();

        AndroidOsStatus holding = await WaitForStatusAsync(fixture.Session, status =>
            status.State == AndroidOsSessionState.Ready && status.Queue.QueueState == JobQueueState.Paused &&
            status.Queue.SucceededCount == 1);
        Assert.AreEqual(1, holding.Queue.PendingCount);
        CollectionAssert.AreEqual(new[] { "a.dub" }, fixture.Native.SubmittedNames);
        Assert.AreEqual(JobStatus.Pending, fixture.Session.GetSnapshot().Jobs
            .Single(job => job.DisplayName == "b.dub").Status);

        QueueOperationResult resumed = fixture.Session.ResumeQueue();
        Assert.AreEqual(QueueOperationStatus.Applied, resumed.Status);
        AndroidOsStatus stopped = await WaitForStatusAsync(fixture.Session,
            status => status.State == AndroidOsSessionState.Stopped);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(new[] { "a.dub", "b.dub" }, fixture.Native.SubmittedNames);
        Assert.AreEqual(2, stopped.Queue.SucceededCount);
        Assert.IsTrue(stopped.Queue.IsClosed);
        await fixture.Session.DisposeAsync();
    }

    [TestMethod]
    public async Task PauseBeforeStartBootsButDoesNotSubmitUntilResume()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDubna);
        string a = fixture.WriteJob("a.dub", "A");
        Assert.AreEqual(EnqueueJobsStatus.Accepted, (await fixture.Session.AddJobsAsync([a])).Status);
        Assert.AreEqual(QueueOperationStatus.Applied, fixture.Session.PauseQueue().Status);

        Task run = fixture.Session.RunAsync();
        AndroidOsStatus holding = await WaitForStatusAsync(fixture.Session, status =>
            status.State == AndroidOsSessionState.Ready && status.Queue.QueueState == JobQueueState.Paused);
        Assert.AreEqual(1, fixture.Native.PrepareCount);
        Assert.AreEqual(1, fixture.Native.RunOperatorCount);
        Assert.AreEqual(0, fixture.Native.SubmittedNames.Count);
        Assert.AreEqual(1, holding.Queue.PendingCount);

        Assert.AreEqual(QueueOperationStatus.Applied, fixture.Session.ResumeQueue().Status);
        AndroidOsStatus stopped = await WaitForStatusAsync(fixture.Session,
            status => status.State == AndroidOsSessionState.Stopped);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(new[] { "a.dub" }, fixture.Native.SubmittedNames);
        Assert.AreEqual(1, stopped.Queue.SucceededCount);
        Assert.AreEqual(1, fixture.Native.PrepareCount);
        await fixture.Session.DisposeAsync();
    }

    [TestMethod]
    public async Task RemovePendingCancelsOnlyPendingAndRejectsActiveJobs()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDubna);
        string a = fixture.WriteJob("a.dub", "A");
        string b = fixture.WriteJob("b.dub", "B");
        fixture.Native.MidJobGate = new ManualResetEventSlim(false);

        EnqueueJobsResult added = await fixture.Session.AddJobsAsync([a, b]);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, added.Status);
        string jobA = added.Receipt!.JobIds[0];
        string jobB = added.Receipt.JobIds[1];
        QueueOperationResult removedB = fixture.Session.RemovePending(jobB);
        Assert.AreEqual(QueueOperationStatus.Applied, removedB.Status);
        CollectionAssert.AreEqual(new[] { jobB }, removedB.RemovedJobIds.ToArray());
        Assert.AreEqual(JobStatus.Cancelled, fixture.Session.GetSnapshot().Jobs
            .Single(job => job.JobId == jobB).Status);

        Task run = fixture.Session.RunAsync();
        Assert.IsTrue(fixture.Native.MidJobEntered.Wait(TimeSpan.FromSeconds(5)));
        await WaitForStatusAsync(fixture.Session, status =>
            status.Queue.Jobs.Any(job => job.JobId == jobA && job.Status == JobStatus.Running));
        QueueOperationResult removeActive = fixture.Session.RemovePending(jobA);
        Assert.AreEqual(QueueOperationStatus.Rejected, removeActive.Status);
        Assert.AreEqual(QueueIssueCode.JobNotPending, removeActive.Issues.Single().Code);
        fixture.Native.MidJobGate.Set();

        AndroidOsStatus stopped = await WaitForStatusAsync(fixture.Session,
            status => status.State == AndroidOsSessionState.Stopped);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(new[] { "a.dub" }, fixture.Native.SubmittedNames);
        Assert.AreEqual(1, stopped.Queue.SucceededCount);
        Assert.AreEqual(1, stopped.Queue.CancelledCount);
        Assert.AreEqual(QueueOperationStatus.Rejected, fixture.Session.RemovePending(jobA).Status);
        await fixture.Session.DisposeAsync();
    }

    [TestMethod]
    public async Task StopInterruptsActiveJobAndCancelsPendingWithoutAutoRetry()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDubna, keepOsReady: true);
        string a = fixture.WriteJob("a.dub", "A");
        string b = fixture.WriteJob("b.dub", "B");
        fixture.Native.MidJobGate = new ManualResetEventSlim(false);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, (await fixture.Session.AddJobsAsync([a, b])).Status);
        Task run = fixture.Session.RunAsync();
        Assert.IsTrue(fixture.Native.MidJobEntered.Wait(TimeSpan.FromSeconds(5)));
        await WaitForStatusAsync(fixture.Session, status =>
            status.Queue.Jobs.Any(job => job.DisplayName == "a.dub" && job.Status == JobStatus.Running));

        Task stop = fixture.Session.StopAsync("Остановлено тестом.");
        Assert.AreEqual(AndroidOsSessionState.Stopping, fixture.Session.State);
        fixture.Native.MidJobGate.Set();
        await stop.WaitAsync(TimeSpan.FromSeconds(10));
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        AndroidOsStatus status = fixture.Session.GetStatus();
        Assert.AreEqual(AndroidOsSessionState.Stopped, status.State);
        Assert.IsTrue(status.Queue.IsClosed);
        Assert.AreEqual(JobStatus.Interrupted, status.Queue.Jobs.Single(job => job.DisplayName == "a.dub").Status);
        Assert.AreEqual(JobStatus.Cancelled, status.Queue.Jobs.Single(job => job.DisplayName == "b.dub").Status);
        CollectionAssert.AreEqual(new[] { "a.dub" }, fixture.Native.SubmittedNames);
        Assert.AreEqual(1, fixture.Native.PrepareCount);
        Assert.AreEqual(1, fixture.Native.DisposeCount);
        Assert.AreEqual(EnqueueJobsStatus.Rejected, (await fixture.Session.AddJobsAsync([b])).Status);
        await fixture.Session.DisposeAsync();
    }

    [TestMethod]
    public async Task JobFailureFailsSessionWithoutRetryAndCancelsPending()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDubna, keepOsReady: true);
        string bad = fixture.WriteJob("bad.dub", "BAD");
        string next = fixture.WriteJob("next.dub", "NEXT");
        fixture.Native.FailingJobs.Add("bad.dub");
        Assert.AreEqual(EnqueueJobsStatus.Accepted, (await fixture.Session.AddJobsAsync([bad, next])).Status);

        Task run = fixture.Session.RunAsync();
        AndroidOsStatus failed = await WaitForStatusAsync(fixture.Session,
            status => status.State == AndroidOsSessionState.Failed);
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        StringAssert.Contains(failed.Error ?? "", "Guest job failed");
        Assert.AreEqual(JobStatus.Failed, failed.Queue.Jobs.Single(job => job.DisplayName == "bad.dub").Status);
        Assert.AreEqual(JobStatus.Cancelled, failed.Queue.Jobs.Single(job => job.DisplayName == "next.dub").Status);
        Assert.IsTrue(failed.Queue.IsClosed);
        Assert.AreEqual(1, fixture.Native.PrepareCount);
        CollectionAssert.AreEqual(new[] { "bad.dub" }, fixture.Native.SubmittedNames);
        Assert.IsTrue(failed.Queue.IsClosed);
        Assert.AreEqual(EnqueueJobsStatus.Rejected, (await fixture.Session.AddJobsAsync([next])).Status);
        await fixture.Session.DisposeAsync();
    }

    [TestMethod]
    public async Task MissingOsImagesFailWithClearImportMessageAndNoHostedFallback()
    {
        foreach (LaunchScenario scenario in new[] { LaunchScenario.OsDubna, LaunchScenario.OsDispak })
        {
            string work = TestWorkspace.NewDirectory("android-os-missing");
            string sessionDir = Path.Combine(work, "session");
            string images = Path.Combine(work, "images");
            Directory.CreateDirectory(images);
            string job = Path.Combine(work, "hello.dub");
            await File.WriteAllTextAsync(job, ValidDeck, new UTF8Encoding(false));
            await using var session = new AndroidOsSession(new AndroidOsSessionOptions
            {
                Scenario = scenario,
                SessionDirectory = sessionDir,
                ImageDirectory = images,
                KeepOsReady = true,
            });
            Assert.AreEqual(EnqueueJobsStatus.Accepted, (await session.AddJobsAsync([job])).Status);
            Task run = session.RunAsync();
            AndroidOsStatus failed = await WaitForStatusAsync(session,
                status => status.State == AndroidOsSessionState.Failed);
            await run.WaitAsync(TimeSpan.FromSeconds(10));

            StringAssert.Contains(failed.Error ?? "", "Не найдены образы");
            StringAssert.Contains(failed.Error ?? "", "Импортируйте");
            if (scenario == LaunchScenario.OsDubna)
                StringAssert.Contains(failed.Error ?? "", "dubdrum1.bin");
            else
                StringAssert.Contains(failed.Error ?? "", "boot_dispak.b6");
            Assert.AreEqual(1, failed.Queue.InterruptedCount + failed.Queue.CancelledCount);
            Assert.IsTrue(failed.Queue.IsClosed);
            Assert.IsFalse(Directory.Exists(sessionDir));
            Assert.AreEqual(EnqueueJobsStatus.Rejected, (await session.AddJobsAsync([job])).Status);
        }
    }

    [TestMethod]
    public async Task CancelDuringPreparationStopsCleanly()
    {
        string work = TestWorkspace.NewDirectory("android-os-cancel");
        string sessionDir = Path.Combine(work, "session");
        string images = Path.Combine(work, "images");
        Directory.CreateDirectory(images);
        var entered = new ManualResetEventSlim(false);
        var factory = new FakeFactory
        {
            Handler = (_, token) =>
            {
                entered.Set();
                var tcs = new TaskCompletionSource<IAndroidNativeOsSession>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() => tcs.TrySetCanceled(token));
                return tcs.Task;
            },
        };
        await using var session = new AndroidOsSession(new AndroidOsSessionOptions
        {
            Scenario = LaunchScenario.OsDubna,
            SessionDirectory = sessionDir,
            ImageDirectory = images,
        }, factory);
        Task run = session.RunAsync();
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
        Task stop = session.StopAsync("Отмена подготовки.");
        await stop.WaitAsync(TimeSpan.FromSeconds(10));
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        AndroidOsStatus status = session.GetStatus();
        Assert.AreEqual(AndroidOsSessionState.Stopped, status.State);
        Assert.IsTrue(status.Queue.IsClosed);
        Assert.IsFalse(Directory.Exists(sessionDir));
        Assert.AreEqual(1, factory.Calls);
    }

    [TestMethod]
    public async Task InvalidBatchIsRejectedAtomicallyAndStagedCopiesAreCleaned()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDispak);
        string good = fixture.WriteJob("good.dub", "GOOD");
        string empty = Path.Combine(fixture.WorkDirectory, "empty.dub");
        await File.WriteAllTextAsync(empty, "``````\n", new UTF8Encoding(false));
        string notDub = Path.Combine(fixture.WorkDirectory, "note.txt");
        await File.WriteAllTextAsync(notDub, "hello", new UTF8Encoding(false));

        EnqueueJobsResult rejected = await fixture.Session.AddJobsAsync([good, empty]);
        Assert.AreEqual(EnqueueJobsStatus.Rejected, rejected.Status);
        Assert.IsTrue(rejected.Issues.Any(issue => issue.Code == QueueIssueCode.ContentRejected));
        Assert.AreEqual(0, fixture.Session.GetSnapshot().Jobs.Count);

        EnqueueJobsResult wrongExtension = await fixture.Session.AddJobsAsync([notDub]);
        Assert.AreEqual(EnqueueJobsStatus.Rejected, wrongExtension.Status);
        Assert.AreEqual(QueueIssueCode.ContentRejected, wrongExtension.Issues.Single().Code);
        Assert.AreEqual(0, fixture.Session.GetSnapshot().Jobs.Count);
        Assert.AreEqual(0, Directory.EnumerateFiles(fixture.SessionDirectory, "*", SearchOption.AllDirectories)
            .Count(path => !path.EndsWith(".json", StringComparison.Ordinal)));

        EnqueueJobsResult accepted = await fixture.Session.AddJobsAsync([good]);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, accepted.Status);
        Assert.AreEqual(1, fixture.Session.GetSnapshot().PendingCount);
        await fixture.Session.DisposeAsync();
    }

    [TestMethod]
    public async Task CommandIdReplayReturnsSameReceiptAndDifferentContentConflicts()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDubna);
        string a = fixture.WriteJob("a.dub", "A");
        string b = fixture.WriteJob("b.dub", "B");

        EnqueueJobsResult first = await fixture.Session.AddJobsAsync([a], commandId: "cmd-1");
        Assert.AreEqual(EnqueueJobsStatus.Accepted, first.Status);
        EnqueueJobsResult replay = await fixture.Session.AddJobsAsync([a], commandId: "cmd-1");
        Assert.AreEqual(EnqueueJobsStatus.Replayed, replay.Status);
        CollectionAssert.AreEqual(first.Receipt!.JobIds.ToArray(), replay.Receipt!.JobIds.ToArray());
        EnqueueJobsResult conflict = await fixture.Session.AddJobsAsync([b], commandId: "cmd-1");
        Assert.AreEqual(EnqueueJobsStatus.Conflict, conflict.Status);
        Assert.AreEqual(QueueIssueCode.CommandConflict, conflict.Issues.Single().Code);
        EnqueueJobsResult second = await fixture.Session.AddJobsAsync([a], commandId: "cmd-2");
        Assert.AreEqual(EnqueueJobsStatus.Accepted, second.Status);
        Assert.AreEqual(2, fixture.Session.GetSnapshot().PendingCount);

        Task run = fixture.Session.RunAsync();
        AndroidOsStatus stopped = await WaitForStatusAsync(fixture.Session,
            status => status.State == AndroidOsSessionState.Stopped);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(new[] { "a.dub", "a.dub" }, fixture.Native.SubmittedNames);
        Assert.AreEqual(2, stopped.Queue.SucceededCount);
        await fixture.Session.DisposeAsync();
    }

    [TestMethod]
    public async Task JobByteQuotaRejectsWholeBatchBeforeLargeStaging()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDubna, maxJobBytes: 400);
        string a = fixture.WriteJob("a.dub", "A");
        string big = fixture.WriteJob("big.dub", "BIG");
        await File.AppendAllTextAsync(big, new string('X', 1000), new UTF8Encoding(false));

        EnqueueJobsResult rejected = await fixture.Session.AddJobsAsync([a, big]);
        Assert.AreEqual(EnqueueJobsStatus.Rejected, rejected.Status);
        Assert.AreEqual(QueueIssueCode.QuotaExceeded, rejected.Issues.Single().Code);
        Assert.AreEqual(0, fixture.Session.GetSnapshot().Jobs.Count);
        Assert.AreEqual(0, Directory.EnumerateFiles(fixture.SessionDirectory, "*", SearchOption.AllDirectories)
            .Count(path => !path.EndsWith(".json", StringComparison.Ordinal)));
        await fixture.Session.DisposeAsync();
    }

    [TestMethod]
    public async Task DisablingKeepOsReadyWhileIdleClosesEmptySession()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDubna, keepOsReady: true);
        Task run = fixture.Session.RunAsync();
        AndroidOsStatus ready = await WaitForStatusAsync(fixture.Session,
            status => status.State == AndroidOsSessionState.Ready);
        Assert.IsTrue(ready.KeepOsReady);
        Assert.AreEqual(1, fixture.Native.PrepareCount);
        fixture.Session.SetKeepOsReady(false);
        AndroidOsStatus stopped = await WaitForStatusAsync(fixture.Session,
            status => status.State == AndroidOsSessionState.Stopped);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsTrue(stopped.Queue.IsClosed);
        Assert.IsFalse(stopped.KeepOsReady);
        Assert.AreEqual(0, stopped.Queue.Jobs.Count);
        await fixture.Session.DisposeAsync();
    }

    [TestMethod]
    public async Task InvalidDubnaDeckIsRejectedByCardValidation()
    {
        using var fixture = new SessionFixture(LaunchScenario.OsDubna);
        string bad = fixture.WriteJob("bad.dub", "BAD");
        await File.WriteAllTextAsync(bad, "*name bad\n*assem\n\u0001stop\n*end file\n``````\n",
            new UTF8Encoding(false));
        EnqueueJobsResult result = await fixture.Session.AddJobsAsync([bad]);
        Assert.AreEqual(EnqueueJobsStatus.Rejected, result.Status);
        Assert.AreEqual(QueueIssueCode.ContentRejected, result.Issues.Single().Code);
        Assert.AreEqual(0, fixture.Session.GetSnapshot().Jobs.Count);
        await fixture.Session.DisposeAsync();
    }

    private static async Task<AndroidOsStatus> WaitForStatusAsync(AndroidOsSession session,
        Func<AndroidOsStatus, bool> predicate, int timeoutSeconds = 10)
    {
        var tcs = new TaskCompletionSource<AndroidOsStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(AndroidOsStatus status)
        {
            bool matched;
            try { matched = predicate(status); }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
                return;
            }
            if (matched) tcs.TrySetResult(status);
        }
        session.StatusChanged += Handler;
        try
        {
            AndroidOsStatus current = session.GetStatus();
            if (predicate(current)) return current;
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
        }
        finally
        {
            session.StatusChanged -= Handler;
        }
    }

    private sealed class SessionFixture : IDisposable
    {
        private readonly List<string> _files = new();

        public SessionFixture(LaunchScenario scenario, bool keepOsReady = false,
            long maxJobBytes = LaunchQuotas.DefaultMaxJobBytes)
        {
            WorkDirectory = TestWorkspace.NewDirectory("android-os-session");
            SessionDirectory = Path.Combine(WorkDirectory, "session");
            ImagesDirectory = Path.Combine(WorkDirectory, "images");
            Directory.CreateDirectory(ImagesDirectory);
            Native = new FakeNativeOsSession { IsDispak = scenario == LaunchScenario.OsDispak };
            Factory = new FakeFactory
            {
                Handler = (_, _) => Task.FromResult<IAndroidNativeOsSession>(Native),
            };
            Session = new AndroidOsSession(new AndroidOsSessionOptions
            {
                Scenario = scenario,
                SessionDirectory = SessionDirectory,
                ImageDirectory = ImagesDirectory,
                KeepOsReady = keepOsReady,
                MaxJobBytes = maxJobBytes,
            }, Factory);
        }

        public string WorkDirectory { get; }
        public string SessionDirectory { get; }
        public string ImagesDirectory { get; }
        public FakeNativeOsSession Native { get; }
        public FakeFactory Factory { get; }
        public AndroidOsSession Session { get; }

        public string WriteJob(string name, string marker)
        {
            string path = Path.Combine(WorkDirectory, name);
            string text = ValidDeck.Replace("*name test", "*name " + marker, StringComparison.Ordinal);
            File.WriteAllText(path, text, new UTF8Encoding(false));
            _files.Add(path);
            return path;
        }

        public void Dispose()
        {
            try { Session.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            catch (Exception) { /* test cleanup */ }
            try { Native.PrepareGate?.Dispose(); Native.MidJobGate?.Dispose(); }
            catch (Exception) { /* test cleanup */ }
            try { Directory.Delete(WorkDirectory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class FakeFactory : IAndroidNativeOsSessionFactory
    {
        private int _calls;

        public Func<AndroidOsSessionOptions, CancellationToken, Task<IAndroidNativeOsSession>> Handler { get; set; } =
            (_, _) => throw new InvalidOperationException("Factory handler is not configured.");

        public int Calls => Volatile.Read(ref _calls);

        public Task<IAndroidNativeOsSession> CreateAsync(AndroidOsSessionOptions options,
            IProgress<AndroidCopyProgress>? mediaProgress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Handler(options, cancellationToken);
        }
    }

    private sealed class FakeJob
    {
        public int Index;
        public string Kind = "";
        public string Name = "";
        public string Text = "";
        public bool Started;
        public bool Completed;
        public bool Failed;
        public long EndInstruction;
        public string? ErrorMessage;
    }

    private sealed class FakeNativeOsSession : IAndroidNativeOsSession
    {
        private readonly object _gate = new();
        private readonly List<FakeJob> _jobs = new();
        private readonly List<string> _printerLines = new();
        private readonly StringBuilder _console = new();
        private long _revision;
        private long _instructions;
        private bool _plannerReached;
        private NativeOsBootPhase _phase = NativeOsBootPhase.Idle;
        private int _disposed;

        public bool IsDispak { get; init; }
        public ManualResetEventSlim PrepareEntered { get; } = new(false);
        public ManualResetEventSlim? PrepareGate { get; set; }
        public ManualResetEventSlim RunEntered { get; } = new(false);
        public ManualResetEventSlim MidJobEntered { get; } = new(false);
        public ManualResetEventSlim? MidJobGate { get; set; }
        public HashSet<string> FailingJobs { get; } = new(StringComparer.Ordinal);
        public List<string> SubmittedKinds { get; } = new();
        public List<string> SubmittedNames { get; } = new();
        public List<string> SubmittedTexts { get; } = new();
        public int PrepareCount;
        public int RunOperatorCount;
        public int DisposeCount;

        public bool PlannerReached { get { lock (_gate) return _plannerReached; } }
        public NativeOsBootPhase Phase { get { lock (_gate) return _phase; } }
        public long Instructions => Interlocked.Read(ref _instructions);
        public long JobsRevision => Interlocked.Read(ref _revision);
        public bool AllJobsCompleted { get { lock (_gate) return _jobs.All(job => job.Completed); } }
        public IReadOnlyList<NativeOsJobResult> Jobs
        {
            get
            {
                lock (_gate)
                {
                    return _jobs.Select(job => new NativeOsJobResult(job.Index, job.Kind, job.Name,
                        job.Started, job.Completed, job.Failed, 0, job.EndInstruction,
                        0, 0, job.ErrorMessage)).ToArray();
                }
            }
        }
        public IReadOnlyList<string> PrinterLines { get { lock (_gate) return _printerLines.ToArray(); } }
        public string ConsoleText { get { lock (_gate) return _console.ToString(); } }
        public bool RunDispakJob
        {
            get { lock (_gate) return IsDispak && _jobs.Any(job => job.Kind == "paperTape"); }
        }
        public bool DispakJobCompleted
        {
            get
            {
                lock (_gate)
                {
                    return IsDispak && _jobs.Count > 0 &&
                           _jobs.Where(job => job.Kind == "paperTape").All(job => job.Completed);
                }
            }
        }
        public bool DispakPrinterCompleted => DispakJobCompleted;

        public IReadOnlyList<NativeOsBootStep> Prepare()
        {
            Interlocked.Increment(ref PrepareCount);
            PrepareEntered.Set();
            PrepareGate?.Wait();
            lock (_gate)
            {
                _plannerReached = true;
                _phase = NativeOsBootPhase.Operator;
            }
            return [];
        }

        public LoadResult RunOperator(long instructionBudget = 0, Action<NativeOsBootProgress>? progress = null)
        {
            Interlocked.Increment(ref RunOperatorCount);
            RunEntered.Set();
            FakeJob? job;
            lock (_gate)
            {
                job = _jobs.FirstOrDefault(entry => !entry.Started && !entry.Completed && !entry.Failed);
                if (job is not null)
                {
                    job.Started = true;
                    Interlocked.Increment(ref _revision);
                }
            }
            if (job is null)
            {
                long idle = Instructions;
                lock (_gate)
                {
                    _plannerReached = true;
                    _phase = NativeOsBootPhase.Planner;
                }
                progress?.Invoke(new NativeOsBootProgress(NativeOsBootPhase.Planner, idle, "planner"));
                return LoadResult.Halt(0, idle);
            }
            long instructions = Interlocked.Add(ref _instructions, 100);
            progress?.Invoke(new NativeOsBootProgress(NativeOsBootPhase.CardJob, instructions, "job"));
            MidJobEntered.Set();
            MidJobGate?.Wait();
            bool fail = FailingJobs.Contains(job.Name);
            NativeOsBootPhase phase;
            lock (_gate)
            {
                job.Completed = !fail;
                job.Failed = fail;
                job.EndInstruction = instructions;
                job.ErrorMessage = fail ? "Guest job failed" : null;
                _plannerReached = true;
                _phase = fail ? NativeOsBootPhase.Failed : NativeOsBootPhase.Planner;
                phase = _phase;
                if (!fail)
                {
                    _printerLines.Add("LISTING " + job.Name + Environment.NewLine);
                    _console.Append("JOB ").Append(job.Name).Append('\n');
                }
                Interlocked.Increment(ref _revision);
            }
            progress?.Invoke(new NativeOsBootProgress(phase, instructions, fail ? "failed" : "completed"));
            return fail
                ? LoadResult.Failed("Guest job failed", 0, instructions)
                : LoadResult.Halt(0, instructions);
        }

        public int EnqueueJob(NativeOsJobInput job)
        {
            ArgumentNullException.ThrowIfNull(job);
            if (IsDispak && job.Kind != "paperTape")
                throw new ArgumentException("DISPAK native jobs must have kind 'paperTape'.");
            if (!IsDispak && job.Kind != "card")
                throw new ArgumentException("OS Dubna native jobs must have kind 'card'.");
            lock (_gate)
            {
                int index = _jobs.Count;
                _jobs.Add(new FakeJob
                {
                    Index = index,
                    Kind = job.Kind,
                    Name = job.Name ?? "",
                    Text = job.Text,
                });
                Interlocked.Increment(ref _revision);
                SubmittedKinds.Add(job.Kind);
                SubmittedNames.Add(job.Name ?? "");
                SubmittedTexts.Add(job.Text);
                return index;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposed) == 1) Interlocked.Increment(ref DisposeCount);
        }
    }
}
