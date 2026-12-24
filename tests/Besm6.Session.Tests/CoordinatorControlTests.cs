using Besm6.Session.Jobs;
using Besm6.Session.Sessions;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class CoordinatorControlTests
{
    [TestMethod]
    public void DispatchIsFifoAndBoundToOneRuntimeJobAtATime()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");
        source.Put("c", "deck-c");
        QueueReceipt receipt = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a"),
            CoordinatorTestSupport.Job("b", "b"),
            CoordinatorTestSupport.Job("c", "c")));
        FakeSubmitter submitter = new();

        JobDispatchResult first = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Submitted, first.Status);
        Assert.AreEqual(receipt.JobIds[0], first.Job!.JobId);
        Assert.AreEqual(10, first.Job.RuntimeJobIndex);
        Assert.AreEqual(JobStatus.Submitted, first.Job.Status);
        Assert.AreEqual(JobDispatchStatus.None, coordinator.DispatchPending(submitter).Status);
        Assert.AreEqual(1, submitter.Submissions.Length);

        Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Running, 100, 100, null));
        Assert.IsFalse(coordinator.UpdateJobFromRuntime(99, JobStatus.Running, 1, 1, null));
        Assert.IsFalse(coordinator.UpdateJobFromRuntime(10, JobStatus.Submitted, 100, 100, null));
        Assert.AreEqual(JobStatus.Running, coordinator.GetSnapshot().Jobs[0].Status);

        Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Succeeded, 100, 250, null));
        Assert.IsFalse(coordinator.UpdateJobFromRuntime(10, JobStatus.Running, 100, 300, null));

        JobDispatchResult second = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Submitted, second.Status);
        Assert.AreEqual(receipt.JobIds[1], second.Job!.JobId);
        Assert.AreEqual(11, second.Job.RuntimeJobIndex);
        Assert.AreEqual(JobDispatchStatus.None, coordinator.DispatchPending(submitter).Status);

        Assert.IsTrue(coordinator.UpdateJobFromRuntime(11, JobStatus.Failed, 200, 300, "guest failed"));
        JobDispatchResult third = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Submitted, third.Status);
        Assert.AreEqual(receipt.JobIds[2], third.Job!.JobId);
        Assert.AreEqual(12, third.Job.RuntimeJobIndex);

        Assert.IsTrue(coordinator.UpdateJobFromRuntime(12, JobStatus.DrainingOutput, 400, 450, null));
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(12, JobStatus.Succeeded, 400, 500, null));

        SessionSnapshot snapshot = coordinator.GetSnapshot();
        CollectionAssert.AreEqual(
            new[] { "a", "b", "c" },
            submitter.Submissions.Select(submission => submission.ClientJobId).ToArray());
        CollectionAssert.AreEqual(
            new[] { JobStatus.Succeeded, JobStatus.Failed, JobStatus.Succeeded },
            snapshot.Jobs.Select(job => job.Status).ToArray());
        Assert.AreEqual("guest failed", snapshot.Jobs[1].ErrorMessage);
        Assert.AreEqual(200, snapshot.Jobs[1].StartInstruction);
        Assert.AreEqual(300, snapshot.Jobs[1].EndInstruction);
        Assert.AreEqual(3, snapshot.SucceededCount + snapshot.FailedCount);
        Assert.IsFalse(snapshot.HasLiveJobs);
        Assert.AreEqual(0, snapshot.ActiveCount);
    }

    [TestMethod]
    public void PauseStopsNextSubmissionButKeepsCurrentJobRunningAndResumeDoesNotDuplicate()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");
        source.Put("c", "deck-c");
        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a")));
        FakeSubmitter submitter = new();
        JobDispatchResult first = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Submitted, first.Status);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Running, 1, 1, null));

        QueueOperationResult paused = coordinator.PauseQueue();
        Assert.AreEqual(QueueOperationStatus.Applied, paused.Status);
        Assert.AreEqual(JobQueueState.Paused, paused.Snapshot.QueueState);
        Assert.AreEqual(JobStatus.Running, paused.Snapshot.Jobs[0].Status);

        QueueReceipt added = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-2",
            CoordinatorTestSupport.Job("b", "b"),
            CoordinatorTestSupport.Job("c", "c")));
        Assert.AreEqual(2, added.JobIds.Count);

        // Pause is not CPU pause: the current runtime job remains active and completes.
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Succeeded, 1, 20, null));
        Assert.AreEqual(JobDispatchStatus.None, coordinator.DispatchPending(submitter).Status);
        Assert.AreEqual(1, submitter.Submissions.Length);
        Assert.AreEqual(QueueOperationStatus.Unchanged, coordinator.PauseQueue().Status);
        Assert.AreEqual(2, coordinator.GetSnapshot().PendingCount);

        QueueOperationResult resumed = coordinator.ResumeQueue();
        Assert.AreEqual(QueueOperationStatus.Applied, resumed.Status);
        Assert.AreEqual(JobQueueState.Running, resumed.Snapshot.QueueState);
        JobDispatchResult next = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Submitted, next.Status);
        Assert.AreEqual(added.JobIds[0], next.Job!.JobId);
        Assert.AreEqual(11, next.Job.RuntimeJobIndex);
        Assert.AreEqual(JobDispatchStatus.None, coordinator.DispatchPending(submitter).Status);
        Assert.AreEqual(QueueOperationStatus.Unchanged, coordinator.ResumeQueue().Status);
        Assert.AreEqual(2, submitter.Submissions.Length);
        Assert.AreEqual(1, coordinator.GetSnapshot().Jobs.Count(job => job.RuntimeJobIndex == 11));
    }

    [TestMethod]
    public void RemovePendingCancelsOnlyPendingAndRefusesSubmittedOrRunning()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");
        source.Put("c", "deck-c");
        QueueReceipt receipt = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a"),
            CoordinatorTestSupport.Job("b", "b"),
            CoordinatorTestSupport.Job("c", "c")));
        FakeSubmitter submitter = new();
        Assert.AreEqual(JobDispatchStatus.Submitted, coordinator.DispatchPending(submitter).Status);
        Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Running, 1, 1, null));

        QueueOperationResult removed = coordinator.RemovePending(receipt.JobIds[1]);
        Assert.AreEqual(QueueOperationStatus.Applied, removed.Status);
        CollectionAssert.AreEqual(new[] { receipt.JobIds[1] }, removed.RemovedJobIds.ToArray());
        Assert.AreEqual(JobStatus.Cancelled, removed.Snapshot.Jobs[1].Status);

        QueueOperationResult removeSubmitted = coordinator.RemovePending(receipt.JobIds[0]);
        Assert.AreEqual(QueueOperationStatus.Rejected, removeSubmitted.Status);
        Assert.AreEqual(QueueIssueCode.JobNotPending, removeSubmitted.Issues.Single().Code);
        Assert.AreEqual(JobStatus.Running, removeSubmitted.Snapshot.Jobs[0].Status);

        QueueOperationResult removeUnknown = coordinator.RemovePending("job-missing");
        Assert.AreEqual(QueueOperationStatus.Rejected, removeUnknown.Status);
        Assert.AreEqual(QueueIssueCode.JobNotFound, removeUnknown.Issues.Single().Code);

        Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Succeeded, 1, 5, null));
        JobDispatchResult next = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Submitted, next.Status);
        Assert.AreEqual(receipt.JobIds[2], next.Job!.JobId);
        Assert.AreEqual(2, submitter.Submissions.Length);
        Assert.AreEqual(JobStatus.Cancelled, coordinator.GetSnapshot().Jobs[1].Status);
    }

    [TestMethod]
    public void AbandoningReceiptWaitDoesNotCancelAcceptedJob()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        _ = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a")));
        // The caller ignores the receipt and cancels whatever it was waiting for; the job stays accepted.
        Assert.AreEqual(JobStatus.Pending, coordinator.GetSnapshot().Jobs.Single().Status);
        FakeSubmitter submitter = new();
        Assert.AreEqual(JobDispatchStatus.Submitted, coordinator.DispatchPending(submitter).Status);
        Assert.AreEqual("a", submitter.Submissions.Single().ClientJobId);
    }

    [TestMethod]
    public void FailedSubmissionMarksJobFailedAndNextPendingJobStillRuns()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");
        QueueReceipt receipt = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a"),
            CoordinatorTestSupport.Job("b", "b")));
        FakeSubmitter submitter = new();
        submitter.SetHandler(_ => JobSubmissionResult.Failed("unsupported deck"));
        JobDispatchResult failed = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Failed, failed.Status);
        Assert.AreEqual(receipt.JobIds[0], failed.Job!.JobId);
        Assert.AreEqual(JobStatus.Failed, failed.Job.Status);
        Assert.AreEqual("unsupported deck", failed.Job.ErrorMessage);

        submitter.SetHandler(null);
        JobDispatchResult next = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Submitted, next.Status);
        Assert.AreEqual(receipt.JobIds[1], next.Job!.JobId);
        Assert.AreEqual(JobStatus.Submitted, next.Job.Status);
    }

    [TestMethod]
    public void RejectedAdapterExceptionMarksJobFailedInsteadOfThrowing()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a")));
        FakeSubmitter submitter = new();
        submitter.SetHandler(_ => throw new InvalidOperationException("runtime unavailable"));
        JobDispatchResult result = coordinator.DispatchPending(submitter);
        Assert.AreEqual(JobDispatchStatus.Failed, result.Status);
        Assert.AreEqual(JobStatus.Failed, result.Job!.Status);
        Assert.AreEqual("runtime unavailable", result.Job.ErrorMessage);
    }
}
