using Besm6.Session.Jobs;
using Besm6.Session.Sessions;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class CoordinatorSnapshotTests
{
    [TestMethod]
    public void SnapshotsAreImmutableViewsAndRevisionsAreMonotonic()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");
        var jobs = new JobRequestItem[]
        {
            CoordinatorTestSupport.Job("a", "a"),
            CoordinatorTestSupport.Job("b", "b"),
        };
        EnqueueJobsResult accepted = coordinator.EnqueueJobs(
            new EnqueueJobsRequest(CoordinatorTestSupport.SessionId, "cmd-1", jobs));
        QueueReceipt receipt = CoordinatorTestSupport.Accepted(accepted);
        jobs[0] = CoordinatorTestSupport.Job("mutated", "b");

        SessionSnapshot first = coordinator.GetSnapshot();
        Assert.AreEqual(1, first.Revision);
        Assert.AreEqual("a", first.Jobs[0].ClientJobId);
        CollectionAssert.AreEqual(new[] { 1L, 1L }, first.Jobs.Select(job => job.UpdatedRevision).ToArray());
        Assert.AreEqual(receipt.Revision, first.Revision);

        IList<JobSnapshot> exposed = (IList<JobSnapshot>)first.Jobs;
        Assert.ThrowsExactly<NotSupportedException>(() => exposed.Add(first.Jobs[0]));
        Assert.ThrowsExactly<NotSupportedException>(() => exposed[0] = first.Jobs[1]);

        QueueOperationResult paused = coordinator.PauseQueue();
        Assert.AreEqual(2, paused.Snapshot.Revision);
        SessionSnapshot afterPause = coordinator.GetSnapshot();
        Assert.AreEqual(2, afterPause.Revision);
        Assert.AreEqual(1, first.Revision);
        Assert.AreEqual(JobQueueState.Running, first.QueueState);
        Assert.AreEqual(JobQueueState.Paused, afterPause.QueueState);

        QueueOperationResult unchanged = coordinator.PauseQueue();
        Assert.AreEqual(QueueOperationStatus.Unchanged, unchanged.Status);
        Assert.AreEqual(2, unchanged.Snapshot.Revision);

        QueueOperationResult resumed = coordinator.ResumeQueue();
        Assert.AreEqual(3, resumed.Snapshot.Revision);
        QueueOperationResult removed = coordinator.RemovePending(first.Jobs[1].JobId);
        Assert.AreEqual(4, removed.Snapshot.Revision);
        Assert.AreEqual(4, removed.Snapshot.Jobs[1].UpdatedRevision);
        Assert.AreEqual(1, first.Jobs[1].UpdatedRevision);

        FakeSubmitter submitter = new();
        JobDispatchResult submitted = coordinator.DispatchPending(submitter);
        Assert.AreEqual(5, submitted.Snapshot.Revision);
        Assert.AreEqual(5, submitted.Job!.UpdatedRevision);
        Assert.AreEqual(JobStatus.Pending, first.Jobs[0].Status);
        Assert.AreEqual(JobStatus.Pending, removed.Snapshot.Jobs[0].Status);
    }

    [TestMethod]
    public void SnapshotCountsAndStatusesCoverEveryLifecycleState()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source,
            new SessionCoordinatorOptions { ContentValidator = null });
        foreach (string id in new[] { "a", "b", "c", "d", "e", "f" }) source.Put(id, "deck-" + id);

        QueueReceipt receipt = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a"),
            CoordinatorTestSupport.Job("b", "b"),
            CoordinatorTestSupport.Job("c", "c"),
            CoordinatorTestSupport.Job("d", "d"),
            CoordinatorTestSupport.Job("e", "e"),
            CoordinatorTestSupport.Job("f", "f")));
        FakeSubmitter submitter = new();
        coordinator.RemovePending(receipt.JobIds[1]);

        coordinator.DispatchPending(submitter);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Succeeded, 1, 2, null));
        coordinator.DispatchPending(submitter);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(11, JobStatus.Failed, 3, 4, "failed"));
        coordinator.DispatchPending(submitter);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(12, JobStatus.Running, 5, 5, null));
        coordinator.BeginClose("stopped");

        SessionSnapshot snapshot = coordinator.GetSnapshot();
        Assert.AreEqual(JobStatus.Succeeded, snapshot.Jobs[0].Status);
        Assert.AreEqual(JobStatus.Cancelled, snapshot.Jobs[1].Status);
        Assert.AreEqual(JobStatus.Failed, snapshot.Jobs[2].Status);
        Assert.AreEqual(JobStatus.Interrupted, snapshot.Jobs[3].Status);
        Assert.AreEqual(JobStatus.Cancelled, snapshot.Jobs[4].Status);
        Assert.AreEqual(JobStatus.Cancelled, snapshot.Jobs[5].Status);
        Assert.AreEqual(0, snapshot.PendingCount);
        Assert.AreEqual(0, snapshot.ActiveCount);
        Assert.AreEqual(1, snapshot.SucceededCount);
        Assert.AreEqual(1, snapshot.FailedCount);
        Assert.AreEqual(3, snapshot.CancelledCount);
        Assert.AreEqual(1, snapshot.InterruptedCount);
        Assert.IsFalse(snapshot.HasLiveJobs);
        Assert.AreEqual(JobQueueState.Closed, snapshot.QueueState);
    }

    [TestMethod]
    public void SessionContentQuotaRejectsWholeBatch()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source,
            new SessionCoordinatorOptions { MaxJobBytes = 100, MaxSessionContentBytes = 10 });
        source.Put("ten", "0123456789");
        source.Put("one", "x");
        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "ten")));

        EnqueueJobsResult rejected = CoordinatorTestSupport.Enqueue(coordinator, "cmd-2",
            CoordinatorTestSupport.Job("b", "one"));
        CoordinatorTestSupport.AssertIssue(rejected, QueueIssueCode.QuotaExceeded);
        Assert.AreEqual(1, coordinator.GetSnapshot().Jobs.Count);
    }

    [TestMethod]
    public void StagedFileContentSourceFixesFileAtCaptureAndRejectsOutsidePaths()
    {
        string root = Path.Combine(Path.GetTempPath(), "besm6-coord-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "task.dub");
            File.WriteAllText(path, "deck-v1");
            var source = new StagedFileJobContentSource(root, maxBytes: 64);
            JobContentCaptureResult first = source.Capture("task.dub");
            Assert.IsTrue(first.Succeeded);
            Assert.AreEqual("deck-v1", first.Content!.DecodeText());

            File.WriteAllText(path, "deck-v2");
            JobContentCaptureResult second = source.Capture("task.dub");
            Assert.IsTrue(second.Succeeded);
            Assert.AreEqual("deck-v2", second.Content!.DecodeText());
            Assert.AreNotEqual(first.Content.Sha256, second.Content.Sha256);
            Assert.AreEqual("deck-v1", first.Content.DecodeText());

            Assert.IsFalse(source.Capture("../outside.dub").Succeeded);
            Assert.IsFalse(source.Capture("missing.dub").Succeeded);
            File.WriteAllBytes(Path.Combine(root, "empty.dub"), []);
            Assert.IsFalse(source.Capture("empty.dub").Succeeded);
            File.WriteAllText(Path.Combine(root, "large.dub"), new string('x', 65));
            Assert.IsFalse(source.Capture("large.dub").Succeeded);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
