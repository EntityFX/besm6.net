using System.Collections.Concurrent;
using System.Text;
using Besm6.Session.Jobs;
using Besm6.Session.Sessions;

namespace Besm6.Session.Tests;

internal sealed class MapContentSource : IJobContentSource
{
    private readonly ConcurrentDictionary<string, byte[]> _contents = new(StringComparer.Ordinal);

    public void Put(string contentId, string text) => _contents[contentId] = Encoding.UTF8.GetBytes(text);

    public void Put(string contentId, byte[] bytes) => _contents[contentId] = bytes;

    public JobContentCaptureResult Capture(string contentId)
    {
        if (!_contents.TryGetValue(contentId, out byte[]? bytes))
            return JobContentCaptureResult.Failed($"Content '{contentId}' is not available.");
        return JobContentCaptureResult.Ok(new JobContentSnapshot(contentId, bytes));
    }
}

internal sealed class FakeSubmitter : IJobSubmitter
{
    private readonly object _gate = new();
    private readonly List<JobSubmission> _submissions = new();
    private Func<JobSubmission, JobSubmissionResult>? _handler;
    private int _nextIndex = 10;

    public JobSubmission[] Submissions
    {
        get { lock (_gate) return _submissions.ToArray(); }
    }

    public void SetHandler(Func<JobSubmission, JobSubmissionResult>? handler)
    {
        lock (_gate) _handler = handler;
    }

    public JobSubmissionResult Submit(JobSubmission submission)
    {
        lock (_gate)
        {
            _submissions.Add(submission);
            return _handler is null
                ? JobSubmissionResult.Accepted(_nextIndex++)
                : _handler(submission);
        }
    }
}

internal static class CoordinatorTestSupport
{
    public const string SessionId = "session-1";

    public static SessionCoordinator Create(out MapContentSource source,
        SessionCoordinatorOptions? options = null, string sessionId = SessionId)
    {
        source = new MapContentSource();
        return new SessionCoordinator(sessionId, source, options);
    }

    public static JobRequestItem Job(string clientJobId, string contentId, string? displayName = null) =>
        new(clientJobId, displayName ?? clientJobId + ".dub", contentId);

    public static EnqueueJobsResult Enqueue(SessionCoordinator coordinator, string commandId,
        params JobRequestItem[] jobs) =>
        coordinator.EnqueueJobs(new EnqueueJobsRequest(SessionId, commandId, jobs));

    public static QueueReceipt Accepted(EnqueueJobsResult result)
    {
        Assert.IsTrue(result.Succeeded, string.Join("; ", result.Issues.Select(issue => issue.Code + ": " + issue.Message)));
        Assert.IsNotNull(result.Receipt);
        return result.Receipt!;
    }

    public static void AssertIssue(EnqueueJobsResult result, QueueIssueCode code, string? clientJobId = null)
    {
        Assert.IsFalse(result.Succeeded);
        Assert.IsNull(result.Receipt);
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == code &&
            (clientJobId is null || issue.ClientJobId == clientJobId)),
            $"Expected {code} but got: " + string.Join("; ", result.Issues.Select(issue =>
                issue.Code + ":" + issue.ClientJobId + ":" + issue.Message)));
    }
}
