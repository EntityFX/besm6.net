using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Besm6.Runtime.Configuration;
using Besm6.Session.Hosting;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Resources;
using Besm6.Session.Sessions;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class ResourceQuotaAndStagingTests
{
    private static string NewTempRoot() =>
        Path.Combine(Path.GetTempPath(), "besm6-quota-" + Guid.NewGuid().ToString("N"));

    private static async Task<TException> ExpectAsync<TException>(Func<Task> action)
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException expected)
        {
            return expected;
        }
        catch (Exception other)
        {
            Assert.Fail($"Expected {typeof(TException).Name} but got {other.GetType().Name}: {other.Message}");
        }
        Assert.Fail($"Expected {typeof(TException).Name} but no exception was thrown.");
        throw new InvalidOperationException();
    }

    private static void AssertQuotaParameters(QueueIssue issue, string quota, string limit, string actual)
    {
        Assert.IsNotNull(issue.Parameters);
        Assert.IsTrue(issue.Parameters.TryGetValue("quota", out string? quotaValue), "Missing quota parameter.");
        Assert.IsTrue(issue.Parameters.TryGetValue("limit", out string? limitValue), "Missing limit parameter.");
        Assert.IsTrue(issue.Parameters.TryGetValue("actual", out string? actualValue), "Missing actual parameter.");
        Assert.AreEqual(quota, quotaValue);
        Assert.AreEqual(limit, limitValue);
        Assert.AreEqual(actual, actualValue);
    }

    [TestMethod]
    public void DefaultPendingQuotaRejectsJobBeyondOneHundred()
    {
        SessionCoordinator coordinator = CoordinatorTestSupport.Create(out MapContentSource source);
        source.Put("x", "x");
        var jobs = new List<JobRequestItem>();
        for (int index = 0; index < LaunchQuotas.DefaultMaxPendingJobs; index++)
            jobs.Add(CoordinatorTestSupport.Job("client-" + index, "x", index + ".dub"));
        QueueReceipt receipt = CoordinatorTestSupport.Accepted(
            CoordinatorTestSupport.Enqueue(coordinator, "cmd-100", jobs.ToArray()));
        Assert.AreEqual(LaunchQuotas.DefaultMaxPendingJobs, receipt.JobIds.Count);

        EnqueueJobsResult rejected = CoordinatorTestSupport.Enqueue(coordinator, "cmd-101",
            CoordinatorTestSupport.Job("client-101", "x"));
        CoordinatorTestSupport.AssertIssue(rejected, QueueIssueCode.QuotaExceeded);
        QueueIssue issue = rejected.Issues.Single(value => value.Code == QueueIssueCode.QuotaExceeded);
        AssertQuotaParameters(issue, "PendingJobs", "100", "101");
        Assert.AreEqual(LaunchQuotas.DefaultMaxPendingJobs, coordinator.GetSnapshot().PendingCount);
    }

    [TestMethod]
    public void HostQuotaPolicyTightensButCannotLoosenCoordinatorDefaults()
    {
        var source = new MapContentSource();
        var tight = new SessionCoordinator("session-tight", source,
            SessionCoordinatorOptions.FromHostPolicy(new HostQuotaPolicy(
                MaxPendingJobs: 2, MaxJobBytes: 100, MaxStagedInputBytesPerSession: 150)));
        Assert.AreEqual(2, tight.MaxPendingJobs);
        Assert.AreEqual(100, tight.MaxJobBytes);
        Assert.AreEqual(150, tight.MaxSessionContentBytes);

        var loose = new SessionCoordinator("session-loose", source,
            SessionCoordinatorOptions.FromHostPolicy(new HostQuotaPolicy(
                MaxPendingJobs: 1_000, MaxJobBytes: 999_999_999,
                MaxStagedInputBytesPerSession: 9_999_999_999)));
        Assert.AreEqual(LaunchQuotas.DefaultMaxPendingJobs, loose.MaxPendingJobs);
        Assert.AreEqual(LaunchQuotas.DefaultMaxJobBytes, loose.MaxJobBytes);
        Assert.AreEqual(LaunchQuotas.DefaultMaxStagedInputBytesPerSession, loose.MaxSessionContentBytes);

        var directLoose = new SessionCoordinator("session-direct", source,
            new SessionCoordinatorOptions
            {
                MaxPendingJobs = 500,
                MaxJobBytes = 50_000_000,
                MaxSessionContentBytes = 500_000_000,
            });
        Assert.AreEqual(LaunchQuotas.DefaultMaxPendingJobs, directLoose.MaxPendingJobs);
        Assert.AreEqual(LaunchQuotas.DefaultMaxJobBytes, directLoose.MaxJobBytes);
        Assert.AreEqual(LaunchQuotas.DefaultMaxStagedInputBytesPerSession, directLoose.MaxSessionContentBytes);
    }

    [TestMethod]
    public void CoordinatorQuotaFailuresAreStructuredWithCodeFieldLimitAndActual()
    {
        var source = new MapContentSource();
        var coordinator = new SessionCoordinator(CoordinatorTestSupport.SessionId, source,
            SessionCoordinatorOptions.FromHostPolicy(new HostQuotaPolicy(
                MaxPendingJobs: 2, MaxJobBytes: 100, MaxStagedInputBytesPerSession: 150)));
        source.Put("big", new byte[101]);
        EnqueueJobsResult tooLarge = CoordinatorTestSupport.Enqueue(coordinator, "cmd-big",
            CoordinatorTestSupport.Job("big", "big"));
        CoordinatorTestSupport.AssertIssue(tooLarge, QueueIssueCode.QuotaExceeded, "big");
        QueueIssue largeIssue = tooLarge.Issues.Single(value => value.Code == QueueIssueCode.QuotaExceeded);
        Assert.AreEqual("Jobs[0].ContentId", largeIssue.Field);
        AssertQuotaParameters(largeIssue, "JobBytes", "100", "101");

        source.Put("eighty", new byte[80]);
        source.Put("eighty2", new byte[80]);
        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
            CoordinatorTestSupport.Job("a", "eighty")));
        EnqueueJobsResult staged = CoordinatorTestSupport.Enqueue(coordinator, "cmd-2",
            CoordinatorTestSupport.Job("b", "eighty2"));
        CoordinatorTestSupport.AssertIssue(staged, QueueIssueCode.QuotaExceeded);
        QueueIssue stagedIssue = staged.Issues.Single(value => value.Code == QueueIssueCode.QuotaExceeded);
        Assert.AreEqual("ContentBytes", stagedIssue.Field);
        AssertQuotaParameters(stagedIssue, "StagedInputBytes", "150", "160");

        source.Put("tiny", "x");
        CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator, "cmd-3",
            CoordinatorTestSupport.Job("c", "tiny")));
        EnqueueJobsResult pending = CoordinatorTestSupport.Enqueue(coordinator, "cmd-4",
            CoordinatorTestSupport.Job("d", "tiny"));
        CoordinatorTestSupport.AssertIssue(pending, QueueIssueCode.QuotaExceeded);
        QueueIssue pendingIssue = pending.Issues.Single(value => value.Code == QueueIssueCode.QuotaExceeded);
        AssertQuotaParameters(pendingIssue, "PendingJobs", "2", "3");
    }

    [TestMethod]
    public async Task StagedFileSourceTightensDefaultAndReturnsStructuredQuotaViolation()
    {
        string temp = NewTempRoot();
        try
        {
            Directory.CreateDirectory(temp);
            var loose = new StagedFileJobContentSource(temp, maxBytes: 20_000_000);
            Assert.AreEqual(LaunchQuotas.DefaultMaxJobBytes, loose.MaxBytes);

            var source = new StagedFileJobContentSource(temp, maxBytes: 64);
            Assert.AreEqual(64, source.MaxBytes);
            string name = "large.dub";
            await File.WriteAllBytesAsync(Path.Combine(temp, name), new byte[65]);
            JobContentCaptureResult capture = source.Capture(name);
            Assert.IsFalse(capture.Succeeded);
            Assert.IsNotNull(capture.QuotaViolation);
            Assert.AreEqual(ResourceQuotaKind.JobBytes, capture.QuotaViolation!.Kind);
            Assert.AreEqual(64, capture.QuotaViolation.Limit);
            Assert.AreEqual(65, capture.QuotaViolation.Actual);

            var coordinator = new SessionCoordinator(CoordinatorTestSupport.SessionId, source);
            EnqueueJobsResult rejected = CoordinatorTestSupport.Enqueue(coordinator, "cmd-large",
                CoordinatorTestSupport.Job("large", name));
            CoordinatorTestSupport.AssertIssue(rejected, QueueIssueCode.QuotaExceeded, "large");
            QueueIssue issue = rejected.Issues.Single(value => value.Code == QueueIssueCode.QuotaExceeded);
            Assert.AreEqual("Jobs[0].ContentId", issue.Field);
            AssertQuotaParameters(issue, "JobBytes", "64", "65");
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public void StagedFileContentIsFixedAtAcceptanceAndNewRevisionGetsNewId()
    {
        string temp = NewTempRoot();
        try
        {
            Directory.CreateDirectory(temp);
            string taskPath = Path.Combine(temp, "task.dub");
            File.WriteAllText(taskPath, "deck-v1");
            var coordinator = new SessionCoordinator(CoordinatorTestSupport.SessionId,
                new StagedFileJobContentSource(temp));

            QueueReceipt first = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator,
                "cmd-1", CoordinatorTestSupport.Job("client-a", "task.dub")));
            File.WriteAllText(taskPath, "deck-v2");
            SessionSnapshot snapshot = coordinator.GetSnapshot();
            Assert.AreEqual(JobStatus.Pending, snapshot.Jobs[0].Status);
            Assert.AreEqual("task.dub", snapshot.Jobs[0].ContentId);

            FakeSubmitter submitter = new();
            JobDispatchResult firstDispatch = coordinator.DispatchPending(submitter);
            Assert.AreEqual(JobDispatchStatus.Submitted, firstDispatch.Status);
            Assert.AreEqual("deck-v1", submitter.Submissions.Single().Content.DecodeText());

            EnqueueJobsResult conflict = CoordinatorTestSupport.Enqueue(coordinator, "cmd-1",
                CoordinatorTestSupport.Job("client-a", "task.dub"));
            CoordinatorTestSupport.AssertIssue(conflict, QueueIssueCode.CommandConflict);

            QueueReceipt second = CoordinatorTestSupport.Accepted(CoordinatorTestSupport.Enqueue(coordinator,
                "cmd-2", CoordinatorTestSupport.Job("client-b", "task.dub")));
            Assert.AreNotEqual(first.JobIds[0], second.JobIds[0]);
            Assert.IsTrue(coordinator.UpdateJobFromRuntime(10, JobStatus.Succeeded, 0, 1, null));
            JobDispatchResult secondDispatch = coordinator.DispatchPending(submitter);
            Assert.AreEqual(JobDispatchStatus.Submitted, secondDispatch.Status);
            Assert.AreEqual(2, submitter.Submissions.Length);
            Assert.AreEqual("deck-v1", submitter.Submissions[0].Content.DecodeText());
            Assert.AreEqual("deck-v2", submitter.Submissions[1].Content.DecodeText());
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public async Task WebExampleAssetsStagingSharesAliasBackingCopyAndKeepsOriginals()
    {
        string repoRoot = RepositoryPaths.Root;
        string fixture = Path.Combine(repoRoot, "tests-run", "test-temp",
            "resource-alias-" + Guid.NewGuid().ToString("N"));
        string temp = NewTempRoot();
        try
        {
            string examplesRoot = Path.Combine(fixture, "examples");
            string machineDir = Path.Combine(examplesRoot, "machines");
            string mediaDir = Path.Combine(fixture, "media");
            Directory.CreateDirectory(machineDir);
            Directory.CreateDirectory(mediaDir);
            string shared = Path.Combine(mediaDir, "shared.bin");
            string other = Path.Combine(mediaDir, "other.bin");
            byte[] sharedBytes = Enumerable.Repeat((byte)11, 96).ToArray();
            byte[] otherBytes = Enumerable.Repeat((byte)22, 32).ToArray();
            await File.WriteAllBytesAsync(shared, sharedBytes);
            await File.WriteAllBytesAsync(other, otherBytes);
            string sharedHash = Convert.ToHexString(SHA256.HashData(sharedBytes));
            string otherHash = Convert.ToHexString(SHA256.HashData(otherBytes));

            string machinePath = Path.Combine(machineDir, "aliased.json");
            string machineJson = """
            {
              "executionModel": "functional",
              "nativeOs": "dubna",
              "devices": {
                "media": [
                  { "role": "disk0", "kind": "disk", "unit": 0, "file": "../../media/shared.bin" },
                  { "role": "ms-drums", "kind": "drum", "unit": 0, "file": "../../media/shared.bin" },
                  { "role": "disk4", "kind": "disk", "unit": 4, "file": "../../media/other.bin" }
                ]
              }
            }
            """;
            await File.WriteAllTextAsync(machinePath, machineJson);
            string session = Path.Combine(temp, "session");
            Directory.CreateDirectory(session);

            byte[] staged = await WebExampleAssets.StageAsync(
                Encoding.UTF8.GetBytes(machineJson), machinePath, examplesRoot, session);
            using JsonDocument document = JsonDocument.Parse(staged);
            var media = document.RootElement.GetProperty("devices").GetProperty("media")
                .EnumerateArray().ToArray();
            string disk0 = media[0].GetProperty("file").GetString()!;
            string drum = media[1].GetProperty("file").GetString()!;
            string disk4 = media[2].GetProperty("file").GetString()!;
            Assert.AreEqual(disk0, drum, "Aliases of one source must share one backing copy.");
            Assert.AreNotEqual(disk0, disk4, "Distinct sources must get distinct backing copies.");
            Assert.AreEqual(2, Directory.GetFiles(session, "media-*.bin").Length);
            CollectionAssert.AreEqual(sharedBytes, await File.ReadAllBytesAsync(Path.Combine(session, disk0)));
            CollectionAssert.AreEqual(otherBytes, await File.ReadAllBytesAsync(Path.Combine(session, disk4)));
            Assert.AreEqual(sharedHash, Convert.ToHexString(SHA256.HashData(
                await File.ReadAllBytesAsync(shared))));
            Assert.AreEqual(otherHash, Convert.ToHexString(SHA256.HashData(
                await File.ReadAllBytesAsync(other))));

            await using SessionResourceWorkspace workspace = SessionResourceWorkspace.Open(session,
                new SessionResourceWorkspaceOptions { DeleteOwnedResourcesOnDispose = false });
            Assert.AreEqual(2, workspace.Entries.Count);
            Assert.AreEqual(sharedBytes.Length + otherBytes.Length, workspace.StagedBytes);

            string cancelledSession = Path.Combine(temp, "cancelled");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await ExpectAsync<OperationCanceledException>(() => WebExampleAssets.StageAsync(
                Encoding.UTF8.GetBytes(machineJson), machinePath, examplesRoot, cancelledSession,
                dispakMediaDirectory: null, progress: null, cancellationToken: cancelled.Token));
            Assert.IsFalse(Directory.Exists(cancelledSession));
        }
        finally
        {
            if (Directory.Exists(fixture)) Directory.Delete(fixture, recursive: true);
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
