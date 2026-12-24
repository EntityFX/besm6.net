using Besm6.Session.Jobs;
using Besm6.Session.Sessions;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class CoordinatorEnqueueTests
{
    [TestMethod]
    public void EmptyBatchIsAcceptedAsNoOpAndReplays()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out _);

        EnqueueJobsResult first = CoordinatorTestSupport.Enqueue(coordinator, "cmd-0");
        Assert.AreEqual(EnqueueJobsStatus.Accepted, first.Status);
        Assert.AreEqual(0, first.Receipt!.JobIds.Count);
        Assert.AreEqual(0, first.Receipt.Revision);

        EnqueueJobsResult repeated = CoordinatorTestSupport.Enqueue(coordinator, "cmd-0");
        Assert.AreEqual(EnqueueJobsStatus.Replayed, repeated.Status);
        Assert.AreSame(first.Receipt, repeated.Receipt);
        Assert.AreEqual(0, coordinator.GetSnapshot().Jobs.Count);
    }

    [TestMethod]
    public void SingleAndMultipleJobsAreAcceptedAtomicallyInOrder()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");
        source.Put("c", "deck-c");

        QueueReceipt single = CoordinatorTestSupport.Accepted(
            CoordinatorTestSupport.Enqueue(coordinator, "cmd-1", CoordinatorTestSupport.Job("client-a", "a")));
        Assert.AreEqual(1, single.JobIds.Count);
        Assert.AreEqual(JobStatus.Pending, single.Jobs[0].Status);
        Assert.AreEqual(1, single.Revision);

        QueueReceipt batch = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-2",
            CoordinatorTestSupport.Job("client-b", "b"),
            CoordinatorTestSupport.Job("client-c", "c")));
        Assert.AreEqual(2, batch.JobIds.Count);
        Assert.AreEqual(2, batch.Revision);
        Assert.AreEqual(JobQueueState.Running, batch.QueueState);

        SessionSnapshot snapshot = coordinator.GetSnapshot();
        Assert.AreEqual(3, snapshot.PendingCount);
        Assert.AreEqual(3, snapshot.Jobs.Count);
        CollectionAssert.AreEqual(
            new[] { "client-a", "client-b", "client-c" },
            snapshot.Jobs.Select(job => job.ClientJobId).ToArray());
        Assert.IsTrue(snapshot.Jobs.Zip(snapshot.Jobs.Skip(1), (left, right) => left.Order < right.Order).All(x => x));
        Assert.AreEqual(3, snapshot.Jobs.Select(job => job.JobId).Distinct().Count());
        Assert.IsTrue(snapshot.HasLiveJobs);
        Assert.AreEqual(snapshot.Revision, snapshot.Jobs.Max(job => job.UpdatedRevision));
    }

    [TestMethod]
    public void PartialInvalidBatchRejectsEverythingWithDetailsAndLeavesNoAcceptedHalf()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source,
            new SessionCoordinatorOptions
            {
                ContentValidator = content => content.DecodeText().Contains("BAD", StringComparison.Ordinal)
                    ? "Invalid deck syntax."
                    : null,
            });
        source.Put("good", "VALID");
        source.Put("empty", "");
        source.Put("bad", "BAD DECK");

        EnqueueJobsResult rejected = CoordinatorTestSupport.Enqueue(coordinator, "cmd-bad",
            CoordinatorTestSupport.Job("ok", "good"),
            CoordinatorTestSupport.Job("missing", "not-there"),
            CoordinatorTestSupport.Job("empty", "empty"),
            CoordinatorTestSupport.Job("invalid", "bad"));

        Assert.AreEqual(EnqueueJobsStatus.Rejected, rejected.Status);
        Assert.IsNull(rejected.Receipt);
        Assert.IsTrue(rejected.Issues.Any(issue => issue.Code == QueueIssueCode.ContentUnavailable &&
            issue.ClientJobId == "missing"));
        Assert.IsTrue(rejected.Issues.Any(issue => issue.Code == QueueIssueCode.ContentRejected &&
            issue.ClientJobId == "empty"));
        Assert.IsTrue(rejected.Issues.Any(issue => issue.Code == QueueIssueCode.ContentRejected &&
            issue.ClientJobId == "invalid"));
        Assert.AreEqual(0, coordinator.GetSnapshot().Jobs.Count);
        Assert.AreEqual(0, coordinator.GetSnapshot().Revision);

        source.Put("good2", "VALID");
        QueueReceipt accepted = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-bad",
            CoordinatorTestSupport.Job("ok", "good2")));
        Assert.AreEqual(1, accepted.JobIds.Count);
        Assert.AreEqual(1, coordinator.GetSnapshot().Jobs.Count);
    }

    [TestMethod]
    public void InvalidMetadataAndDuplicateClientIdsRejectWholeBatch()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");

        EnqueueJobsResult duplicate = CoordinatorTestSupport.Enqueue(coordinator, "cmd-dup",
            CoordinatorTestSupport.Job("same", "a"),
            CoordinatorTestSupport.Job("same", "b"));
        CoordinatorTestSupport.AssertIssue(duplicate, QueueIssueCode.DuplicateClientJobId, "same");
        Assert.AreEqual(0, coordinator.GetSnapshot().Jobs.Count);

        EnqueueJobsResult missingFields = CoordinatorTestSupport.Enqueue(coordinator, "cmd-fields",
            new JobRequestItem("", "name.dub", "a"),
            new JobRequestItem("id", "", "a"),
            new JobRequestItem("id2", "name.dub", ""));
        CoordinatorTestSupport.AssertIssue(missingFields, QueueIssueCode.InvalidRequest);
        Assert.IsTrue(missingFields.Issues.Count(issue => issue.Code == QueueIssueCode.InvalidRequest) >= 3);
        Assert.AreEqual(0, coordinator.GetSnapshot().Jobs.Count);

        EnqueueJobsResult wrongSession = coordinator.EnqueueJobs(new EnqueueJobsRequest("other-session",
            "cmd-session", [CoordinatorTestSupport.Job("x", "a")]));
        CoordinatorTestSupport.AssertIssue(wrongSession, QueueIssueCode.InvalidRequest);
        Assert.AreEqual(0, coordinator.GetSnapshot().Jobs.Count);
    }

    [TestMethod]
    public void PendingQuotaRejectsWholeBatchAndDoesNotCountSubmittedJobsAsPending()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source,
            new SessionCoordinatorOptions { MaxPendingJobs = 2 });
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");
        source.Put("c", "deck-c");

        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "a"),
            CoordinatorTestSupport.Job("b", "b")));
        EnqueueJobsResult rejected = CoordinatorTestSupport.Enqueue(coordinator, "cmd-2",
            CoordinatorTestSupport.Job("c", "c"));
        CoordinatorTestSupport.AssertIssue(rejected, QueueIssueCode.QuotaExceeded);
        Assert.AreEqual(2, coordinator.GetSnapshot().PendingCount);

        FakeSubmitter submitter = new();
        Assert.AreEqual(JobDispatchStatus.Submitted, coordinator.DispatchPending(submitter).Status);
        Assert.AreEqual(1, coordinator.GetSnapshot().PendingCount);
        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-3",
            CoordinatorTestSupport.Job("c", "c")));
        Assert.AreEqual(2, coordinator.GetSnapshot().PendingCount);
        Assert.AreEqual(3, coordinator.GetSnapshot().Jobs.Count);
    }

    [TestMethod]
    public void SameCommandIdWithSameContentReplaysPreviousReceiptWithoutDuplicatingJobs()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");

        EnqueueJobsResult first = CoordinatorTestSupport.Enqueue(coordinator, "cmd-same",
            CoordinatorTestSupport.Job("client-a", "a", "A"));
        QueueReceipt original = CoordinatorTestSupport.Accepted(first);
        Assert.AreEqual(1, coordinator.GetSnapshot().Jobs.Count);

        // Even after the prepared content is no longer available, the accepted command replays.
        EnqueueJobsResult replay = CoordinatorTestSupport.Enqueue(coordinator, "cmd-same",
            CoordinatorTestSupport.Job("client-a", "a", "A"));
        Assert.AreEqual(EnqueueJobsStatus.Replayed, replay.Status);
        Assert.AreSame(first.Receipt, replay.Receipt);
        Assert.AreEqual(original.Revision, replay.Receipt!.Revision);
        Assert.AreEqual(1, coordinator.GetSnapshot().Jobs.Count);
    }

    [TestMethod]
    public void SameCommandIdWithDifferentRequestOrContentIsStructuredConflict()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");
        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("client-a", "a")));

        EnqueueJobsResult differentItem = CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("client-b", "b"));
        CoordinatorTestSupport.AssertIssue(differentItem, QueueIssueCode.CommandConflict);

        EnqueueJobsResult differentName = CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("client-a", "a", "another-name"));
        CoordinatorTestSupport.AssertIssue(differentName, QueueIssueCode.CommandConflict);

        source.Put("a", "deck-a-revised");
        EnqueueJobsResult differentContent = CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("client-a", "a"));
        CoordinatorTestSupport.AssertIssue(differentContent, QueueIssueCode.CommandConflict);

        Assert.AreEqual(1, coordinator.GetSnapshot().Jobs.Count);
    }

    [TestMethod]
    public void SameFileWithDifferentCommandAndClientIdsIsAcceptedTwice()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("same", "identical-deck");

        QueueReceipt first = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator,
            "cmd-1", CoordinatorTestSupport.Job("first", "same")));
        QueueReceipt second = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator,
            "cmd-2", CoordinatorTestSupport.Job("second", "same")));

        Assert.AreEqual(1, first.JobIds.Count);
        Assert.AreEqual(1, second.JobIds.Count);
        Assert.AreNotEqual(first.JobIds[0], second.JobIds[0]);
        SessionSnapshot snapshot = coordinator.GetSnapshot();
        Assert.AreEqual(2, snapshot.Jobs.Count);
        CollectionAssert.AreEqual(new[] { "first", "second" },
            snapshot.Jobs.Select(job => job.ClientJobId).ToArray());
        Assert.IsTrue(snapshot.Jobs.All(job => job.ContentId == "same"));
    }

    [TestMethod]
    public void ContentIsFixedAtAcceptanceAndSnapshotInputIsDefensivelyCopied()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        byte[] sourceBytes = System.Text.Encoding.UTF8.GetBytes("original");
        source.Put("a", sourceBytes);
        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("client-a", "a")));

        sourceBytes[0] = (byte)'X';
        source.Put("a", "changed");

        FakeSubmitter submitter = new();
        coordinator.DispatchPending(submitter);
        Assert.AreEqual("original", submitter.Submissions.Single().Content.DecodeText());

        byte[] mutable = System.Text.Encoding.UTF8.GetBytes("snapshot");
        var snapshot = new JobContentSnapshot("x", mutable);
        mutable[0] = (byte)'Z';
        Assert.AreEqual("snapshot", snapshot.DecodeText());
        byte[] copy = snapshot.ToArray();
        copy[0] = (byte)'Q';
        Assert.AreEqual("snapshot", snapshot.DecodeText());
    }

    [TestMethod]
    public void ParallelEnqueueDeduplicatesCommandIdAndKeepsUniqueJobIds()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("a", "deck-a");
        source.Put("b", "deck-b");

        EnqueueJobsResult[] same = new EnqueueJobsResult[16];
        Parallel.For(0, same.Length, index =>
        {
            same[index] = CoordinatorTestSupport.Enqueue(coordinator, "cmd-shared",
                CoordinatorTestSupport.Job("client-shared", "a"));
        });
        Assert.AreEqual(1, same.Count(result => result.Status == EnqueueJobsStatus.Accepted));
        Assert.AreEqual(same.Length - 1, same.Count(result => result.Status == EnqueueJobsStatus.Replayed));
        Assert.AreEqual(1, same.Select(result => result.Receipt!.JobIds[0]).Distinct().Count());
        Assert.AreEqual(1, coordinator.GetSnapshot().Jobs.Count);

        EnqueueJobsResult[] distinct = new EnqueueJobsResult[16];
        Parallel.For(0, distinct.Length, index =>
        {
            string content = index % 2 == 0 ? "a" : "b";
            distinct[index] = CoordinatorTestSupport.Enqueue(coordinator, "cmd-" + index,
                CoordinatorTestSupport.Job("client-" + index, content));
        });
        Assert.IsTrue(distinct.All(result => result.Status == EnqueueJobsStatus.Accepted));
        SessionSnapshot snapshot = coordinator.GetSnapshot();
        Assert.AreEqual(17, snapshot.Jobs.Count);
        Assert.AreEqual(17, snapshot.Jobs.Select(job => job.JobId).Distinct().Count());
        Assert.AreEqual(17, snapshot.Jobs.Select(job => job.Order).Distinct().Count());
    }
}
