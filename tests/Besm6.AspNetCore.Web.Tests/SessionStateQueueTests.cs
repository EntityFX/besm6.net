using System.Text;
using System.Text.Json;
using Besm6.AspNetCore.Web.Hosting;
using Besm6.AspNetCore.Web.Protocol;
using Besm6.AspNetCore.Web.Sessions;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Protocol;
using Besm6.Session.Sessions;

namespace Besm6.AspNetCore.Web.Tests;

[TestClass]
public sealed class SessionStateQueueTests
{
    private static readonly byte[] Deck = Encoding.UTF8.GetBytes("*assem\natx 1234\nstop\n*end file\n");

    private sealed class FakeWorker : IWorkerChannel
    {
        public List<WorkerCommand> Commands { get; } = new();
        public Action<WorkerCommand>? OnSend { get; set; }

        public Task SendAsync(WorkerCommand command)
        {
            Commands.Add(command);
            OnSend?.Invoke(command);
            return Task.CompletedTask;
        }
    }

    private static SessionState CreateState(FakeWorker worker, string name, out string directory,
        HostQuotaPolicy? quotas = null)
    {
        directory = TestWorkspace.NewPath(name);
        Directory.CreateDirectory(directory);
        return new SessionState(Guid.NewGuid().ToString("N"), directory, worker, quotas);
    }

    private static async Task RemoveDirectoryAsync(string directory)
    {
        for (int attempt = 0; attempt < 10 && Directory.Exists(directory); attempt++)
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) when (attempt < 9) { await Task.Delay(25); }
            catch (UnauthorizedAccessException) when (attempt < 9) { await Task.Delay(25); }
        }
    }

    private static WebActiveLaunch ActiveOs() => new("OsDubna", "os-dubna", "NativeOsSession", "NativeOsBoot",
        "Dubna", true, true, "Full", "Max", false, "NativeOsDubnaFunctional", "Functional", "Dubna128K",
        false, false);

    private static SessionSnapshot WorkerSnapshot(string workerSessionId, long revision, JobQueueState queueState,
        params JobSnapshot[] jobs) =>
        new(workerSessionId, revision, queueState, false, queueState == JobQueueState.Closed, jobs.Length > 0,
            jobs.Count(job => job.Status == JobStatus.Pending),
            jobs.Count(job => job.Status is JobStatus.Submitted or JobStatus.Running or JobStatus.DrainingOutput),
            jobs.Count(job => job.Status == JobStatus.Succeeded),
            jobs.Count(job => job.Status == JobStatus.Failed),
            jobs.Count(job => job.Status == JobStatus.Cancelled),
            jobs.Count(job => job.Status == JobStatus.Interrupted),
            jobs);

    private static JobSnapshot WorkerJob(string jobId, long order, string clientId, string name, JobStatus status,
        long revision) => new(jobId, order, clientId, name, "media.bin", status, null, 0, 0, null, revision);

    [TestMethod]
    public async Task PreStartQueueAcceptsOrderedBatchStagesContentAndKeepsSessionOwnership()
    {
        var worker = new FakeWorker();
        SessionState state = CreateState(worker, "prestart", out string directory);
        try
        {
            WebQueueSubmission result = await state.QueueJobsAsync(
            [
                new WebJobUpload("first.dub", Deck, "client-a"),
                new WebJobUpload("second.dub", Deck, "client-b"),
            ], "cmd-batch");

            Assert.IsTrue(result.Succeeded);
            Assert.IsFalse(result.RoutedToWorker);
            Assert.AreEqual(EnqueueJobsStatus.Accepted, result.Status);
            Assert.AreEqual("cmd-batch", result.CommandId);
            Assert.AreEqual(0, worker.Commands.Count, "Pre-start queue must not send worker commands yet.");
            Assert.AreEqual(state.Id, result.Snapshot.SessionId);
            Assert.AreEqual(2, result.Snapshot.PendingCount);
            CollectionAssert.AreEqual(new[] { "first.dub", "second.dub" },
                result.Snapshot.Jobs.Select(job => job.DisplayName).ToArray());
            CollectionAssert.AreEqual(new[] { "client-a", "client-b" },
                result.Snapshot.Jobs.Select(job => job.ClientJobId).ToArray());
            Assert.IsTrue(result.Snapshot.Jobs.Zip(result.Snapshot.Jobs.Skip(1), (left, right) => left.Order < right.Order)
                .All(value => value));
            foreach (JobSnapshot job in result.Snapshot.Jobs)
                Assert.IsTrue(File.Exists(Path.Combine(state.Directory, job.ContentId)), job.ContentId);

            WebQueueSubmission replay = await state.QueueJobsAsync(
            [
                new WebJobUpload("first.dub", Deck, "client-a"),
                new WebJobUpload("second.dub", Deck, "client-b"),
            ], "cmd-batch");
            Assert.AreEqual(EnqueueJobsStatus.Replayed, replay.Status);
            Assert.IsTrue(replay.Succeeded);
            Assert.AreEqual(result.Receipt!.Revision, replay.Receipt!.Revision);
            Assert.AreEqual(2, state.QueueSnapshot.Jobs.Count);
            Assert.AreEqual(2, Directory.GetFiles(state.Directory, "media-*.bin").Length,
                "Replayed command must not leave duplicate staged files.");

            WebQueueSubmission conflict = await state.QueueJobsAsync([new WebJobUpload("first.dub", Deck, "client-c")],
                "cmd-batch");
            Assert.AreEqual(EnqueueJobsStatus.Conflict, conflict.Status);
            Assert.IsFalse(conflict.Succeeded);
            Assert.AreEqual(QueueIssueCode.CommandConflict, conflict.Issues.Single().Code);
            Assert.AreEqual(2, state.QueueSnapshot.Jobs.Count);
        }
        finally { await RemoveDirectoryAsync(directory); }
    }

    [TestMethod]
    public async Task PreStartQueueRejectsQuotasAndInvalidBatchesAtomically()
    {
        var worker = new FakeWorker();
        SessionState state = CreateState(worker, "quota", out string directory, new HostQuotaPolicy(MaxPendingJobs: 2));
        try
        {
            WebQueueSubmission accepted = await state.QueueJobsAsync(
            [
                new WebJobUpload("one.dub", Deck, "a"),
                new WebJobUpload("two.dub", Deck, "b"),
            ]);
            Assert.IsTrue(accepted.Succeeded);

            WebQueueSubmission overQuota = await state.QueueJobsAsync([new WebJobUpload("three.dub", Deck, "c")]);
            Assert.AreEqual(EnqueueJobsStatus.Rejected, overQuota.Status);
            Assert.AreEqual(QueueIssueCode.QuotaExceeded, overQuota.Issues.Single().Code);
            Assert.AreEqual(2, state.QueueSnapshot.Jobs.Count);
            Assert.AreEqual(2, Directory.GetFiles(state.Directory, "media-*.bin").Length,
                "Rejected quota batch must roll back staged content.");

            WebQueueSubmission invalid = await state.QueueJobsAsync(
            [
                new WebJobUpload("valid.dub", Deck, "d"),
                new WebJobUpload("../escape.dub", Deck, "e"),
            ]);
            Assert.AreEqual(EnqueueJobsStatus.Rejected, invalid.Status);
            Assert.AreEqual(QueueIssueCode.InvalidRequest, invalid.Issues.Single().Code);
            Assert.AreEqual(2, state.QueueSnapshot.Jobs.Count);
            Assert.AreEqual(2, Directory.GetFiles(state.Directory, "media-*.bin").Length);

            WebQueueSubmission wrongExtension = await state.QueueJobsAsync([new WebJobUpload("job.txt", Deck)]);
            Assert.AreEqual(EnqueueJobsStatus.Rejected, wrongExtension.Status);
            Assert.AreEqual(QueueIssueCode.InvalidRequest, wrongExtension.Issues.Single().Code);
        }
        finally { await RemoveDirectoryAsync(directory); }
    }

    [TestMethod]
    public async Task PreStartPauseResumeAndRemovePendingKeepStateAndDeleteOnlyPendingContent()
    {
        var worker = new FakeWorker();
        SessionState state = CreateState(worker, "control", out string directory);
        try
        {
            WebQueueSubmission queued = await state.QueueJobsAsync(
            [
                new WebJobUpload("one.dub", Deck, "one"),
                new WebJobUpload("two.dub", Deck, "two"),
            ]);
            string firstId = queued.Snapshot.Jobs[0].JobId;
            string firstContent = queued.Snapshot.Jobs[0].ContentId;
            string secondId = queued.Snapshot.Jobs[1].JobId;

            WebQueueOperation paused = await state.PauseQueueAsync();
            Assert.IsFalse(paused.RoutedToWorker);
            Assert.IsTrue(paused.Succeeded);
            Assert.AreEqual(JobQueueState.Paused, paused.Snapshot.QueueState);
            Assert.AreEqual(JobQueueState.Paused, state.QueueSnapshot.QueueState);

            WebQueueOperation resumed = await state.ResumeQueueAsync();
            Assert.AreEqual(JobQueueState.Running, resumed.Snapshot.QueueState);

            WebQueueOperation removed = await state.RemovePendingAsync(firstId);
            Assert.IsTrue(removed.Succeeded);
            CollectionAssert.AreEqual(new[] { firstId }, removed.Snapshot.Jobs
                .Where(job => job.Status == JobStatus.Cancelled).Select(job => job.JobId).ToArray());
            Assert.IsFalse(File.Exists(Path.Combine(state.Directory, firstContent)),
                "Removing pending job must release its staged file.");
            Assert.IsTrue(File.Exists(Path.Combine(state.Directory,
                removed.Snapshot.Jobs.Single(job => job.JobId == secondId).ContentId)));

            WebQueueOperation secondRemove = await state.RemovePendingAsync(firstId);
            Assert.IsFalse(secondRemove.Succeeded);
            Assert.AreEqual(QueueIssueCode.JobNotPending, secondRemove.Issues.Single().Code);
            Assert.AreEqual(0, worker.Commands.Count);
        }
        finally { await RemoveDirectoryAsync(directory); }
    }

    [TestMethod]
    public async Task StartingNativeOsFlushesPreStartQueueAsOneOrderedWorkerBatch()
    {
        var worker = new FakeWorker();
        SessionState state = CreateState(worker, "flush", out string directory);
        try
        {
            WebQueueSubmission queued = await state.QueueJobsAsync(
            [
                new WebJobUpload("one.dub", Deck, "one"),
                new WebJobUpload("two.dub", Deck, "two"),
            ], "cmd-pre");
            var start = new WorkerCommand("start", JobPath: Path.Combine(state.Directory, "job.dub"),
                Mode: "full", MachineModel: "os-boot", KeepOsReady: true);
            await state.StartAsync(start, isNativeOs: true, ActiveOs());

            Assert.AreEqual(2, worker.Commands.Count);
            Assert.AreEqual("start", worker.Commands[0].Type);
            WorkerCommand flush = worker.Commands[1];
            Assert.AreEqual("enqueueJobs", flush.Type);
            Assert.IsNotNull(flush.CommandId);
            StringAssert.StartsWith(flush.CommandId!, "start-");
            Assert.IsNull(flush.SessionId, "Worker session id is not known before the first worker snapshot.");
            Assert.IsNotNull(flush.Jobs);
            CollectionAssert.AreEqual(new[] { "one", "two" },
                flush.Jobs!.Select(job => job.ClientJobId).ToArray());
            CollectionAssert.AreEqual(new[] { "one.dub", "two.dub" },
                flush.Jobs.Select(job => job.DisplayName).ToArray());
            CollectionAssert.AreEqual(queued.Snapshot.Jobs.Select(job => job.ContentId).ToArray(),
                flush.Jobs.Select(job => job.ContentId).ToArray());

            // The worker confirms the flushed batch and publishes its own snapshot.
            state.Observe(new WorkerEvent("queueReceipt", new QueueReceiptData(flush.CommandId!,
                EnqueueJobsStatus.Accepted,
                new QueueReceipt("worker-session", flush.CommandId!, ["job-1", "job-2"],
                    [WorkerJob("job-1", 1, "one", "one.dub", JobStatus.Pending, 1)],
                    1, JobQueueState.Running), [])));
            JobSnapshot[] workerJobs =
            [
                WorkerJob("job-1", 1, "one", "one.dub", JobStatus.Pending, 1),
                WorkerJob("job-2", 2, "two", "two.dub", JobStatus.Pending, 1),
            ];
            state.Observe(new WorkerEvent("queueState",
                WorkerSnapshot("worker-session", 1, JobQueueState.Running, workerJobs)));

            Assert.IsTrue(state.IsLiveQueueRoute);
            Assert.AreEqual("worker-session", state.WorkerSessionId);
            Assert.AreEqual(2, state.QueueSnapshot.PendingCount);

            worker.OnSend = command =>
            {
                if (command.Type != "enqueueJobs") return;
                QueueReceiptData receipt = new(command.CommandId!, EnqueueJobsStatus.Accepted,
                    new QueueReceipt("worker-session", command.CommandId!, ["job-3"],
                        [WorkerJob("job-3", 3, "three", "three.dub", JobStatus.Pending, 2)], 2,
                        JobQueueState.Running), []);
                state.Observe(new WorkerEvent("queueReceipt", receipt));
                state.Observe(new WorkerEvent("queueState", WorkerSnapshot("worker-session", 2,
                    JobQueueState.Running, [.. workerJobs, WorkerJob("job-3", 3, "three", "three.dub",
                        JobStatus.Pending, 2)])));
            };
            WebQueueSubmission live = await state.QueueJobsAsync([new WebJobUpload("three.dub", Deck, "three")],
                "cmd-live");
            Assert.IsTrue(live.Succeeded);
            Assert.IsTrue(live.RoutedToWorker);
            Assert.AreEqual("worker-session", worker.Commands[^1].SessionId);
            Assert.AreEqual("cmd-live", worker.Commands[^1].CommandId);
            Assert.AreEqual("three", worker.Commands[^1].Jobs!.Single().ClientJobId);
            Assert.AreEqual(3, live.Snapshot.PendingCount);
        }
        finally { await RemoveDirectoryAsync(directory); }
    }

    [TestMethod]
    public async Task LiveQueueRoutesControlCommandsWithWorkerSessionIdAndSurfacesRejections()
    {
        var worker = new FakeWorker();
        SessionState state = CreateState(worker, "live", out string directory);
        try
        {
            await state.StartAsync(new WorkerCommand("start"), isNativeOs: true, ActiveOs());
            worker.Commands.Clear();
            JobSnapshot[] jobs = [WorkerJob("job-1", 1, "one", "one.dub", JobStatus.Pending, 1)];
            state.Observe(new WorkerEvent("queueState", WorkerSnapshot("worker-1", 1, JobQueueState.Running, jobs)));

            WebQueueOperation pause = await state.PauseQueueAsync();
            Assert.IsTrue(pause.RoutedToWorker);
            Assert.AreEqual("pauseQueue", worker.Commands[^1].Type);
            Assert.AreEqual("worker-1", worker.Commands[^1].SessionId);
            await state.ResumeQueueAsync();
            Assert.AreEqual("resumeQueue", worker.Commands[^1].Type);
            await state.RemovePendingAsync("job-1");
            Assert.AreEqual("removePending", worker.Commands[^1].Type);
            Assert.AreEqual("job-1", worker.Commands[^1].JobId);
            Assert.AreEqual("worker-1", worker.Commands[^1].SessionId);
            await state.RequestSnapshotAsync();
            Assert.AreEqual("sessionSnapshot", worker.Commands[^1].Type);

            int mediaBefore = Directory.GetFiles(state.Directory, "media-*.bin").Length;
            worker.OnSend = command =>
            {
                if (command.Type != "enqueueJobs") return;
                QueueIssue issue = new(QueueIssueCode.QuotaExceeded, "The pending job quota of 1 would be exceeded.",
                    "Jobs", "two", new Dictionary<string, string> { ["limit"] = "1", ["actual"] = "2" });
                state.Observe(new WorkerEvent("queueReceipt", new QueueReceiptData(command.CommandId!,
                    EnqueueJobsStatus.Rejected, null, [issue])));
            };
            WebQueueSubmission rejected = await state.QueueJobsAsync([new WebJobUpload("two.dub", Deck, "two")],
                "cmd-reject");
            Assert.IsFalse(rejected.Succeeded);
            Assert.IsTrue(rejected.RoutedToWorker);
            Assert.AreEqual(EnqueueJobsStatus.Rejected, rejected.Status);
            Assert.AreEqual(QueueIssueCode.QuotaExceeded, rejected.Issues.Single().Code);
            Assert.AreEqual(mediaBefore, Directory.GetFiles(state.Directory, "media-*.bin").Length,
                "Rejected live enqueue must roll back staged content.");
            Assert.IsNotNull(state.LastReceipt);
            Assert.AreEqual("cmd-reject", state.LastReceipt!.CommandId);
            Assert.AreEqual(QueueIssueCode.QuotaExceeded, state.LastReceiptIssues.Single().Code);
        }
        finally { await RemoveDirectoryAsync(directory); }
    }

    [TestMethod]
    public async Task ObserveTracksReceiptsSnapshotsNativeJobsAndWireJsonElements()
    {
        var worker = new FakeWorker();
        SessionState state = CreateState(worker, "observe", out string directory);
        try
        {
            await state.StartAsync(new WorkerCommand("start"), isNativeOs: true, ActiveOs());
            state.Observe(new WorkerEvent("state",
                JsonSerializer.SerializeToElement(new StateData("Running"), WorkerJson.Options)));
            state.Observe(new WorkerEvent("peripherals", JsonSerializer.SerializeToElement(new PeripheralProfileData(
                "os-boot", [], [], [], [], [0], [0], [], [], false, false, false, true), WorkerJson.Options)));
            Assert.AreEqual("Running", state.State);
            Assert.IsTrue(state.NativeOsRunning);
            Assert.IsTrue(state.CanQueueLive);

            JobSnapshot[] jobs = [WorkerJob("job-1", 1, "one", "one.dub", JobStatus.Running, 2)];
            QueueReceipt receipt = new("worker-7", "cmd-7", ["job-1"], jobs, 2, JobQueueState.Running);
            state.Observe(new WorkerEvent("queueReceipt", JsonSerializer.SerializeToElement(
                new QueueReceiptData("cmd-7", EnqueueJobsStatus.Accepted, receipt, []), WorkerJson.Options)));
            Assert.AreEqual("worker-7", state.WorkerSessionId);
            Assert.AreEqual("cmd-7", state.LastReceipt!.CommandId);
            Assert.AreEqual(0, state.LastReceiptIssues.Count);

            SessionSnapshot snapshot = WorkerSnapshot("worker-7", 3, JobQueueState.Paused, jobs);
            state.Observe(new WorkerEvent("queueState",
                JsonSerializer.SerializeToElement(snapshot, WorkerJson.Options)));
            Assert.AreEqual(3, state.QueueRevision);
            Assert.AreEqual(JobQueueState.Paused, state.QueueSnapshot.QueueState);
            Assert.AreEqual(JobStatus.Running, state.QueueSnapshot.Jobs.Single().Status);

            SessionSnapshot snapshot2 = WorkerSnapshot("worker-7", 4, JobQueueState.Running, jobs);
            state.Observe(new WorkerEvent("sessionSnapshot",
                JsonSerializer.SerializeToElement(snapshot2, WorkerJson.Options)));
            Assert.AreEqual(4, state.QueueRevision);

            NativeJobData[] native =
            [
                new(0, "card", "one.dub", Started: true, Completed: false, Failed: false, 0, 0, null),
            ];
            state.Observe(new WorkerEvent("nativeOsJobs",
                JsonSerializer.SerializeToElement(native, WorkerJson.Options)));
            Assert.AreEqual(1, state.NativeJobs.Count);
            Assert.AreEqual("one.dub", state.NativeJobs[0].Name);

            state.Observe(new WorkerEvent("reset", null));
            Assert.AreEqual("Idle", state.State);
            Assert.IsFalse(state.NativeOsRunning);
            Assert.IsFalse(state.IsLiveQueueRoute);
            Assert.AreEqual(0, state.NativeJobs.Count);
            Assert.IsNull(state.ActiveLaunch);
        }
        finally { await RemoveDirectoryAsync(directory); }
    }

    [TestMethod]
    public async Task RejectedPreStartFlushKeepsQueueOwnershipAndAllowsFixingPendingJobs()
    {
        var worker = new FakeWorker();
        SessionState state = CreateState(worker, "flush-reject", out string directory);
        try
        {
            WebQueueSubmission queued = await state.QueueJobsAsync([new WebJobUpload("bad.dub", Deck, "bad")]);
            string jobId = queued.Snapshot.Jobs.Single().JobId;
            await state.StartAsync(new WorkerCommand("start"), isNativeOs: true, ActiveOs());
            WorkerCommand flush = worker.Commands.Single(command => command.Type == "enqueueJobs");
            // The worker publishes an empty state before processing the flush batch.
            state.Observe(new WorkerEvent("queueState",
                WorkerSnapshot("worker-session", 0, JobQueueState.Running)));
            Assert.AreEqual("bad.dub", state.QueueSnapshot.Jobs.Single().DisplayName);

            QueueIssue issue = new(QueueIssueCode.ContentRejected, "The .dub deck cannot be punched for OS Dubna.");
            state.Observe(new WorkerEvent("queueReceipt", new QueueReceiptData(flush.CommandId!,
                EnqueueJobsStatus.Rejected, null, [issue])));

            Assert.IsFalse(state.IsLiveQueueRoute);
            Assert.AreEqual(1, state.QueueSnapshot.PendingCount);
            Assert.AreEqual("bad.dub", state.QueueSnapshot.Jobs.Single().DisplayName);
            WebQueueOperation removed = await state.RemovePendingAsync(jobId);
            Assert.IsTrue(removed.Succeeded);
            Assert.IsFalse(removed.RoutedToWorker);
            Assert.AreEqual(JobStatus.Cancelled, removed.Snapshot.Jobs.Single().Status);
        }
        finally { await RemoveDirectoryAsync(directory); }
    }

    [TestMethod]
    public async Task LateLiveSubmissionToClosedQueueIsExplicitlyRejected()
    {
        var worker = new FakeWorker();
        SessionState state = CreateState(worker, "closed", out string directory);
        try
        {
            await state.StartAsync(new WorkerCommand("start"), isNativeOs: true, ActiveOs());
            state.Observe(new WorkerEvent("queueState",
                WorkerSnapshot("worker-session", 2, JobQueueState.Closed,
                    WorkerJob("job-1", 1, "one", "one.dub", JobStatus.Succeeded, 2))));
            Assert.IsTrue(state.IsLiveQueueRoute);
            worker.OnSend = command =>
            {
                if (command.Type != "enqueueJobs") return;
                QueueIssue closed = new(QueueIssueCode.SessionClosed,
                    "The session is closed and cannot accept jobs.", "session");
                state.Observe(new WorkerEvent("queueReceipt", new QueueReceiptData(command.CommandId!,
                    EnqueueJobsStatus.Rejected, null, [closed])));
            };
            WebQueueSubmission late = await state.QueueJobsAsync([new WebJobUpload("late.dub", Deck, "late")]);
            Assert.IsTrue(late.RoutedToWorker);
            Assert.IsFalse(late.Succeeded);
            Assert.AreEqual(EnqueueJobsStatus.Rejected, late.Status);
            Assert.AreEqual(QueueIssueCode.SessionClosed, late.Issues.Single().Code);
            Assert.AreEqual(0, Directory.GetFiles(state.Directory, "media-*.bin").Length,
                "Rejected late submission must not leave staged content.");
        }
        finally { await RemoveDirectoryAsync(directory); }
    }

    [TestMethod]
    public async Task TwoSessionsKeepQueuesAndSnapshotsIsolated()
    {
        var firstWorker = new FakeWorker();
        var secondWorker = new FakeWorker();
        SessionState first = CreateState(firstWorker, "session-one", out string firstDirectory);
        SessionState second = CreateState(secondWorker, "session-two", out string secondDirectory);
        try
        {
            WebQueueSubmission firstResult = await first.QueueJobsAsync([new WebJobUpload("first.dub", Deck, "first")]);
            WebQueueSubmission secondResult = await second.QueueJobsAsync([new WebJobUpload("second.dub", Deck, "second")]);
            Assert.IsTrue(firstResult.Succeeded);
            Assert.IsTrue(secondResult.Succeeded);
            Assert.AreNotEqual(first.Id, second.Id);
            Assert.AreEqual("first.dub", first.QueueSnapshot.Jobs.Single().DisplayName);
            Assert.AreEqual("second.dub", second.QueueSnapshot.Jobs.Single().DisplayName);
            Assert.AreEqual(1, first.QueueSnapshot.PendingCount);
            Assert.AreEqual(1, second.QueueSnapshot.PendingCount);

            await first.StartAsync(new WorkerCommand("start"), isNativeOs: true, ActiveOs());
            Assert.IsTrue(first.IsLiveQueueRoute);
            Assert.IsFalse(second.IsLiveQueueRoute);
            Assert.AreEqual(0, secondWorker.Commands.Count, "Starting one session must not touch the other worker.");
            Assert.AreEqual("second.dub", second.QueueSnapshot.Jobs.Single().DisplayName);

            Assert.AreEqual(2, firstWorker.Commands.Count, "Native OS start sends start plus pre-start batch flush.");
            Assert.AreEqual("start", firstWorker.Commands[0].Type);
            Assert.AreEqual("enqueueJobs", firstWorker.Commands[1].Type);
            Assert.AreEqual(0, secondWorker.Commands.Count, "Starting one session must not touch the other worker.");
            Assert.AreEqual("first.dub", first.QueueSnapshot.Jobs.Single().DisplayName);
            Assert.AreEqual("second.dub", second.QueueSnapshot.Jobs.Single().DisplayName);
        }
        finally
        {
            await RemoveDirectoryAsync(firstDirectory);
            await RemoveDirectoryAsync(secondDirectory);
        }
    }
}
