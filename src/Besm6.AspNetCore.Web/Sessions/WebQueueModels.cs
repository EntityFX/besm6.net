using Besm6.Session.Jobs;
using Besm6.Session.Sessions;

namespace Besm6.AspNetCore.Web.Sessions;

/// <summary>One uploaded .dub task to enqueue into the session queue.</summary>
public sealed record WebJobUpload(string FileName, byte[] Content, string? ClientJobId = null);

/// <summary>Result of queueing one or more jobs into the session queue.</summary>
public sealed record WebQueueSubmission(
    string CommandId,
    bool RoutedToWorker,
    EnqueueJobsStatus Status,
    QueueReceipt? Receipt,
    IReadOnlyList<QueueIssue> Issues,
    SessionSnapshot Snapshot)
{
    public bool Succeeded => Status is EnqueueJobsStatus.Accepted or EnqueueJobsStatus.Replayed;
}

/// <summary>Result of queue control commands (pause/resume/remove/snapshot).</summary>
public sealed record WebQueueOperation(
    bool RoutedToWorker,
    QueueOperationStatus? Status,
    SessionSnapshot Snapshot,
    IReadOnlyList<QueueIssue> Issues)
{
    public bool Succeeded => Issues.Count == 0 &&
        Status is null or QueueOperationStatus.Applied or QueueOperationStatus.Unchanged;
}

/// <summary>Trusted launch summary of the active/last started session used by the UI.</summary>
public sealed record WebActiveLaunch(
    string Scenario,
    string? PresetId,
    string Environment,
    string ExecutionPath,
    string OsFamily,
    bool IsNativeOs,
    bool KeepOsReady,
    string WorkMode,
    string Tempo,
    bool JitEnabled,
    string MachineConfiguration,
    string ExecutionModel,
    string Memory,
    bool BufferedMemory,
    bool HostedSupervisorServices);
