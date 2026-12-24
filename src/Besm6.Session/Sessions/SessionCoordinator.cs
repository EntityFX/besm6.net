using System.Collections.ObjectModel;
using System.Globalization;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Resources;

namespace Besm6.Session.Sessions;

/// <summary>
/// Single acceptance and lifecycle coordinator for a session job queue. Before submission the
/// coordinator owns pending jobs and their fixed content; after submission the runtime job state
/// is authoritative and is mapped back by stable job ID and runtime job index.
/// </summary>
public sealed class SessionCoordinator
{
    private readonly object _gate = new();
    private readonly IJobContentSource _contentSource;
    private readonly SessionCoordinatorOptions _options;
    private readonly List<JobEntry> _jobs = new();
    private readonly Dictionary<string, CommandRecord> _commands = new(StringComparer.Ordinal);
    private readonly string _sessionId;
    private long _revision;
    private long _nextOrder;
    private long _nextJobNumber;
    private JobQueueState _queueState = JobQueueState.Running;
    private bool _closing;
    private bool _closed;

    /// <summary>Creates a coordinator for one session.</summary>
    public SessionCoordinator(string sessionId, IJobContentSource contentSource,
        SessionCoordinatorOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(contentSource);
        options ??= new SessionCoordinatorOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxPendingJobs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxJobBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxSessionContentBytes);
        _sessionId = sessionId;
        _contentSource = contentSource;
        _options = options;
        // The host may tighten the design defaults but cannot relax them.
        MaxPendingJobs = Math.Min(options.MaxPendingJobs, LaunchQuotas.DefaultMaxPendingJobs);
        MaxJobBytes = Math.Min(options.MaxJobBytes, LaunchQuotas.DefaultMaxJobBytes);
        MaxSessionContentBytes = Math.Min(options.MaxSessionContentBytes,
            LaunchQuotas.DefaultMaxStagedInputBytesPerSession);
    }

    /// <summary>Stable session identifier used in requests, receipts and snapshots.</summary>
    public string SessionId => _sessionId;

    /// <summary>Effective pending-job quota after host tightening and design defaults.</summary>
    public int MaxPendingJobs { get; }

    /// <summary>Effective per-job content quota in bytes after host tightening and design defaults.</summary>
    public long MaxJobBytes { get; }

    /// <summary>Effective total staged content quota in bytes after host tightening and design defaults.</summary>
    public long MaxSessionContentBytes { get; }

    /// <summary>True after the session queue has been completely closed.</summary>
    public bool IsClosed { get { lock (_gate) return _closed; } }

    /// <summary>True while a close transition is in progress.</summary>
    public bool IsClosing { get { lock (_gate) return _closing; } }

    /// <summary>
    /// Atomically accepts an ordered batch of jobs or rejects the whole batch with issue details.
    /// A repeated <see cref="EnqueueJobsRequest.CommandId"/> with the same request and content
    /// returns the original receipt; a different request or content is a structured conflict.
    /// </summary>
    public EnqueueJobsResult EnqueueJobs(EnqueueJobsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            var issues = new List<QueueIssue>();
            IReadOnlyList<JobRequestItem>? requestJobs = request.Jobs;
            if (string.IsNullOrWhiteSpace(request.SessionId) ||
                !string.Equals(request.SessionId, _sessionId, StringComparison.Ordinal))
                issues.Add(new QueueIssue(QueueIssueCode.InvalidRequest,
                    "The request session does not match this coordinator session.", nameof(request.SessionId)));
            if (string.IsNullOrWhiteSpace(request.CommandId))
                issues.Add(new QueueIssue(QueueIssueCode.InvalidRequest,
                    "A non-empty CommandId is required.", nameof(request.CommandId)));
            if (requestJobs is null)
            {
                issues.Add(new QueueIssue(QueueIssueCode.InvalidRequest,
                    "A job list is required.", nameof(request.Jobs)));
                return Rejected(issues);
            }
            if (issues.Count > 0) return Rejected(issues);

            if (_commands.TryGetValue(request.CommandId, out CommandRecord? existing))
                return ReplayOrConflict(request, existing);

            if (_closed || _closing)
                return Rejected([new QueueIssue(
                    _closing && !_closed ? QueueIssueCode.SessionClosing : QueueIssueCode.SessionClosed,
                    _closing && !_closed
                        ? "The session is closing and cannot accept jobs."
                        : "The session is closed and cannot accept jobs.",
                    "session")]);

            var items = new List<JobRequestItem>(requestJobs.Count);
            var seenClientIds = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < requestJobs.Count; index++)
            {
                JobRequestItem? item = requestJobs[index];
                if (item is null)
                {
                    issues.Add(new QueueIssue(QueueIssueCode.InvalidRequest,
                        "A job request item is missing.", $"Jobs[{index}]"));
                    continue;
                }
                if (string.IsNullOrWhiteSpace(item.ClientJobId))
                    issues.Add(new QueueIssue(QueueIssueCode.InvalidRequest,
                        "A non-empty ClientJobId is required.", $"Jobs[{index}].ClientJobId"));
                else if (!seenClientIds.Add(item.ClientJobId))
                    issues.Add(new QueueIssue(QueueIssueCode.DuplicateClientJobId,
                        $"ClientJobId '{item.ClientJobId}' appears more than once in the batch.",
                        $"Jobs[{index}].ClientJobId", item.ClientJobId));
                if (string.IsNullOrWhiteSpace(item.DisplayName))
                    issues.Add(new QueueIssue(QueueIssueCode.InvalidRequest,
                        "A non-empty display name is required.", $"Jobs[{index}].DisplayName", item.ClientJobId));
                if (string.IsNullOrWhiteSpace(item.ContentId))
                    issues.Add(new QueueIssue(QueueIssueCode.InvalidRequest,
                        "A non-empty content id is required.", $"Jobs[{index}].ContentId", item.ClientJobId));
                items.Add(item);
            }
            if (issues.Count > 0) return Rejected(issues);

            if (items.Count == 0)
            {
                var emptySnapshots = Array.AsReadOnly(Array.Empty<JobSnapshot>());
                var emptyReceipt = new QueueReceipt(_sessionId, request.CommandId,
                    Array.AsReadOnly(Array.Empty<string>()), emptySnapshots, _revision, _queueState);
                _commands[request.CommandId] = new CommandRecord(request.CommandId, items.ToArray(),
                    Array.Empty<string>(), emptyReceipt);
                return new EnqueueJobsResult(EnqueueJobsStatus.Accepted, emptyReceipt, Array.AsReadOnly(Array.Empty<QueueIssue>()));
            }

            int pendingCount = 0;
            long existingBytes = 0;
            foreach (JobEntry job in _jobs)
            {
                if (job.Status == JobStatus.Pending) pendingCount++;
                if (job.Status != JobStatus.Cancelled) existingBytes += job.Content.Length;
            }
            if (pendingCount + items.Count > MaxPendingJobs)
            {
                var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["limit"] = MaxPendingJobs.ToString(CultureInfo.InvariantCulture),
                    ["pending"] = pendingCount.ToString(CultureInfo.InvariantCulture),
                    ["requested"] = items.Count.ToString(CultureInfo.InvariantCulture),
                    ["actual"] = (pendingCount + items.Count).ToString(CultureInfo.InvariantCulture),
                    ["quota"] = ResourceQuotaKind.PendingJobs.ToString(),
                };
                issues.Add(new QueueIssue(QueueIssueCode.QuotaExceeded,
                    $"The pending job quota of {MaxPendingJobs} would be exceeded.",
                    nameof(request.Jobs), null, new ReadOnlyDictionary<string, string>(parameters)));
            }

            var captures = new Dictionary<string, JobContentCaptureResult>(StringComparer.Ordinal);
            var contents = new JobContentSnapshot?[items.Count];
            long batchBytes = 0;
            for (int index = 0; index < items.Count; index++)
            {
                JobRequestItem item = items[index];
                if (!captures.TryGetValue(item.ContentId, out JobContentCaptureResult? capture))
                {
                    capture = _contentSource.Capture(item.ContentId);
                    captures[item.ContentId] = capture;
                }
                if (!capture.Succeeded || capture.Content is null)
                {
                    if (capture.QuotaViolation is { } violation)
                    {
                        issues.Add(new QueueIssue(QueueIssueCode.QuotaExceeded,
                            capture.ErrorMessage ?? $"Quota '{violation.Kind}' was exceeded.",
                            $"Jobs[{index}].ContentId", item.ClientJobId,
                            QuotaParameters(violation.Kind, violation.Limit, violation.Actual)));
                    }
                    else
                    {
                        issues.Add(new QueueIssue(QueueIssueCode.ContentUnavailable,
                            capture.ErrorMessage ?? $"Content '{item.ContentId}' is not available.",
                            $"Jobs[{index}].ContentId", item.ClientJobId));
                    }
                    continue;
                }
                JobContentSnapshot content = capture.Content;
                if (content.Length == 0)
                {
                    issues.Add(new QueueIssue(QueueIssueCode.ContentRejected,
                        "The job content is empty.", $"Jobs[{index}].ContentId", item.ClientJobId));
                    continue;
                }
                if (content.Length > MaxJobBytes)
                {
                    issues.Add(new QueueIssue(QueueIssueCode.QuotaExceeded,
                        $"The job content exceeds {MaxJobBytes} bytes.",
                        $"Jobs[{index}].ContentId", item.ClientJobId,
                        QuotaParameters(ResourceQuotaKind.JobBytes, MaxJobBytes, content.Length)));
                    continue;
                }
                string? validationError = _options.ContentValidator?.Invoke(content);
                if (validationError is not null)
                {
                    issues.Add(new QueueIssue(QueueIssueCode.ContentRejected, validationError,
                        $"Jobs[{index}].ContentId", item.ClientJobId));
                    continue;
                }
                contents[index] = content;
                batchBytes += content.Length;
            }

            if (batchBytes > 0 && existingBytes > MaxSessionContentBytes - batchBytes)
            {
                var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["limit"] = MaxSessionContentBytes.ToString(CultureInfo.InvariantCulture),
                    ["existing"] = existingBytes.ToString(CultureInfo.InvariantCulture),
                    ["requested"] = batchBytes.ToString(CultureInfo.InvariantCulture),
                    ["actual"] = (existingBytes + batchBytes).ToString(CultureInfo.InvariantCulture),
                    ["quota"] = ResourceQuotaKind.StagedInputBytes.ToString(),
                };
                issues.Add(new QueueIssue(QueueIssueCode.QuotaExceeded,
                    $"The session staged input quota of {MaxSessionContentBytes} bytes would be exceeded.",
                    "ContentBytes", null, new ReadOnlyDictionary<string, string>(parameters)));
            }

            if (issues.Count > 0) return Rejected(issues);

            long revision = ++_revision;
            var created = new List<JobEntry>(items.Count);
            var hashes = new string[items.Count];
            for (int index = 0; index < items.Count; index++)
            {
                JobRequestItem item = items[index];
                JobContentSnapshot content = contents[index]!;
                var entry = new JobEntry
                {
                    JobId = "job-" + (++_nextJobNumber).ToString(CultureInfo.InvariantCulture),
                    Order = ++_nextOrder,
                    ClientJobId = item.ClientJobId,
                    DisplayName = item.DisplayName,
                    ContentId = item.ContentId,
                    Content = content,
                    Status = JobStatus.Pending,
                    UpdatedRevision = revision,
                };
                _jobs.Add(entry);
                created.Add(entry);
                hashes[index] = content.Sha256;
            }

            JobSnapshot[] snapshots = created.Select(SnapshotOf).ToArray();
            var receipt = new QueueReceipt(
                _sessionId,
                request.CommandId,
                Array.AsReadOnly(created.Select(job => job.JobId).ToArray()),
                Array.AsReadOnly(snapshots),
                revision,
                _queueState);
            _commands[request.CommandId] = new CommandRecord(request.CommandId, items.ToArray(), hashes, receipt);
            return new EnqueueJobsResult(EnqueueJobsStatus.Accepted, receipt,
                Array.AsReadOnly(Array.Empty<QueueIssue>()));
        }
    }

    /// <summary>Pauses dispatch of new jobs. The currently submitted job continues in the runtime.</summary>
    public QueueOperationResult PauseQueue()
    {
        lock (_gate)
        {
            if (_closed || _closing) return RejectedOperation(ClosedIssueCode(), "The session queue is closed.");
            if (_queueState == JobQueueState.Paused)
                return new QueueOperationResult(QueueOperationStatus.Unchanged, BuildSnapshotLocked(),
                    EmptyStrings, EmptyIssues);
            _queueState = JobQueueState.Paused;
            _revision++;
            return new QueueOperationResult(QueueOperationStatus.Applied, BuildSnapshotLocked(),
                EmptyStrings, EmptyIssues);
        }
    }

    /// <summary>Resumes dispatch of pending jobs without duplicating an already submitted job.</summary>
    public QueueOperationResult ResumeQueue()
    {
        lock (_gate)
        {
            if (_closed || _closing) return RejectedOperation(ClosedIssueCode(), "The session queue is closed.");
            if (_queueState == JobQueueState.Running)
                return new QueueOperationResult(QueueOperationStatus.Unchanged, BuildSnapshotLocked(),
                    EmptyStrings, EmptyIssues);
            _queueState = JobQueueState.Running;
            _revision++;
            return new QueueOperationResult(QueueOperationStatus.Applied, BuildSnapshotLocked(),
                EmptyStrings, EmptyIssues);
        }
    }

    /// <summary>Removes one job only while it is still pending; submitted or running jobs are refused.</summary>
    public QueueOperationResult RemovePending(string jobId)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(jobId))
                return RejectedOperation(QueueIssueCode.JobNotFound, "A job id is required.");
            JobEntry? entry = _jobs.FirstOrDefault(job => string.Equals(job.JobId, jobId, StringComparison.Ordinal));
            if (entry is null)
                return RejectedOperation(QueueIssueCode.JobNotFound, $"Job '{jobId}' was not found in this session.");
            if (entry.Status != JobStatus.Pending)
            {
                var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["status"] = entry.Status.ToString(),
                };
                var issue = new QueueIssue(QueueIssueCode.JobNotPending,
                    $"Job '{jobId}' is {entry.Status} and can no longer be removed.",
                    "jobId", entry.ClientJobId, new ReadOnlyDictionary<string, string>(parameters));
                return new QueueOperationResult(QueueOperationStatus.Rejected, BuildSnapshotLocked(),
                    EmptyStrings, Array.AsReadOnly([issue]));
            }
            entry.Status = JobStatus.Cancelled;
            entry.ErrorMessage = "Removed from the pending queue.";
            entry.UpdatedRevision = ++_revision;
            return new QueueOperationResult(QueueOperationStatus.Applied, BuildSnapshotLocked(),
                Array.AsReadOnly([entry.JobId]), EmptyIssues);
        }
    }

    /// <summary>
    /// Submits at most the next pending job when the queue is running and no job is active in the
    /// runtime. Must be called on the executor's safe boundary, never from a pipe/UI thread.
    /// </summary>
    public JobDispatchResult DispatchPending(IJobSubmitter submitter)
    {
        ArgumentNullException.ThrowIfNull(submitter);
        lock (_gate)
        {
            if (_closed || _closing || _queueState != JobQueueState.Running)
                return new JobDispatchResult(JobDispatchStatus.None, null, BuildSnapshotLocked());
            if (_jobs.Any(job => IsActive(job.Status)))
                return new JobDispatchResult(JobDispatchStatus.None, null, BuildSnapshotLocked());
            JobEntry? pending = _jobs.FirstOrDefault(job => job.Status == JobStatus.Pending);
            if (pending is null)
                return new JobDispatchResult(JobDispatchStatus.None, null, BuildSnapshotLocked());

            var submission = new JobSubmission(pending.JobId, pending.Order, pending.ClientJobId,
                pending.DisplayName, pending.ContentId, pending.Content);
            JobSubmissionResult result;
            try
            {
                result = submitter.Submit(submission);
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ArgumentException or IOException)
            {
                result = JobSubmissionResult.Failed(ex.Message);
            }

            long revision = ++_revision;
            string? failure = !result.Succeeded
                ? result.ErrorMessage ?? "The runtime rejected the job without an error message."
                : result.RuntimeJobIndex is int index && index >= 0
                    ? null
                    : "The runtime adapter did not return a valid job index.";
            if (failure is null)
            {
                pending.Status = JobStatus.Submitted;
                pending.RuntimeJobIndex = result.RuntimeJobIndex;
                pending.ErrorMessage = null;
                pending.UpdatedRevision = revision;
                return new JobDispatchResult(JobDispatchStatus.Submitted, SnapshotOf(pending), BuildSnapshotLocked());
            }
            pending.Status = JobStatus.Failed;
            pending.ErrorMessage = failure;
            pending.UpdatedRevision = revision;
            return new JobDispatchResult(JobDispatchStatus.Failed, SnapshotOf(pending), BuildSnapshotLocked());
        }
    }

    /// <summary>
    /// Maps a runtime job observation back to the stable job bound to <paramref name="runtimeJobIndex"/>.
    /// Terminal statuses are never overwritten and unknown runtime indices are ignored.
    /// </summary>
    public bool UpdateJobFromRuntime(int runtimeJobIndex, JobStatus status, long startInstruction,
        long endInstruction, string? errorMessage)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(runtimeJobIndex);
        if (status is not (JobStatus.Submitted or JobStatus.Running or JobStatus.DrainingOutput
            or JobStatus.Succeeded or JobStatus.Failed))
            throw new ArgumentOutOfRangeException(nameof(status),
                "Runtime observations use Submitted, Running, DrainingOutput, Succeeded or Failed.");
        lock (_gate)
        {
            JobEntry? entry = _jobs.FirstOrDefault(job =>
                job.RuntimeJobIndex == runtimeJobIndex && IsActive(job.Status));
            if (entry is null) return false;
            if (status == JobStatus.Submitted && entry.Status != JobStatus.Submitted) return false;
            string? newError = status switch
            {
                JobStatus.Failed => errorMessage,
                JobStatus.Succeeded => null,
                _ => entry.ErrorMessage,
            };
            if (entry.Status == status && entry.StartInstruction == startInstruction &&
                entry.EndInstruction == endInstruction &&
                string.Equals(entry.ErrorMessage, newError, StringComparison.Ordinal))
                return false;
            entry.Status = status;
            entry.StartInstruction = startInstruction;
            entry.EndInstruction = endInstruction;
            entry.ErrorMessage = newError;
            entry.UpdatedRevision = ++_revision;
            return true;
        }
    }

    /// <summary>Marks all submitted/running jobs as failed with the given reason.</summary>
    public bool FailActiveJobs(string errorMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);
        lock (_gate)
        {
            var changed = _jobs.Where(job => IsActive(job.Status)).ToList();
            if (changed.Count == 0) return false;
            long revision = ++_revision;
            foreach (JobEntry job in changed)
            {
                job.Status = JobStatus.Failed;
                job.ErrorMessage = errorMessage;
                job.UpdatedRevision = revision;
            }
            return true;
        }
    }

    /// <summary>Marks all submitted/running jobs as interrupted with an unconfirmed outcome.</summary>
    public bool InterruptActiveJobs(string? reason = null)
    {
        string message = string.IsNullOrWhiteSpace(reason)
            ? "The session stopped before the job outcome was confirmed."
            : reason;
        lock (_gate)
        {
            var changed = _jobs.Where(job => IsActive(job.Status)).ToList();
            if (changed.Count == 0) return false;
            long revision = ++_revision;
            foreach (JobEntry job in changed)
            {
                job.Status = JobStatus.Interrupted;
                job.ErrorMessage = message;
                job.UpdatedRevision = revision;
            }
            return true;
        }
    }

    /// <summary>
    /// Serializes the "queue empty then close" transition with enqueue. Returns true only when this
    /// call closed an empty queue; any accepted pending or active job prevents closing.
    /// </summary>
    public bool TryCloseIfEmpty()
    {
        lock (_gate)
        {
            if (_closed || _closing) return false;
            if (_jobs.Any(job => IsLive(job.Status))) return false;
            _queueState = JobQueueState.Closed;
            _closed = true;
            _closing = false;
            _revision++;
            return true;
        }
    }

    /// <summary>
    /// Starts a forced close: the queue stops accepting jobs with SessionClosing, pending jobs are
    /// cancelled and active jobs become interrupted. Call <see cref="CompleteClose"/> when done.
    /// </summary>
    public SessionSnapshot BeginClose(string? reason = null)
    {
        lock (_gate)
        {
            if (_closed || _closing) return BuildSnapshotLocked();
            _closing = true;
            _queueState = JobQueueState.Closed;
            string pendingMessage = "Session closed before submission.";
            string activeMessage = string.IsNullOrWhiteSpace(reason)
                ? "The session closed before the job outcome was confirmed."
                : reason;
            long revision = ++_revision;
            foreach (JobEntry job in _jobs)
            {
                if (job.Status == JobStatus.Pending)
                {
                    job.Status = JobStatus.Cancelled;
                    job.ErrorMessage = pendingMessage;
                    job.UpdatedRevision = revision;
                }
                else if (IsActive(job.Status))
                {
                    job.Status = JobStatus.Interrupted;
                    job.ErrorMessage = activeMessage;
                    job.UpdatedRevision = revision;
                }
            }
            return BuildSnapshotLocked();
        }
    }

    /// <summary>Finishes a close transition; subsequent enqueue commands receive SessionClosed.</summary>
    public SessionSnapshot CompleteClose()
    {
        lock (_gate)
        {
            if (_closed) return BuildSnapshotLocked();
            _closed = true;
            _closing = false;
            _queueState = JobQueueState.Closed;
            _revision++;
            return BuildSnapshotLocked();
        }
    }

    /// <summary>Returns a fresh immutable snapshot of the queue and all known jobs.</summary>
    public SessionSnapshot GetSnapshot()
    {
        lock (_gate) return BuildSnapshotLocked();
    }

    /// <summary>Clears queue state and command receipts for a new run while keeping IDs monotonic.</summary>
    public SessionSnapshot Reset()
    {
        lock (_gate)
        {
            _jobs.Clear();
            _commands.Clear();
            _queueState = JobQueueState.Running;
            _closing = false;
            _closed = false;
            _revision++;
            return BuildSnapshotLocked();
        }
    }

    private static IReadOnlyDictionary<string, string> QuotaParameters(ResourceQuotaKind kind,
        long limit, long actual)
    {
        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["quota"] = kind.ToString(),
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
            ["actual"] = actual.ToString(CultureInfo.InvariantCulture),
        };
        return new ReadOnlyDictionary<string, string>(parameters);
    }

    private EnqueueJobsResult ReplayOrConflict(EnqueueJobsRequest request, CommandRecord existing)
    {
        IReadOnlyList<JobRequestItem>? items = request.Jobs;
        if (items is null) return Conflict("The CommandId was already accepted with a different job batch.");
        if (items.Count != existing.Items.Length)
            return Conflict("The CommandId was already accepted with a different job batch.");
        for (int index = 0; index < items.Count; index++)
        {
            JobRequestItem? item = items[index];
            JobRequestItem previous = existing.Items[index];
            if (item is null ||
                !string.Equals(item.ClientJobId, previous.ClientJobId, StringComparison.Ordinal) ||
                !string.Equals(item.DisplayName, previous.DisplayName, StringComparison.Ordinal) ||
                !string.Equals(item.ContentId, previous.ContentId, StringComparison.Ordinal))
                return Conflict("The CommandId was already accepted with different job requests.");
        }
        for (int index = 0; index < items.Count; index++)
        {
            JobContentCaptureResult capture = _contentSource.Capture(items[index]!.ContentId);
            if (!capture.Succeeded || capture.Content is null) continue;
            if (!string.Equals(capture.Content.Sha256, existing.ContentHashes[index], StringComparison.Ordinal))
                return Conflict("The CommandId was already accepted with different content.");
        }
        return new EnqueueJobsResult(EnqueueJobsStatus.Replayed, existing.Receipt, EmptyIssues);
    }

    private EnqueueJobsResult Conflict(string message) =>
        new(EnqueueJobsStatus.Conflict, null, Array.AsReadOnly([new QueueIssue(
            QueueIssueCode.CommandConflict, message, "CommandId")]));

    private EnqueueJobsResult Rejected(IEnumerable<QueueIssue> issues)
    {
        var list = issues.ToArray();
        return new EnqueueJobsResult(EnqueueJobsStatus.Rejected, null, Array.AsReadOnly(list));
    }

    private QueueOperationResult RejectedOperation(QueueIssueCode code, string message)
    {
        var issue = new QueueIssue(code, message, "queue");
        return new QueueOperationResult(QueueOperationStatus.Rejected, BuildSnapshotLocked(),
            EmptyStrings, Array.AsReadOnly([issue]));
    }

    private QueueIssueCode ClosedIssueCode() => _closing && !_closed
        ? QueueIssueCode.SessionClosing
        : QueueIssueCode.SessionClosed;

    private SessionSnapshot BuildSnapshotLocked()
    {
        int pending = 0, active = 0, succeeded = 0, failed = 0, cancelled = 0, interrupted = 0;
        var snapshots = new JobSnapshot[_jobs.Count];
        for (int index = 0; index < _jobs.Count; index++)
        {
            JobEntry job = _jobs[index];
            snapshots[index] = SnapshotOf(job);
            switch (job.Status)
            {
                case JobStatus.Pending: pending++; break;
                case JobStatus.Submitted:
                case JobStatus.Running:
                case JobStatus.DrainingOutput: active++; break;
                case JobStatus.Succeeded: succeeded++; break;
                case JobStatus.Failed: failed++; break;
                case JobStatus.Cancelled: cancelled++; break;
                case JobStatus.Interrupted: interrupted++; break;
            }
        }
        return new SessionSnapshot(
            _sessionId,
            _revision,
            _queueState,
            _closing,
            _closed,
            pending > 0 || active > 0,
            pending,
            active,
            succeeded,
            failed,
            cancelled,
            interrupted,
            Array.AsReadOnly(snapshots));
    }

    private static JobSnapshot SnapshotOf(JobEntry job) => new(
        job.JobId,
        job.Order,
        job.ClientJobId,
        job.DisplayName,
        job.ContentId,
        job.Status,
        job.RuntimeJobIndex,
        job.StartInstruction,
        job.EndInstruction,
        job.ErrorMessage,
        job.UpdatedRevision);

    private static bool IsActive(JobStatus status) =>
        status is JobStatus.Submitted or JobStatus.Running or JobStatus.DrainingOutput;

    private static bool IsLive(JobStatus status) => status == JobStatus.Pending || IsActive(status);

    private static IReadOnlyList<string> EmptyStrings => Array.AsReadOnly(Array.Empty<string>());

    private static IReadOnlyList<QueueIssue> EmptyIssues => Array.AsReadOnly(Array.Empty<QueueIssue>());

    private sealed class JobEntry
    {
        public string JobId = "";
        public long Order;
        public string ClientJobId = "";
        public string DisplayName = "";
        public string ContentId = "";
        public JobContentSnapshot Content = null!;
        public JobStatus Status;
        public int? RuntimeJobIndex;
        public long StartInstruction;
        public long EndInstruction;
        public string? ErrorMessage;
        public long UpdatedRevision;
    }

    private sealed record CommandRecord(
        string CommandId,
        JobRequestItem[] Items,
        string[] ContentHashes,
        QueueReceipt Receipt);
}
