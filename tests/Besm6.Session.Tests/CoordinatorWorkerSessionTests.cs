using System.Text.Json;
using System.Threading.Channels;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Protocol;
using Besm6.Session.Sessions;
using Besm6.Session.Worker;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class CoordinatorWorkerSessionTests
{
    private static async Task<WorkerEvent> ReadUntilAsync(ChannelReader<WorkerEvent> reader,
        Func<WorkerEvent, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            WorkerEvent value = await reader.ReadAsync(timeout.Token);
            if (predicate(value)) return value;
        }
    }

    [TestMethod]
    public async Task WorkerSessionQueueCommandsEmitReceiptAndStateWithoutStartingNativeOs()
    {
        string directory = Path.Combine(Path.GetTempPath(), "besm6-worker-queue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "media.bin"), "*assem\nstop\n*end file\n");
        Channel<WorkerEvent> events = Channel.CreateUnbounded<WorkerEvent>();
        using var session = new WorkerSession(directory, value =>
        {
            events.Writer.TryWrite(value);
            return Task.CompletedTask;
        });

        Assert.IsFalse(string.IsNullOrWhiteSpace(session.SessionId));
        await session.HandleAsync(new WorkerCommand("enqueueJobs", SessionId: session.SessionId,
            CommandId: "cmd-1", Jobs: [new JobRequestItem("a", "a.dub", "media.bin")]));
        var receipt = (QueueReceiptData)(await ReadUntilAsync(events.Reader,
            value => value.Type == "queueReceipt")).Data!;
        Assert.AreEqual("cmd-1", receipt.CommandId);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, receipt.Status);
        Assert.AreEqual(0, receipt.Issues.Length);
        Assert.IsNotNull(receipt.Receipt);
        string receiptJson = JsonSerializer.Serialize(new WorkerEvent("queueReceipt", receipt),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        StringAssert.Contains(receiptJson, "\"status\":\"Accepted\"");
        Assert.AreEqual(1, receipt.Receipt!.Jobs.Count);
        Assert.AreEqual(JobStatus.Pending, receipt.Receipt.Jobs[0].Status);

        await session.HandleAsync(new WorkerCommand("pauseQueue"));
        var paused = (SessionSnapshot)(await ReadUntilAsync(events.Reader,
            value => value.Type == "queueState" &&
                value.Data is SessionSnapshot snapshot && snapshot.QueueState == JobQueueState.Paused)).Data!;
        Assert.AreEqual(JobQueueState.Paused, paused.QueueState);
        Assert.AreEqual(1, paused.PendingCount);

        await session.HandleAsync(new WorkerCommand("resumeQueue"));
        var resumed = (SessionSnapshot)(await ReadUntilAsync(events.Reader,
            value => value.Type == "queueState" &&
                value.Data is SessionSnapshot snapshot && snapshot.QueueState == JobQueueState.Running)).Data!;
        Assert.AreEqual(JobQueueState.Running, resumed.QueueState);

        await session.HandleAsync(new WorkerCommand("removePending", JobId: "job-missing"));
        var error = (ErrorData)(await ReadUntilAsync(events.Reader,
            value => value.Type == "commandError")).Data!;
        StringAssert.Contains(error.Message, "job-missing");

        await session.HandleAsync(new WorkerCommand("sessionSnapshot"));
        var snapshot = (SessionSnapshot)(await ReadUntilAsync(events.Reader,
            value => value.Type == "sessionSnapshot")).Data!;
        Assert.AreEqual(session.SessionId, snapshot.SessionId);
        Assert.AreEqual(JobQueueState.Running, snapshot.QueueState);
        Assert.AreEqual(1, snapshot.Jobs.Count);
        Assert.AreEqual(JobStatus.Pending, snapshot.Jobs[0].Status);
    }

    [TestMethod]
    public void WorkerCommandCarriesHostQuotaPolicyClampedToDesignDefaults()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var command = new WorkerCommand("start",
            Quotas: new HostQuotaPolicy(MaxPendingJobs: 2, MaxJobBytes: 50,
                MaxStagedInputBytesPerSession: 100));
        string json = JsonSerializer.Serialize(command, options);
        WorkerCommand? roundTrip = JsonSerializer.Deserialize<WorkerCommand>(json, options);
        Assert.IsNotNull(roundTrip?.Quotas);
        Assert.AreEqual(2, roundTrip.Quotas.MaxPendingJobs);
        Assert.AreEqual(50, roundTrip.Quotas.MaxJobBytes);
        Assert.AreEqual(100, roundTrip.Quotas.MaxStagedInputBytesPerSession);

        SessionCoordinatorOptions tightened = SessionCoordinatorOptions.FromHostPolicy(roundTrip.Quotas);
        Assert.AreEqual(2, tightened.MaxPendingJobs);
        Assert.AreEqual(50, tightened.MaxJobBytes);
        Assert.AreEqual(100, tightened.MaxSessionContentBytes);

        SessionCoordinatorOptions loose = SessionCoordinatorOptions.FromHostPolicy(new HostQuotaPolicy(
            MaxPendingJobs: 100_000, MaxJobBytes: 999_999_999,
            MaxStagedInputBytesPerSession: 9_999_999_999));
        Assert.AreEqual(LaunchQuotas.DefaultMaxPendingJobs, loose.MaxPendingJobs);
        Assert.AreEqual(LaunchQuotas.DefaultMaxJobBytes, loose.MaxJobBytes);
        Assert.AreEqual(LaunchQuotas.DefaultMaxStagedInputBytesPerSession, loose.MaxSessionContentBytes);
    }

    [TestMethod]
    public void QueueModelsRoundTripWireJsonWithStringEnumsAndStableFieldNames()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var command = new WorkerCommand("enqueueJobs", SessionId: "session-wire", CommandId: "cmd-wire",
            Jobs: [new JobRequestItem("client-a", "a.dub", "media-a.bin")]);
        string commandJson = JsonSerializer.Serialize(command, options);
        using (JsonDocument document = JsonDocument.Parse(commandJson))
        {
            JsonElement root = document.RootElement;
            Assert.AreEqual("session-wire", root.GetProperty("sessionId").GetString());
            Assert.AreEqual("cmd-wire", root.GetProperty("commandId").GetString());
            JsonElement job = root.GetProperty("jobs")[0];
            Assert.AreEqual("client-a", job.GetProperty("clientJobId").GetString());
            Assert.AreEqual("a.dub", job.GetProperty("displayName").GetString());
            Assert.AreEqual("media-a.bin", job.GetProperty("contentId").GetString());
        }
        WorkerCommand? roundTrip = JsonSerializer.Deserialize<WorkerCommand>(commandJson, options);
        Assert.IsNotNull(roundTrip);
        Assert.AreEqual("enqueueJobs", roundTrip.Type);
        Assert.AreEqual("cmd-wire", roundTrip.CommandId);
        Assert.AreEqual(1, roundTrip.Jobs!.Length);
        Assert.AreEqual("media-a.bin", roundTrip.Jobs[0].ContentId);

        WorkerCommand? legacy = JsonSerializer.Deserialize<WorkerCommand>(
            "{\"type\":\"snapshot\"}", options);
        Assert.IsNotNull(legacy);
        Assert.IsNull(legacy.CommandId);
        Assert.IsNull(legacy.Jobs);

        MapContentSource content = new();
        content.Put("media-a.bin", "deck");
        var coordinator = new SessionCoordinator("session-wire", content);
        EnqueueJobsResult accepted = coordinator.EnqueueJobs(new EnqueueJobsRequest("session-wire", "cmd-wire",
            [new JobRequestItem("client-a", "a.dub", "media-a.bin")]));
        string snapshotJson = JsonSerializer.Serialize(accepted.Receipt, options);
        using JsonDocument snapshot = JsonDocument.Parse(snapshotJson);
        Assert.AreEqual("session-wire", snapshot.RootElement.GetProperty("sessionId").GetString());
        Assert.AreEqual("Running", snapshot.RootElement.GetProperty("queueState").GetString());
        Assert.AreEqual("Pending", snapshot.RootElement.GetProperty("jobs")[0].GetProperty("status").GetString());
    }
}
