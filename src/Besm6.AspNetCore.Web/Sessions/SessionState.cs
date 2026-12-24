using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Besm6.AspNetCore.Web.Hosting;
using Besm6.AspNetCore.Web.Protocol;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Protocol;
using Besm6.Session.Resources;
using Besm6.Session.Sessions;

namespace Besm6.AspNetCore.Web.Sessions;

/// <summary>Live worker-session state and job queue tracked on the trusted server side.</summary>
public sealed class SessionState
{
    private static readonly TimeSpan ReceiptTimeout = TimeSpan.FromSeconds(20);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _queueGate = new(1, 1);
    private readonly IWorkerChannel _worker;
    private readonly SessionCoordinator _preStart;
    private readonly HostQuotaPolicy _quotas;
    private readonly Dictionary<string, TaskCompletionSource<QueueReceiptData>> _pendingReceipts =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, PreStartCommandRecord> _preStartCommands =
        new(StringComparer.Ordinal);
    private volatile string _state = "Idle";
    private volatile bool _nativeOs;
    private bool _workerQueueActive;
    private bool _acceptWorkerQueueState;
    private string? _workerSessionId;
    private SessionSnapshot? _workerSnapshot;
    private QueueReceiptData? _lastReceipt;
    private IReadOnlyList<QueueIssue> _lastReceiptIssues = [];
    private IReadOnlyList<NativeJobData> _nativeJobs = [];
    private WebActiveLaunch? _activeLaunch;
    private string? _pendingFlushCommandId;

    public SessionState(string id, string directory, IWorkerChannel worker, HostQuotaPolicy? quotaPolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(worker);
        Id = id;
        Directory = directory;
        _worker = worker;
        _quotas = quotaPolicy ?? new HostQuotaPolicy();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_quotas.MaxPendingJobs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_quotas.MaxJobBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_quotas.MaxStagedInputBytesPerSession);
        var options = SessionCoordinatorOptions.FromHostPolicy(_quotas, ValidatePreStartContent);
        _preStart = new SessionCoordinator(id, new StagedFileJobContentSource(directory, options.MaxJobBytes), options);
    }

    public string Id { get; }
    public string Directory { get; }
    public IWorkerChannel Worker => _worker;

    public bool NativeOsRunning => _nativeOs;
    public string State => _state;

    /// <summary>Effective host quota policy used for staging and queue admission.</summary>
    public HostQuotaPolicy Quotas => _quotas;

    public SessionSnapshot QueueSnapshot
    {
        get
        {
            lock (_gate)
            {
                if (_workerQueueActive && _pendingFlushCommandId is null && _workerSnapshot is not null)
                    return _workerSnapshot;
            }
            return _preStart.GetSnapshot();
        }
    }

    public long QueueRevision => QueueSnapshot.Revision;

    public QueueReceiptData? LastReceipt { get { lock (_gate) return _lastReceipt; } }

    public IReadOnlyList<QueueIssue> LastReceiptIssues { get { lock (_gate) return _lastReceiptIssues; } }

    public IReadOnlyList<NativeJobData> NativeJobs { get { lock (_gate) return _nativeJobs; } }

    public WebActiveLaunch? ActiveLaunch { get { lock (_gate) return _activeLaunch; } }

    public string? WorkerSessionId { get { lock (_gate) return _workerSessionId; } }

    public bool IsLiveQueueRoute { get { lock (_gate) return _workerQueueActive; } }

    /// <summary>The native OS machine exists and can accept queued .dub tasks.</summary>
    public bool CanQueueLive =>
        _nativeOs && _state is "Loading" or "Running" or "Paused" or "WaitingInput" or "Completed";

    /// <summary>Observe worker events on the server before forwarding them to the browser.</summary>
    public void Observe(WorkerEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        switch (value.Type)
        {
            case "state" when TryData<StateData>(value.Data, out StateData? state):
                _state = state.Status;
                break;
            case "peripherals" when TryData<PeripheralProfileData>(value.Data, out PeripheralProfileData? profile):
                _nativeOs = profile.Profile is "os-boot" or "native-boot";
                break;
            case "reset":
                ObserveReset();
                break;
            case "queueReceipt" when TryData<QueueReceiptData>(value.Data, out QueueReceiptData? receipt):
                ObserveReceipt(receipt);
                break;
            case "queueState" when TryData<SessionSnapshot>(value.Data, out SessionSnapshot? snapshot):
            case "sessionSnapshot" when TryData<SessionSnapshot>(value.Data, out snapshot):
                ObserveWorkerSnapshot(snapshot);
                break;
            case "nativeOsJobs" when TryData<NativeJobData[]>(value.Data, out NativeJobData[]? jobs):
                lock (_gate) _nativeJobs = jobs ?? [];
                break;
        }
    }

    /// <summary>
    /// Atomically accepts an ordered batch of .dub uploads into the session queue. Before the native
    /// OS session starts the session coordinator owns pending jobs; once the OS session is running
    /// the command is routed to the worker coordinator with CommandId/ClientJobId.
    /// </summary>
    public async Task<WebQueueSubmission> QueueJobsAsync(IReadOnlyList<WebJobUpload> uploads, string? commandId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uploads);
        string batchCommandId = string.IsNullOrWhiteSpace(commandId)
            ? "cmd-" + Guid.NewGuid().ToString("N")
            : commandId.Trim();
        var issues = new List<QueueIssue>();
        if (uploads.Count == 0)
        {
            issues.Add(new QueueIssue(QueueIssueCode.InvalidRequest,
                "Select at least one .dub task to queue.", "Jobs"));
            return LocalRejected(batchCommandId, issues);
        }
        long jobLimit = Math.Min(_quotas.MaxJobBytes, LaunchQuotas.DefaultMaxJobBytes);
        var items = new List<JobRequestItem>(uploads.Count);
        var clientIds = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < uploads.Count; index++)
        {
            WebJobUpload? upload = uploads[index];
            string field = $"Jobs[{index}]";
            if (upload is null)
            {
                issues.Add(new QueueIssue(QueueIssueCode.InvalidRequest, "A job upload is missing.", field));
                continue;
            }
            string fileName = upload.FileName?.Trim() ?? "";
            string? fileNameError = ValidateFileName(fileName);
            if (fileNameError is not null)
            {
                issues.Add(new QueueIssue(QueueIssueCode.InvalidRequest, fileNameError, field + ".FileName"));
                continue;
            }
            byte[] content = upload.Content ?? [];
            if (content.Length == 0)
            {
                issues.Add(new QueueIssue(QueueIssueCode.ContentRejected, "The .dub task is empty.",
                    field + ".Content", fileName));
                continue;
            }
            if (content.Length > jobLimit)
            {
                issues.Add(new QueueIssue(QueueIssueCode.QuotaExceeded,
                    $"The .dub task exceeds {jobLimit} bytes.", field + ".Content", fileName,
                    QuotaParameters(ResourceQuotaKind.JobBytes, jobLimit, content.Length)));
                continue;
            }
            string clientJobId = string.IsNullOrWhiteSpace(upload.ClientJobId)
                ? "job-" + Guid.NewGuid().ToString("N")
                : upload.ClientJobId.Trim();
            if (!clientIds.Add(clientJobId))
            {
                issues.Add(new QueueIssue(QueueIssueCode.DuplicateClientJobId,
                    $"ClientJobId '{clientJobId}' appears more than once in the batch.",
                    field + ".ClientJobId", clientJobId));
                continue;
            }
            items.Add(new JobRequestItem(clientJobId, fileName, ""));
        }
        if (issues.Count > 0) return LocalRejected(batchCommandId, issues);

        await _queueGate.WaitAsync(cancellationToken);
        try
        {
            bool live;
            lock (_gate)
            {
                live = _workerQueueActive;
                if (live && _pendingReceipts.ContainsKey(batchCommandId))
                {
                    var conflict = new QueueIssue(QueueIssueCode.CommandConflict,
                        $"CommandId '{batchCommandId}' is already waiting for a worker receipt.", "CommandId");
                    return LocalConflict(batchCommandId, conflict);
                }
            }
            if (!live)
            {
                string[] requestHashes = HashesOf(uploads);
                lock (_gate)
                {
                    if (_preStartCommands.TryGetValue(batchCommandId, out PreStartCommandRecord? existing))
                    {
                        if (Matches(existing, items, requestHashes))
                            return new WebQueueSubmission(batchCommandId, false, EnqueueJobsStatus.Replayed,
                                existing.Receipt, Array.AsReadOnly(Array.Empty<QueueIssue>()),
                                QueueSnapshot);
                        var conflict = new QueueIssue(QueueIssueCode.CommandConflict,
                            "The CommandId was already accepted with different request content.", "CommandId");
                        return LocalConflict(batchCommandId, conflict);
                    }
                }
            }
            var stagedNames = new List<string>(items.Count);
            var stagedItems = new List<JobRequestItem>(items.Count);
            await using SessionResourceWorkspace workspace = OpenWorkspace();
            try
            {
                for (int index = 0; index < items.Count; index++)
                {
                    WebJobUpload upload = uploads[index]!;
                    StagedResource staged = await workspace.StageBytesAsync(upload.Content, upload.FileName,
                        jobLimit, progress: null, cancellationToken);
                    stagedNames.Add(staged.Name);
                    stagedItems.Add(new JobRequestItem(items[index].ClientJobId, items[index].DisplayName, staged.Name));
                }
            }
            catch (ResourceQuotaExceededException ex)
            {
                await RollbackAsync(workspace, stagedNames);
                issues.Add(new QueueIssue(QueueIssueCode.QuotaExceeded, ex.Message, "Jobs", null,
                    QuotaParameters(ex.Kind, ex.Limit, ex.Actual)));
                return LocalRejected(batchCommandId, issues);
            }
            catch (IOException ex)
            {
                await RollbackAsync(workspace, stagedNames);
                issues.Add(new QueueIssue(QueueIssueCode.ContentUnavailable,
                    "Cannot stage the .dub task: " + ex.Message, "Jobs"));
                return LocalRejected(batchCommandId, issues);
            }

            if (!live)
            {
                EnqueueJobsResult result = _preStart.EnqueueJobs(
                    new EnqueueJobsRequest(Id, batchCommandId, stagedItems));
                if (result.Status != EnqueueJobsStatus.Accepted)
                {
                    // A replay keeps the previously accepted content; new staged copies are not needed.
                    await RollbackAsync(workspace, stagedNames);
                }
                else if (result.Receipt is not null)
                {
                    lock (_gate)
                    {
                        _preStartCommands[batchCommandId] = new PreStartCommandRecord(result.Receipt,
                            items.Select(item => (item.ClientJobId, item.DisplayName)).ToArray(),
                            HashesOf(uploads));
                    }
                }
                return new WebQueueSubmission(batchCommandId, false, result.Status, result.Receipt,
                    result.Issues, QueueSnapshot);
            }

            var completion = new TaskCompletionSource<QueueReceiptData>(TaskCreationOptions.RunContinuationsAsynchronously);
            string? workerSessionId;
            lock (_gate)
            {
                _pendingReceipts[batchCommandId] = completion;
                workerSessionId = _workerSessionId;
            }
            var command = new WorkerCommand("enqueueJobs", SessionId: workerSessionId, CommandId: batchCommandId,
                Jobs: stagedItems.ToArray());
            try
            {
                await _worker.SendAsync(command);
            }
            catch
            {
                RemovePendingReceipt(batchCommandId);
                await RollbackAsync(workspace, stagedNames);
                throw;
            }
            QueueReceiptData receipt;
            try
            {
                receipt = await completion.Task.WaitAsync(ReceiptTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                RemovePendingReceipt(batchCommandId);
                issues.Add(new QueueIssue(QueueIssueCode.InvalidRequest,
                    "The worker did not confirm the queue command in time. Check the session queue before retrying.",
                    "CommandId"));
                return new WebQueueSubmission(batchCommandId, true, EnqueueJobsStatus.Rejected, null, issues,
                    QueueSnapshot);
            }
            catch
            {
                RemovePendingReceipt(batchCommandId);
                throw;
            }
            if (receipt.Status is not (EnqueueJobsStatus.Accepted or EnqueueJobsStatus.Replayed))
                await RollbackAsync(workspace, stagedNames);
            return new WebQueueSubmission(batchCommandId, true, receipt.Status, receipt.Receipt,
                receipt.Issues, QueueSnapshot);
        }
        finally
        {
            _queueGate.Release();
        }
    }

    /// <summary>Starts a worker run and, for native OS sessions, flushes the pre-start queue atomically in order.</summary>
    public async Task StartAsync(WorkerCommand startCommand, bool isNativeOs, WebActiveLaunch? activeLaunch,
        Func<CancellationToken, Task>? prepare = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(startCommand);
        await _queueGate.WaitAsync(cancellationToken);
        try
        {
            if (prepare is not null) await prepare(cancellationToken);
            WorkerCommand? flush = null;
            lock (_gate)
            {
                _workerQueueActive = isNativeOs;
                _acceptWorkerQueueState = isNativeOs;
                _workerSnapshot = null;
                _lastReceipt = null;
                _lastReceiptIssues = [];
                _nativeJobs = [];
                _activeLaunch = activeLaunch;
                _pendingFlushCommandId = null;
                if (isNativeOs)
                {
                    JobSnapshot[] pending = _preStart.GetSnapshot().Jobs
                        .Where(job => job.Status == JobStatus.Pending)
                        .OrderBy(job => job.Order)
                        .ToArray();
                    if (pending.Length > 0)
                    {
                        string flushCommandId = "start-" + Guid.NewGuid().ToString("N");
                        _pendingFlushCommandId = flushCommandId;
                        JobRequestItem[] items = pending
                            .Select(job => new JobRequestItem(job.ClientJobId, job.DisplayName, job.ContentId))
                            .ToArray();
                        flush = new WorkerCommand("enqueueJobs", SessionId: _workerSessionId,
                            CommandId: flushCommandId, Jobs: items);
                    }
                }
            }
            try
            {
                await _worker.SendAsync(startCommand);
                if (flush is not null) await _worker.SendAsync(flush);
            }
            catch
            {
                lock (_gate)
                {
                    _workerQueueActive = false;
                    _acceptWorkerQueueState = false;
                    _pendingFlushCommandId = null;
                }
                throw;
            }
        }
        finally
        {
            _queueGate.Release();
        }
    }

    public async Task<WebQueueOperation> PauseQueueAsync(CancellationToken cancellationToken = default)
    {
        await _queueGate.WaitAsync(cancellationToken);
        try
        {
            bool live;
            string? sessionId;
            lock (_gate)
            {
                live = _workerQueueActive;
                sessionId = _workerSessionId;
            }
            if (live)
            {
                await _worker.SendAsync(new WorkerCommand("pauseQueue", SessionId: sessionId));
                return new WebQueueOperation(true, null, QueueSnapshot, []);
            }
            QueueOperationResult result = _preStart.PauseQueue();
            return new WebQueueOperation(false, result.Status, result.Snapshot, result.Issues);
        }
        finally
        {
            _queueGate.Release();
        }
    }

    public async Task<WebQueueOperation> ResumeQueueAsync(CancellationToken cancellationToken = default)
    {
        await _queueGate.WaitAsync(cancellationToken);
        try
        {
            bool live;
            string? sessionId;
            lock (_gate)
            {
                live = _workerQueueActive;
                sessionId = _workerSessionId;
            }
            if (live)
            {
                await _worker.SendAsync(new WorkerCommand("resumeQueue", SessionId: sessionId));
                return new WebQueueOperation(true, null, QueueSnapshot, []);
            }
            QueueOperationResult result = _preStart.ResumeQueue();
            return new WebQueueOperation(false, result.Status, result.Snapshot, result.Issues);
        }
        finally
        {
            _queueGate.Release();
        }
    }

    public async Task<WebQueueOperation> RemovePendingAsync(string jobId, CancellationToken cancellationToken = default)
    {
        await _queueGate.WaitAsync(cancellationToken);
        try
        {
            bool live;
            string? sessionId;
            lock (_gate)
            {
                live = _workerQueueActive;
                sessionId = _workerSessionId;
            }
            if (live)
            {
                await _worker.SendAsync(new WorkerCommand("removePending", SessionId: sessionId, JobId: jobId));
                return new WebQueueOperation(true, null, QueueSnapshot, []);
            }
            if (string.IsNullOrWhiteSpace(jobId))
            {
                var issue = new QueueIssue(QueueIssueCode.JobNotFound, "A job id is required.", "jobId");
                return new WebQueueOperation(false, QueueOperationStatus.Rejected, _preStart.GetSnapshot(), [issue]);
            }
            JobSnapshot? job = _preStart.GetSnapshot().Jobs
                .FirstOrDefault(value => string.Equals(value.JobId, jobId, StringComparison.Ordinal));
            QueueOperationResult result = _preStart.RemovePending(jobId);
            if (result.Succeeded && job is not null)
            {
                await using SessionResourceWorkspace workspace = OpenWorkspace();
                try { await workspace.RemoveOwnedAsync(job.ContentId, CancellationToken.None); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return new WebQueueOperation(false, result.Status, result.Snapshot, result.Issues);
        }
        finally
        {
            _queueGate.Release();
        }
    }

    /// <summary>Stages an uploaded dense image through the session resource workspace and quotas.</summary>
    public async Task<string> StageMediaAsync(byte[] content, string fileName, long maxBytes = 8_000_000,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        await _queueGate.WaitAsync(cancellationToken);
        try
        {
            await using SessionResourceWorkspace workspace = OpenWorkspace();
            StagedResource staged = await workspace.StageBytesAsync(content, Path.GetFileName(fileName),
                maxBytes, cancellationToken: cancellationToken);
            return staged.Name;
        }
        finally
        {
            _queueGate.Release();
        }
    }

    public async Task<WebQueueOperation> RequestSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await _queueGate.WaitAsync(cancellationToken);
        try
        {
            bool live;
            string? sessionId;
            lock (_gate)
            {
                live = _workerQueueActive;
                sessionId = _workerSessionId;
            }
            if (live)
            {
                await _worker.SendAsync(new WorkerCommand("sessionSnapshot", SessionId: sessionId));
                return new WebQueueOperation(true, null, QueueSnapshot, []);
            }
            return new WebQueueOperation(false, null, _preStart.GetSnapshot(), []);
        }
        finally
        {
            _queueGate.Release();
        }
    }

    /// <summary>Unblocks callers waiting for worker receipts when the worker/session is removed.</summary>
    public void CancelPendingCommands()
    {
        lock (_gate)
        {
            foreach (TaskCompletionSource<QueueReceiptData> completion in _pendingReceipts.Values)
                completion.TrySetException(new InvalidOperationException("The web session was closed."));
            _pendingReceipts.Clear();
        }
    }

    private void ObserveReset()
    {
        lock (_gate)
        {
            _state = "Idle";
            _nativeOs = false;
            _workerQueueActive = false;
            _acceptWorkerQueueState = false;
            _workerSnapshot = null;
            _workerSessionId = null;
            _pendingFlushCommandId = null;
            _activeLaunch = null;
            _nativeJobs = [];
            _preStart.Reset();
            _preStartCommands.Clear();
            foreach (TaskCompletionSource<QueueReceiptData> completion in _pendingReceipts.Values)
                completion.TrySetException(new InvalidOperationException(
                    "The worker session was reset before the queue command was confirmed."));
            _pendingReceipts.Clear();
        }
    }

    private void ObserveReceipt(QueueReceiptData receipt)
    {
        TaskCompletionSource<QueueReceiptData>? completion = null;
        lock (_gate)
        {
            _lastReceipt = receipt;
            _lastReceiptIssues = receipt.Issues;
            if (!string.IsNullOrWhiteSpace(receipt.Receipt?.SessionId))
                _workerSessionId = receipt.Receipt.SessionId;
            if (!string.IsNullOrWhiteSpace(receipt.CommandId) &&
                _pendingReceipts.Remove(receipt.CommandId, out TaskCompletionSource<QueueReceiptData>? waiting))
                completion = waiting;
            if (string.Equals(_pendingFlushCommandId, receipt.CommandId, StringComparison.Ordinal))
            {
                _pendingFlushCommandId = null;
                if (receipt.Status is EnqueueJobsStatus.Accepted or EnqueueJobsStatus.Replayed)
                {
                    _preStart.Reset();
                    _preStartCommands.Clear();
                }
                else
                {
                    // The pre-start batch was rejected atomically; the web session keeps ownership
                    // of the pending jobs until the user fixes/removes them or starts again.
                    _workerQueueActive = false;
                    _acceptWorkerQueueState = false;
                    _workerSnapshot = null;
                }
            }
            else if (receipt.Status is EnqueueJobsStatus.Accepted or EnqueueJobsStatus.Replayed)
            {
                _workerQueueActive = true;
                _acceptWorkerQueueState = true;
            }
        }
        completion?.TrySetResult(receipt);
    }

    private void ObserveWorkerSnapshot(SessionSnapshot? snapshot)
    {
        if (snapshot is null) return;
        lock (_gate)
        {
            if (!_acceptWorkerQueueState) return;
            if (_pendingFlushCommandId is not null && snapshot.Jobs.Count == 0) return;
            _workerQueueActive = true;
            _workerSnapshot = snapshot;
            if (!string.IsNullOrWhiteSpace(snapshot.SessionId))
                _workerSessionId = snapshot.SessionId;
        }
    }

    private WebQueueSubmission LocalRejected(string commandId, IReadOnlyList<QueueIssue> issues) =>
        new(commandId, false, EnqueueJobsStatus.Rejected, null,
            Array.AsReadOnly(issues.ToArray()), QueueSnapshot);

    private WebQueueSubmission LocalConflict(string commandId, QueueIssue issue) =>
        new(commandId, false, EnqueueJobsStatus.Conflict, null,
            Array.AsReadOnly([issue]), QueueSnapshot);

    private void RemovePendingReceipt(string commandId)
    {
        lock (_gate) _pendingReceipts.Remove(commandId);
    }

    private SessionResourceWorkspace OpenWorkspace() => SessionResourceWorkspace.Open(Directory,
        new SessionResourceWorkspaceOptions
        {
            MaxStagedInputBytes = _quotas.MaxStagedInputBytesPerSession,
            DeleteOwnedResourcesOnDispose = false,
        });

    private static async Task RollbackAsync(SessionResourceWorkspace workspace, IEnumerable<string> names)
    {
        foreach (string name in names)
        {
            try { await workspace.RemoveOwnedAsync(name, CancellationToken.None); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (InvalidDataException) { }
        }
    }

    private static string? ValidateFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return "A task file name is required.";
        if (!string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) ||
            fileName is "." or ".." || fileName.IndexOfAny(['\0', '/', '\\']) >= 0)
            return "The task file name must be a plain file name.";
        if (!string.Equals(Path.GetExtension(fileName), ".dub", StringComparison.OrdinalIgnoreCase))
            return "Queue accepts only .dub task files.";
        return null;
    }

    private static string? ValidatePreStartContent(JobContentSnapshot content) =>
        string.IsNullOrWhiteSpace(content.DecodeText()) ? "The .dub task is empty." : null;

    private static IReadOnlyDictionary<string, string> QuotaParameters(ResourceQuotaKind kind, long limit, long actual) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["quota"] = kind.ToString(),
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
            ["actual"] = actual.ToString(CultureInfo.InvariantCulture),
        };

    private static string[] HashesOf(IReadOnlyList<WebJobUpload> uploads) =>
        uploads.Select(upload => Convert.ToHexString(SHA256.HashData(upload.Content ?? [])).ToLowerInvariant())
            .ToArray();

    private static bool Matches(PreStartCommandRecord existing, IReadOnlyList<JobRequestItem> items,
        string[] hashes)
    {
        if (items.Count != existing.Items.Length || hashes.Length != existing.Hashes.Length) return false;
        for (int index = 0; index < items.Count; index++)
        {
            if (!string.Equals(items[index].ClientJobId, existing.Items[index].ClientJobId, StringComparison.Ordinal) ||
                !string.Equals(items[index].DisplayName, existing.Items[index].DisplayName, StringComparison.Ordinal) ||
                !string.Equals(hashes[index], existing.Hashes[index], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private sealed record PreStartCommandRecord(QueueReceipt Receipt,
        (string ClientJobId, string DisplayName)[] Items, string[] Hashes);

    private static bool TryData<T>(object? data, out T value)
    {
        if (data is T typed)
        {
            value = typed;
            return true;
        }
        if (data is JsonElement element)
        {
            try
            {
                T? converted = element.Deserialize<T>(WorkerJson.Options);
                if (converted is not null)
                {
                    value = converted;
                    return true;
                }
            }
            catch (JsonException) { }
            catch (NotSupportedException) { }
        }
        value = default!;
        return false;
    }
}
