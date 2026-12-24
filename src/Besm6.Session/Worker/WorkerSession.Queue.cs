using Besm6.Runtime;
using Besm6.Runtime.Devices;
using Besm6.Runtime.Loading;
using Besm6.Session.Jobs;
using Besm6.Session.Protocol;
using Besm6.Session.Sessions;

namespace Besm6.Session.Worker;

public sealed partial class WorkerSession
{
    private SessionCoordinator _coordinator;
    private readonly NativeOsJobSubmitter _nativeJobSubmitter;
    private readonly object _nativeQueueGate = new();
    private bool _nativeBootDone;

    private string? ValidateJobContent(JobContentSnapshot content)
    {
        string text = content.DecodeText();
        if (string.IsNullOrWhiteSpace(text)) return "The .dub task is empty.";
        NativeOsBootSession? session = _nativeOsBoot;
        if (session is null) return null;
        if (session.IsDispak)
        {
            try { DispakJobTape.Encode(text); }
            catch (ArgumentException ex) { return ex.Message; }
            return null;
        }
        string? deckError = NativeCardDeckText.ValidateDeck(text);
        return deckError is null ? null : "The .dub deck cannot be punched for OS Dubna: " + deckError;
    }

    private async Task EnqueueJobsAsync(WorkerCommand command)
    {
        string commandId = command.CommandId ?? "";
        string sessionId = string.IsNullOrWhiteSpace(command.SessionId) ? _coordinator.SessionId : command.SessionId!;
        EnqueueJobsResult result;
        if (!IsNativeOsSessionAcceptingJobs(out string? sessionError, out QueueIssueCode sessionCode))
        {
            result = RejectedResult(sessionCode, sessionError ?? "The native OS session is not available.");
        }
        else if (command.Jobs is null)
        {
            result = RejectedResult(QueueIssueCode.InvalidRequest, "A job list is required.", "Jobs");
        }
        else
        {
            result = _coordinator.EnqueueJobs(new EnqueueJobsRequest(sessionId, commandId, command.Jobs));
        }
        await SendAsync("queueReceipt", new QueueReceiptData(commandId, result.Status,
            result.Receipt, result.Issues.ToArray()));
        await SendQueueStateAsync();
        if (result.Succeeded) await WakeNativeOsQueueAsync();
    }

    /// <summary>Backward-compatible single-job adapter over the session coordinator.</summary>
    private async Task SubmitNativeOsJobAsync(WorkerCommand command)
    {
        if (_nativeOsBoot is null)
            throw new InvalidOperationException("Boot a native OS profile before submitting a .dub task.");
        if (_nativeOsBoot.Phase == NativeOsBootPhase.Failed)
            throw new InvalidOperationException("The native OS session failed and cannot accept jobs.");
        if (_coordinator.IsClosing || _coordinator.IsClosed)
            throw new InvalidOperationException(
                "The native OS session is closed. Start it with Keep OS ready to submit further tasks.");
        if (command.JobPath is null) throw new InvalidDataException("A live task requires a staged .dub file.");
        string fullPath = Path.GetFullPath(command.JobPath);
        string sessionRoot = Path.GetFullPath(_directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(sessionRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            throw new InvalidDataException("Live task must be an uploaded session file.");
        string fileName = Path.GetFileName(fullPath);
        string displayName = string.IsNullOrWhiteSpace(command.Text) ? fileName : command.Text!;
        string clientJobId = string.IsNullOrWhiteSpace(command.ClientJobId) ? fileName : command.ClientJobId!;
        string commandId = string.IsNullOrWhiteSpace(command.CommandId)
            ? "legacy-" + Guid.NewGuid().ToString("N")
            : command.CommandId!;
        EnqueueJobsResult result = _coordinator.EnqueueJobs(new EnqueueJobsRequest(
            _coordinator.SessionId, commandId, [new JobRequestItem(clientJobId, displayName, fileName)]));
        await SendAsync("queueReceipt", new QueueReceiptData(commandId, result.Status,
            result.Receipt, result.Issues.ToArray()));
        if (!result.Succeeded)
        {
            await SendQueueStateAsync();
            QueueIssue issue = result.Issues.FirstOrDefault() ??
                new QueueIssue(QueueIssueCode.InvalidRequest, "The job was rejected.");
            if (issue.Code is QueueIssueCode.SessionClosed or QueueIssueCode.SessionClosing)
                throw new InvalidOperationException(
                    "The native OS session is closed. Start it with Keep OS ready to submit further tasks.");
            throw new InvalidOperationException(issue.Message);
        }
        await SendQueueStateAsync();
        await WakeNativeOsQueueAsync();
    }

    private async Task PauseQueueAsync()
    {
        QueueOperationResult result = _coordinator.PauseQueue();
        await SendAsync("queueState", result.Snapshot);
        if (!result.Succeeded)
            await SendAsync("commandError", new ErrorData(
                result.Issues.FirstOrDefault()?.Message ?? "Cannot pause the queue.", null));
    }

    private async Task ResumeQueueAsync()
    {
        QueueOperationResult result = _coordinator.ResumeQueue();
        await SendAsync("queueState", result.Snapshot);
        if (!result.Succeeded)
        {
            await SendAsync("commandError", new ErrorData(
                result.Issues.FirstOrDefault()?.Message ?? "Cannot resume the queue.", null));
            return;
        }
        await WakeNativeOsQueueAsync();
    }

    private async Task RemovePendingAsync(WorkerCommand command)
    {
        QueueOperationResult result = _coordinator.RemovePending(command.JobId ?? command.ClientJobId ?? "");
        await SendAsync("queueState", result.Snapshot);
        if (!result.Succeeded)
            await SendAsync("commandError", new ErrorData(
                result.Issues.FirstOrDefault()?.Message ?? "Cannot remove the job.", null));
    }

    private Task SendQueueStateAsync() => SendAsync("queueState", _coordinator.GetSnapshot());

    private bool IsNativeOsSessionAcceptingJobs(out string? error, out QueueIssueCode code)
    {
        if (_nativeOsBoot is null)
        {
            if (_coordinator.IsClosed || _coordinator.IsClosing)
            {
                error = "The session queue is closed.";
                code = QueueIssueCode.SessionClosed;
                return false;
            }
            // Before start, jobs are accepted into the coordinator as a pre-start
            // queue and restored when a native OS session starts.
            error = null;
            code = default;
            return true;
        }
        if (_nativeOsBoot.Phase == NativeOsBootPhase.Failed)
        {
            error = "The native OS session failed and cannot accept jobs.";
            code = QueueIssueCode.RuntimeFailed;
            return false;
        }
        error = null;
        code = default;
        return true;
    }

    private async Task<bool> IsNativeOsStartAsync(WorkerCommand command)
    {
        if (command.MachineModel is "os-boot" or "native-boot") return true;
        if (command.JobPath is null || !File.Exists(command.JobPath)) return false;
        try
        {
            using System.Text.Json.JsonDocument document =
                System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(command.JobPath));
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                document.RootElement.TryGetProperty("nativeOs", out System.Text.Json.JsonElement nativeOs) &&
                nativeOs.ValueKind == System.Text.Json.JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(nativeOs.GetString());
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    private static EnqueueJobsResult RejectedResult(QueueIssueCode code, string message, string? field = null)
    {
        var issue = new QueueIssue(code, message, field);
        return new EnqueueJobsResult(EnqueueJobsStatus.Rejected, null, Array.AsReadOnly([issue]));
    }

    private bool HasRunnableQueuedJobs()
    {
        SessionSnapshot snapshot = _coordinator.GetSnapshot();
        return snapshot.QueueState == JobQueueState.Running && snapshot.PendingCount > 0 && snapshot.ActiveCount == 0;
    }

    /// <summary>
    /// Restarts or wakes the native-OS executor when jobs are pending and the queue is running.
    /// The command thread never touches runtime devices: only the executor task submits jobs.
    /// </summary>
    private async Task WakeNativeOsQueueAsync()
    {
        while (true)
        {
            Task? previous = null;
            lock (_nativeQueueGate)
            {
                if (_nativeOsBoot is null || _terminal) return;
                if (!HasRunnableQueuedJobs()) return;
                if (_runTask is { IsCompleted: false })
                {
                    if (!_keepOsReadyIdle) return;
                    previous = _runTask;
                }
            }
            if (previous is not null)
            {
                try { await previous.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { return; }
                continue;
            }
            bool wroteState;
            lock (_nativeQueueGate)
            {
                if (_nativeOsBoot is null || _terminal) return;
                if (!HasRunnableQueuedJobs()) return;
                if (_runTask is { IsCompleted: false }) return;
                _runTask = null;
                _keepOsReadyIdle = false;
                _pauseReached = null;
                _terminal = false;
                _runCancellation?.Dispose();
                _runCancellation = new CancellationTokenSource();
                _resume.Set();
                wroteState = _events.Writer.TryWrite(new WorkerEvent("state", new StateData("Running")));
                StartExecution();
            }
            if (!wroteState) await SendStateAsync("Running");
            return;
        }
    }

    private async Task RunNativeOsQueueAsync()
    {
        NativeOsBootSession session = _nativeOsBoot
            ?? throw new InvalidOperationException("The native OS session is not available.");
        CancellationToken token = _runCancellation!.Token;
        LoadResult? lastResult = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            SyncNativeOsRuntimeJobs();
            if (!_nativeBootDone)
            {
                _nativeBootDone = true;
                lastResult = RunNativeOsBoot();
                _instructions = lastResult.Instructions;
                await _output.FlushAsync();
                SyncNativeOsRuntimeJobs();
                if (IsNativeRunFailure(session, lastResult))
                {
                    await FinishNativeFailureAsync(session, lastResult);
                    return;
                }
                await SendNativeOsJobsAsync();
                await SendQueueStateAsync();
                continue;
            }

            SessionSnapshot snapshot = _coordinator.GetSnapshot();
            if (snapshot.QueueState == JobQueueState.Running && snapshot.ActiveCount == 0 && snapshot.PendingCount > 0)
            {
                JobDispatchResult dispatch = _coordinator.DispatchPending(_nativeJobSubmitter);
                if (dispatch.Status == JobDispatchStatus.Submitted)
                {
                    await SendNativeOsJobsAsync();
                    await SendQueueStateAsync();
                    lastResult = RunNativeOsBoot();
                    _instructions = lastResult.Instructions;
                    await _output.FlushAsync();
                    SyncNativeOsRuntimeJobs();
                    if (IsNativeRunFailure(session, lastResult))
                    {
                        await FinishNativeFailureAsync(session, lastResult);
                        return;
                    }
                    await SendNativeOsJobsAsync();
                    await SendQueueStateAsync();
                    continue;
                }
                if (dispatch.Status == JobDispatchStatus.Failed)
                {
                    await SendQueueStateAsync();
                    if (IsNativeRunFailure(session, lastResult))
                    {
                        await FinishNativeFailureAsync(session, lastResult);
                        return;
                    }
                    continue;
                }
            }

            bool keepAlive = false;
            bool closed = false;
            bool keepGoing = false;
            lock (_nativeQueueGate)
            {
                token.ThrowIfCancellationRequested();
                SessionSnapshot current = _coordinator.GetSnapshot();
                if (current.IsClosed || current.IsClosing)
                {
                    closed = true;
                }
                else if (current.QueueState == JobQueueState.Running && current.PendingCount > 0)
                {
                    keepGoing = true;
                }
                else if (_keepOsReady || current.PendingCount > 0)
                {
                    _keepOsReadyIdle = true;
                    keepAlive = true;
                }
                else if (_coordinator.TryCloseIfEmpty())
                {
                    closed = true;
                }
                else
                {
                    keepGoing = true;
                }
            }
            if (keepGoing) continue;
            if (keepAlive)
            {
                await KeepNativeOsAsync();
                return;
            }
            if (closed)
            {
                if (token.IsCancellationRequested) return;
                if (_coordinator.IsClosed && !_coordinator.IsClosing)
                {
                    await SendQueueStateAsync();
                    await SendAsync("sessionSnapshot", _coordinator.GetSnapshot());
                }
                await CompleteAsync(lastResult ?? LoadResult.Halt(_machine?.Cpu.K ?? 0, _instructions));
                return;
            }
        }
    }

    private static bool IsNativeRunFailure(NativeOsBootSession session, LoadResult? result) =>
        result is null || !result.Success || result.ErrorMessage is not null ||
        session.Phase == NativeOsBootPhase.Failed || !session.AllJobsCompleted;

    private async Task FinishNativeFailureAsync(NativeOsBootSession session, LoadResult? result)
    {
        string error = result?.ErrorMessage ??
            (session.Phase == NativeOsBootPhase.Failed
                ? "The native OS session failed."
                : "The native OS job failed.");
        _coordinator.FailActiveJobs(error);
        _coordinator.BeginClose(error);
        _coordinator.CompleteClose();
        SyncNativeOsRuntimeJobs();
        await SendNativeOsJobsAsync();
        await SendQueueStateAsync();
        await SendAsync("sessionSnapshot", _coordinator.GetSnapshot());
        LoadResult completion = result is { Success: true, ErrorMessage: null } || result is null
            ? LoadResult.Failed(error, _machine?.Cpu.K ?? 0, session.Instructions)
            : result;
        await CompleteAsync(completion);
    }

    private bool SyncNativeOsRuntimeJobs()
    {
        NativeOsBootSession? session = _nativeOsBoot;
        if (session is null) return false;
        bool changed = false;
        foreach (NativeOsJobResult job in session.Jobs)
        {
            JobStatus status = job.Failed ? JobStatus.Failed
                : job.Completed ? (_output.PendingCharacters > 0 ? JobStatus.DrainingOutput : JobStatus.Succeeded)
                : job.Started ? JobStatus.Running
                : JobStatus.Submitted;
            changed |= _coordinator.UpdateJobFromRuntime(job.Index, status, job.StartInstruction,
                job.EndInstruction, job.ErrorMessage);
        }
        return changed;
    }

    private JobSubmissionResult SubmitNativeJob(JobSubmission submission)
    {
        NativeOsBootSession? session = _nativeOsBoot;
        if (session is null)
            return JobSubmissionResult.Failed("Boot a native OS profile before submitting a .dub task.");
        if (session.Phase == NativeOsBootPhase.Failed)
            return JobSubmissionResult.Failed("The native OS session failed and cannot accept jobs.");
        string text = submission.Content.DecodeText();
        if (string.IsNullOrWhiteSpace(text)) return JobSubmissionResult.Failed("The .dub task is empty.");
        string kind;
        string payload;
        if (session.IsDispak)
        {
            try { payload = DispakJobTape.Encode(text); }
            catch (ArgumentException ex) { return JobSubmissionResult.Failed(ex.Message); }
            kind = "paperTape";
        }
        else
        {
            string? deckError = NativeCardDeckText.ValidateDeck(text);
            if (deckError is not null)
                return JobSubmissionResult.Failed("The .dub deck cannot be punched for OS Dubna: " + deckError);
            payload = text;
            kind = "card";
        }
        try
        {
            int index = session.EnqueueJob(new NativeOsJobInput(kind, payload, 0, submission.DisplayName));
            return JobSubmissionResult.Accepted(index);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return JobSubmissionResult.Failed(ex.Message);
        }
    }

    private sealed class NativeOsJobSubmitter : IJobSubmitter
    {
        private readonly WorkerSession _owner;

        public NativeOsJobSubmitter(WorkerSession owner) => _owner = owner;

        public JobSubmissionResult Submit(JobSubmission submission) => _owner.SubmitNativeJob(submission);
    }
}
