using Besm6.Session.Jobs;
using Besm6.Session.Sessions;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class CoordinatorLifecycleTests
{
    [TestMethod]
    public void JobsAreAcceptedBeforeBootAtBootBusyAndAfterDrain()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");
        source.Put("c", "deck-c");
        source.Put("d", "deck-d");
        source.Put("e", "deck-e");
        FakeSubmitter submitter = new();

        // Before boot: accepted into the pending queue and not submitted until the safe boundary.
        QueueReceipt pre = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "pre",
            CoordinatorTestSupport.Job("a", "a")));
        Assert.AreEqual(JobStatus.Pending, pre.Jobs[0].Status);
        Assert.AreEqual(0, submitter.Submissions.Length);

        // At boot: first safe boundary submits A, then B arrives while the OS is still booting.
        JobDispatchResult boot = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Submitted, boot.Status);
        Assert.AreEqual(pre.JobIds[0], boot.Job!.JobId);
        QueueReceipt duringBoot = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "boot",
            CoordinatorTestSupport.Job("b", "b")));
        Assert.AreEqual(JobStatus.Pending, duringBoot.Jobs[0].Status);

        // Busy with A: more jobs can be accepted, none replaces the active runtime job.
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Running, 1, 1, null));
        QueueReceipt whileBusy = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "busy",
            CoordinatorTestSupport.Job("c", "c")));
        Assert.AreEqual(JobStatus.Pending, whileBusy.Jobs[0].Status);
        Assert.AreEqual(JobDispatchStatus.None, coordinator.DispatchPending(submitter).Status);
        Assert.AreEqual(JobStatus.Running, coordinator.GetSnapshot().Jobs[0].Status);
        Assert.AreEqual(1, submitter.Submissions.Length);

        // After drain: A and B and C complete one at a time; D and E arrive after the queue drained.
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Succeeded, 1, 10, null));
        Assert.AreEqual(JobDispatchStatus.Submitted, coordinator.DispatchPending(submitter).Status);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(11, JobStatus.Succeeded, 11, 20, null));
        Assert.AreEqual(JobDispatchStatus.Submitted, coordinator.DispatchPending(submitter).Status);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(12, JobStatus.Succeeded, 21, 30, null));
        Assert.AreEqual(JobDispatchStatus.None, coordinator.DispatchPending(submitter).Status);
        Assert.IsFalse(coordinator.GetSnapshot().HasLiveJobs);

        QueueReceipt afterDrain = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "after",
            CoordinatorTestSupport.Job("d", "d"),
            CoordinatorTestSupport.Job("e", "e")));
        Assert.AreEqual(JobQueueState.Running, afterDrain.QueueState);
        JobDispatchResult next = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Submitted, next.Status);
        Assert.AreEqual(afterDrain.JobIds[0], next.Job!.JobId);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(13, JobStatus.Succeeded, 31, 40, null));
        JobDispatchResult last = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Submitted, last.Status);
        Assert.AreEqual(afterDrain.JobIds[1], last.Job!.JobId);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(14, JobStatus.Succeeded, 41, 50, null));

        SessionSnapshot snapshot = coordinator.GetSnapshot();
        CollectionAssert.AreEqual(
            new[] { "a", "b", "c", "d", "e" },
            snapshot.Jobs.OrderBy(job => job.Order).Select(job => job.ClientJobId).ToArray());
        CollectionAssert.AreEqual(
            new[] { "a", "b", "c", "d", "e" },
            submitter.Submissions.Select(submission => submission.ClientJobId).ToArray());
        Assert.IsTrue(snapshot.Jobs.All(job => job.Status == JobStatus.Succeeded));
    }

    [TestMethod]
    public void ClosingEmptyQueueIsSerializedWithEnqueue()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        Assert.IsTrue(coordinator.TryCloseIfEmpty());
        Assert.IsTrue(coordinator.IsClosed);
        Assert.AreEqual(JobQueueState.Closed, coordinator.GetSnapshot().QueueState);

        EnqueueJobsResult late = CoordinatorTestSupport.Enqueue(coordinator, "late",
            CoordinatorTestSupport.Job("a", "a"));
        CoordinatorTestSupport.AssertIssue(late, QueueIssueCode.SessionClosed);
        Assert.AreEqual(QueueOperationStatus.Rejected, coordinator.PauseQueue().Status);
        Assert.AreEqual(QueueIssueCode.SessionClosed, coordinator.PauseQueue().Issues.Single().Code);
        Assert.AreEqual(0, coordinator.GetSnapshot().Jobs.Count);

        SessionCoordinator withPending = CoordinatorTestSupport.Create(out MapContentSource source2);
        source2.Put("a", "deck-a");
        source2.Put("b", "deck-b");
        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(withPending, "cmd-1",
            CoordinatorTestSupport.Job("a", "a")));
        Assert.IsFalse(withPending.TryCloseIfEmpty());
        Assert.IsFalse(withPending.IsClosed);
        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(withPending, "cmd-2",
            CoordinatorTestSupport.Job("b", "b")));
        Assert.AreEqual(2, withPending.GetSnapshot().Jobs.Count);
    }

    [TestMethod]
    public void ConcurrentCloseAndEnqueueIsAtomicAndNeverLosesAcceptedJob()
    {
        for (int iteration = 0; iteration < 100; iteration++)
        {
            SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
            source.Put("a", "deck-a");
            bool closeResult = false;
            EnqueueJobsResult? enqueueResult = null;
            using var barrier = new Barrier(2);
            Task closeTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                closeResult = coordinator.TryCloseIfEmpty();
            });
            Task enqueueTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                enqueueResult = CoordinatorTestSupport.Enqueue(coordinator, "cmd-" + iteration,
                    CoordinatorTestSupport.Job("a", "a"));
            });
            Task.WaitAll(closeTask, enqueueTask);
            Assert.IsNotNull(enqueueResult);
            SessionSnapshot snapshot = coordinator.GetSnapshot();
            if (closeResult)
            {
                Assert.IsFalse(enqueueResult!.Succeeded);
                Assert.IsTrue(enqueueResult.Issues.Any(issue =>
                    issue.Code is QueueIssueCode.SessionClosed or QueueIssueCode.SessionClosing));
                Assert.IsTrue(snapshot.IsClosed || snapshot.IsClosing);
                Assert.AreEqual(0, snapshot.Jobs.Count);
            }
            else
            {
                Assert.IsTrue(enqueueResult!.Succeeded);
                Assert.AreEqual(1, snapshot.Jobs.Count);
                Assert.AreEqual(JobStatus.Pending, snapshot.Jobs[0].Status);
                Assert.IsFalse(snapshot.IsClosed);
            }
        }
    }

    [TestMethod]
    public void BeginCloseInterruptsActiveCancelsPendingRejectsWithSessionClosingThenSessionClosed()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");
        source.Put("c", "deck-c");
        QueueReceipt receipt = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a"),
            CoordinatorTestSupport.Job("b", "b")));
        FakeSubmitter submitter = new();
        Assert.AreEqual(JobDispatchStatus.Submitted, coordinator.DispatchPending(submitter).Status);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Running, 1, 1, null));

        SessionSnapshot closing = coordinator.BeginClose("Session stopped.");
        Assert.IsTrue(coordinator.IsClosing);
        Assert.IsFalse(coordinator.IsClosed);
        Assert.AreEqual(JobQueueState.Closed, closing.QueueState);
        Assert.AreEqual(JobStatus.Interrupted, closing.Jobs[0].Status);
        Assert.AreEqual("Session stopped.", closing.Jobs[0].ErrorMessage);
        Assert.AreEqual(JobStatus.Cancelled, closing.Jobs[1].Status);
        CollectionAssert.AreEqual(new[] { receipt.JobIds[0], receipt.JobIds[1] },
            closing.Jobs.Select(job => job.JobId).ToArray());

        EnqueueJobsResult duringClosing = CoordinatorTestSupport.Enqueue(coordinator, "cmd-2",
            CoordinatorTestSupport.Job("c", "c"));
        CoordinatorTestSupport.AssertIssue(duringClosing, QueueIssueCode.SessionClosing);
        Assert.AreEqual(JobDispatchStatus.None, coordinator.DispatchPending(submitter).Status);

        SessionSnapshot closed = coordinator.CompleteClose();
        Assert.IsTrue(coordinator.IsClosed);
        Assert.IsFalse(coordinator.IsClosing);
        Assert.IsTrue(closed.IsClosed);
        EnqueueJobsResult afterClose = CoordinatorTestSupport.Enqueue(coordinator, "cmd-3",
            CoordinatorTestSupport.Job("c", "c"));
        CoordinatorTestSupport.AssertIssue(afterClose, QueueIssueCode.SessionClosed);
        Assert.AreEqual(2, coordinator.GetSnapshot().Jobs.Count);
    }

    [TestMethod]
    public void FailActiveJobsKeepsPendingJobsAndMarksOnlyActiveFailed()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");
        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a"),
            CoordinatorTestSupport.Job("b", "b")));
        FakeSubmitter submitter = new();
        coordinator.DispatchPending(submitter);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Running, 1, 1, null));

        Assert.IsTrue(coordinator.FailActiveJobs("budget exceeded"));
        SessionSnapshot snapshot = coordinator.GetSnapshot();
        Assert.AreEqual(JobStatus.Failed, snapshot.Jobs[0].Status);
        Assert.AreEqual("budget exceeded", snapshot.Jobs[0].ErrorMessage);
        Assert.AreEqual(JobStatus.Pending, snapshot.Jobs[1].Status);
        Assert.IsFalse(coordinator.FailActiveJobs("again"));
        Assert.IsFalse(coordinator.InterruptActiveJobs("stopped"));

        Assert.AreEqual(JobDispatchStatus.Submitted, coordinator.DispatchPending(submitter).Status);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(11, JobStatus.Running, 2, 2, null));
        Assert.IsTrue(coordinator.InterruptActiveJobs("stopped"));
        Assert.AreEqual(JobStatus.Interrupted, coordinator.GetSnapshot().Jobs[1].Status);
        Assert.IsFalse(coordinator.InterruptActiveJobs("stopped"));
    }

    [TestMethod]
    public void ResetClearsQueueAndReceiptsButKeepsRevisionMonotonic()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        QueueReceipt first = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a")));
        Assert.AreEqual(QueueOperationStatus.Applied, coordinator.PauseQueue().Status);
        long beforeReset = coordinator.GetSnapshot().Revision;

        SessionSnapshot reset = coordinator.Reset();
        Assert.AreEqual(JobQueueState.Running, reset.QueueState);
        Assert.AreEqual(0, reset.Jobs.Count);
        Assert.AreEqual(0, reset.PendingCount);
        Assert.IsTrue(reset.Revision > beforeReset);
        Assert.IsFalse(coordinator.IsClosed);

        QueueReceipt second = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a")));
        Assert.AreNotEqual(first.JobIds[0], second.JobIds[0]);
        Assert.AreEqual(1, coordinator.GetSnapshot().Jobs.Count);
    }
}
