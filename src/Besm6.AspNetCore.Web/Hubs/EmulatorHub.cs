using System.Text;
using System.Text.Json;
using Besm6.AspNetCore.Web.Launch;
using Besm6.AspNetCore.Web.Sessions;
using Besm6.Runtime.Configuration;
using Besm6.Session.Hosting;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Protocol;
using Besm6.Session.Sessions;
using Besm6.Runtime.Machine;
using Microsoft.AspNetCore.SignalR;

namespace Besm6.AspNetCore.Web.Hubs;

public sealed class EmulatorHub(
    SessionRegistry sessions,
    ExampleCatalog examples,
    MachineProfileCatalog profiles,
    WebLaunchService launch) : Hub
{
    public override async Task OnConnectedAsync()
    {
        var session = await sessions.CreateAsync(Context.ConnectionId);
        await Clients.Caller.SendAsync("sessionReady", session.Id);
        await Clients.Caller.SendAsync("queueState", session.QueueSnapshot);
        await Clients.Caller.SendAsync("launchState", session.ActiveLaunch);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await sessions.RemoveAsync(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    public Task Upload(byte[] content, string fileName) => UploadWithModel(content, fileName, null);

    public async Task UploadWithModel(byte[] content, string fileName, string? machineModel, string? profileId = null)
    {
        if (Path.GetExtension(fileName).ToLowerInvariant() is not (".dub" or ".json"))
            throw new HubException("Select a .dub job or a machine .json configuration.");
        if (content.Length is 0 or > 10_000_000) throw new HubException("File must be between 1 byte and 10 MB.");
        await StoreJobAsync(content, fileName, Path.GetExtension(fileName).Equals(".json", StringComparison.OrdinalIgnoreCase),
            machineModel: machineModel, profileId: profileId);
    }

    public async Task Command(WorkerCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var session = sessions.Get(Context.ConnectionId);
        if (command.Type == "start")
        {
            // Legacy compatibility adapter: validate/start through the same trusted launch path as StartMachine.
            string profileId = await ResolveLegacyProfileIdAsync(session, command.MachineModel, Context.ConnectionAborted);
            await StartMachine(launch.FromLegacyStartCommand(command, profileId));
            return;
        }
        if (command.Type == "reset")
        {
            await session.Worker.SendAsync(command);
            await Clients.Caller.SendAsync("launchState", (WebActiveLaunch?)null);
            return;
        }
        await session.Worker.SendAsync(command);
    }

    public Task LoadExample(string id) => LoadExampleWithModel(id, null);

    public async Task LoadExampleWithModel(string id, string? machineModel, string? profileId = null)
    {
        if (!examples.TryGetPath(id, out string path)) throw new HubException("Example not found.");
        await StoreJobAsync(await File.ReadAllBytesAsync(path), id, Path.GetExtension(path) == ".json",
            path, machineModel, profileId);
    }

    public Task UploadText(string text) => UploadTextWithModel(text, null);

    public async Task UploadTextWithModel(string text, string? machineModel, string? profileId = null)
    {
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > 1_000_000)
            throw new HubException("Enter a .dub program or JSON configuration up to 1 MB.");
        bool json = text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[');
        await StoreJobAsync(Encoding.UTF8.GetBytes(text), json ? "editor.json" : "editor.dub", json,
            machineModel: machineModel, profileId: profileId);
    }

    private async Task StoreJobAsync(byte[] content, string name, bool json, string? examplePath = null,
        string? machineModel = null, string? profileId = null)
    {
        var session = sessions.Get(Context.ConnectionId);
        string? dispakMediaDirectory = ConfiguredDispakMediaDirectory();
        if (json && examplePath is not null)
            content = await WebExampleAssets.StageAsync(content, examplePath, examples.Root, session.Directory,
                dispakMediaDirectory);
        if (!json && machineModel is "os-boot" or "native-boot")
        {
            string machinePath = Path.Combine(session.Directory, "machine.json");
            byte[] machineContent;
            if (File.Exists(machinePath))
                machineContent = await File.ReadAllBytesAsync(machinePath);
            else
            {
                string fallbackExample = DefaultExampleForProfile(profileId) ?? "machines/native-dubna-card.json";
                if (!examples.TryGetPath(fallbackExample, out string fallback))
                    throw new HubException("Native OS machine profile is not available.");
                machineContent = await WebExampleAssets.StageAsync(
                    await File.ReadAllBytesAsync(fallback), fallback, examples.Root, session.Directory,
                    dispakMediaDirectory);
            }
            try
            {
                content = WebExampleAssets.IsDispakConfiguration(machineContent)
                    ? await WebExampleAssets.AttachDispakJobAsync(machineContent, content, session.Directory)
                    : await WebExampleAssets.AttachCardDeckAsync(machineContent, content, session.Directory);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or JsonException)
            { throw new HubException(ex.Message); }
            json = true;
        }
        ResolvedWebJob job;
        try { job = WebJobPreset.Resolve(content, json, examples); }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        { throw new HubException("Invalid JSON configuration: " + ex.Message); }
        string jobPath = Path.Combine(session.Directory, "job.dub");
        await File.WriteAllBytesAsync(jobPath, job.Content);
        if (json)
            await File.WriteAllBytesAsync(Path.Combine(session.Directory, "machine.json"), job.Content);
        await Clients.Caller.SendAsync("jobOptions", job.Options);
        await Clients.Caller.SendAsync("uploaded", name);
    }

    private string? DefaultExampleForProfile(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId) || !profiles.TryGet(profileId, out MachineProfile? profile))
            return null;
        if (string.IsNullOrWhiteSpace(profile.DefaultExample)) return null;
        return examples.TryGetPath(profile.DefaultExample, out _) ? profile.DefaultExample : null;
    }

    private static string? ConfiguredDispakMediaDirectory()
    {
        var config = Besm6.Runtime.Configuration.Config.Load();
        return string.IsNullOrWhiteSpace(config.DispakImages) ? null : config.ResolvePath(config.DispakImages);
    }

    /// <summary>Trusted server-side launch plan/explain for the current form values and session.</summary>
    public WebLaunchExplanation ExplainLaunch(WebLaunchRequest? request)
    {
        SessionState? session = sessions.TryGet(Context.ConnectionId, out SessionState active) ? active : null;
        return launch.Explain(request, session);
    }

    /// <summary>Validates the launch plan on the server and starts the session (flushing the pre-start queue).</summary>
    public async Task<WebLaunchExplanation> StartMachine(WebLaunchRequest? request)
    {
        var session = sessions.Get(Context.ConnectionId);
        WebLaunchEvaluation evaluation = launch.Resolve(request, session);
        if (!evaluation.Succeeded || evaluation.ResolvedPlan is null)
            throw new HubException(FormatLaunchErrors(evaluation.Explanation));
        ResolvedLaunchPlan plan = evaluation.ResolvedPlan;
        bool nativeOs = plan.Scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
        string jobPath = Path.Combine(session.Directory, "job.dub");
        if (!nativeOs && (!File.Exists(jobPath) || new FileInfo(jobPath).Length == 0))
            throw new HubException("Load a .dub job or .json machine configuration before starting.");
        string machineModel = MachineModelFor(plan, evaluation.Profile);
        string mode = plan.WorkMode == LaunchWorkMode.Debug ? "debug" : "full";
        string speed = plan.Tempo switch
        {
            ExecutionSpeed.Original => "original",
            ExecutionSpeed.Virtual => "virtual",
            _ => "max",
        };
        long instructionLimit = plan.Machine.Environment == LaunchEnvironment.NativeOsSession
            ? plan.Limits.NativeInstructionBudget.EffectiveValue
            : plan.Limits.HostedInstructionLimit.EffectiveValue;
        long wallClockLimitMs = plan.Limits.WallClockTimeoutMs.EffectiveValue;
        var active = new WebActiveLaunch(
            plan.Scenario.ToString(),
            plan.PresetId,
            plan.Environment.ToString(),
            plan.Path.ToString(),
            plan.OsFamily.ToString(),
            nativeOs,
            plan.KeepOsReady,
            plan.WorkMode.ToString(),
            plan.Tempo.ToString(),
            plan.JitEnabled,
            plan.Machine.Id.ToString(),
            plan.Machine.ExecutionModel.ToString(),
            plan.Machine.Memory.ToString(),
            plan.Machine.BufferedMemory,
            plan.Machine.HostedSupervisorServices);
        var startCommand = new WorkerCommand("start",
            JobPath: jobPath,
            Mode: mode,
            Speed: speed,
            InstructionLimit: instructionLimit,
            WallClockLimitMs: wallClockLimitMs,
            GuestClock: plan.GuestClock,
            Statistics: plan.CollectStatistics,
            MachineModel: machineModel,
            DecodeMemory: plan.Presentation.DecodeMemory,
            Jit: plan.JitEnabled,
            KeepOsReady: plan.KeepOsReady,
            Quotas: session.Quotas);
        Func<CancellationToken, Task>? prepare = nativeOs
            ? cancellationToken => EnsureNativeOsMachineConfigurationAsync(session, evaluation.Profile, cancellationToken)
            : null;
        await session.StartAsync(startCommand, nativeOs, active, prepare, Context.ConnectionAborted);
        await Clients.Caller.SendAsync("launchState", active);
        return evaluation.Explanation;
    }

    private async Task EnsureNativeOsMachineConfigurationAsync(SessionState session, MachineProfile? profile,
        CancellationToken cancellationToken)
    {
        string jobPath = Path.Combine(session.Directory, "job.dub");
        byte[]? existing = File.Exists(jobPath) ? await File.ReadAllBytesAsync(jobPath, cancellationToken) : null;
        bool existingJson = existing is not null &&
            Encoding.UTF8.GetString(existing).TrimStart('\uFEFF', ' ', '\r', '\n', '\t').StartsWith('{');
        if (existingJson) return;
        string? defaultExample = profile?.DefaultExample;
        if (string.IsNullOrWhiteSpace(defaultExample) ||
            !examples.TryGetPath(defaultExample, out string examplePath))
            throw new HubException("Native OS machine configuration is not available.");
        byte[] staged = await WebExampleAssets.StageAsync(
            await File.ReadAllBytesAsync(examplePath, cancellationToken), examplePath, examples.Root,
            session.Directory, ConfiguredDispakMediaDirectory(), null, cancellationToken);
        if (existing is { Length: > 0 })
        {
            try
            {
                staged = WebExampleAssets.IsDispakConfiguration(staged)
                    ? await WebExampleAssets.AttachDispakJobAsync(staged, existing, session.Directory)
                    : await WebExampleAssets.AttachCardDeckAsync(staged, existing, session.Directory);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or JsonException)
            {
                throw new HubException("The uploaded .dub program cannot be attached to the selected OS: " + ex.Message);
            }
        }
        await File.WriteAllBytesAsync(jobPath, staged, cancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(session.Directory, "machine.json"), staged, cancellationToken);
    }

    private static string MachineModelFor(ResolvedLaunchPlan plan, MachineProfile? profile)
    {
        if (plan.Scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak) return "os-boot";
        if (plan.Scenario == LaunchScenario.StandaloneMachine)
            return plan.Machine.ExecutionModel == MachineExecutionModel.Hardware
                ? "supervisor-hardware" : "supervisor-functional";
        return plan.Machine.Id switch
        {
            MachineConfigurationId.SupervisorFunctionalHosted => "supervisor-functional",
            MachineConfigurationId.SupervisorHardwareHosted => "supervisor-hardware",
            MachineConfigurationId.DubnaBufferedFunctional => "buffered",
            _ => profile?.MachineModel is "dubna" or "hosted" or "buffered" ? profile.MachineModel : "hosted",
        };
    }

    private async Task<string> ResolveLegacyProfileIdAsync(SessionState session, string machineModel,
        CancellationToken cancellationToken)
    {
        if (profiles.TryGet(machineModel, out _)) return machineModel;
        if (machineModel is "os-boot" or "native-boot")
        {
            string machinePath = Path.Combine(session.Directory, "machine.json");
            if (File.Exists(machinePath))
            {
                try
                {
                    byte[] machineContent = await File.ReadAllBytesAsync(machinePath, cancellationToken);
                    if (WebExampleAssets.IsDispakConfiguration(machineContent)) return "dispak";
                }
                catch (Exception ex) when (ex is IOException or JsonException or ArgumentException) { }
            }
            return "os-dubna-card";
        }
        return machineModel;
    }

    private static string FormatLaunchErrors(WebLaunchExplanation explanation)
    {
        IReadOnlyList<WebLaunchIssue> errors = explanation.Errors;
        if (errors.Count == 0) return "The launch configuration is not valid.";
        return "Launch rejected: " + string.Join("; ", errors.Select(issue => issue.Message));
    }

    private static string FormatQueueIssues(IReadOnlyList<QueueIssue> issues)
    {
        if (issues.Count == 0) return "The job was rejected by the session queue.";
        return string.Join("; ", issues.Select(issue => issue.Message));
    }

    /// <summary>Submit a catalog .dub example to the session queue (pre-start or live native OS).</summary>
    public async Task SubmitLiveJob(string exampleId)
    {
        if (!examples.TryGetPath(exampleId, out string path) ||
            !string.Equals(Path.GetExtension(path), ".dub", StringComparison.OrdinalIgnoreCase))
            throw new HubException("Select a .dub example to submit to the loaded OS.");
        byte[] content = await File.ReadAllBytesAsync(path);
        if (content.Length is 0 or > 10_000_000)
            throw new HubException("Select a .dub example up to 10 MB.");
        var session = sessions.Get(Context.ConnectionId);
        WebQueueSubmission result = await session.QueueJobsAsync(
        [new WebJobUpload(Path.GetFileName(path), content)]);
        if (!result.RoutedToWorker) await SendLocalQueueEventsAsync(result);
        if (!result.Succeeded)
            throw new HubException(FormatQueueIssues(result.Issues));
        await Clients.Caller.SendAsync("uploaded", Path.GetFileName(path));
    }

    /// <summary>Backward-compatible single task enqueue; accepts .dub before or during an OS session.</summary>
    public async Task QueueJob(byte[] content, string fileName, string? selectedProfile)
    {
        WebQueueSubmission result = await QueueJobs([new WebJobUpload(fileName, content)], selectedProfile, null);
        if (!result.Succeeded) throw new HubException(FormatQueueIssues(result.Issues));
    }

    /// <summary>Atomic ordered batch enqueue into the session queue (pre-start or live native OS).</summary>
    public async Task<WebQueueSubmission> QueueJobs(WebJobUpload[] files, string? selectedProfile = null, string? commandId = null)
    {
        _ = selectedProfile; // Legacy selector is not used for routing; the queue belongs to the session.
        var session = sessions.Get(Context.ConnectionId);
        WebQueueSubmission result = await session.QueueJobsAsync(files ?? [], commandId);
        if (!result.RoutedToWorker) await SendLocalQueueEventsAsync(result);
        return result;
    }

    private async Task SendLocalQueueEventsAsync(WebQueueSubmission result)
    {
        await Clients.Caller.SendAsync("queueReceipt",
            new QueueReceiptData(result.CommandId, result.Status, result.Receipt, result.Issues.ToArray()));
        await Clients.Caller.SendAsync("queueState", result.Snapshot);
        if (result.Succeeded && result.Receipt is not null)
            foreach (JobSnapshot job in result.Receipt.Jobs)
                await Clients.Caller.SendAsync("jobQueued", job.DisplayName);
    }

    public async Task<SessionSnapshot> PauseQueue()
    {
        var session = sessions.Get(Context.ConnectionId);
        WebQueueOperation result = await session.PauseQueueAsync();
        if (!result.RoutedToWorker && !result.Succeeded)
            throw new HubException(FormatQueueIssues(result.Issues));
        if (!result.RoutedToWorker)
            await Clients.Caller.SendAsync("queueState", result.Snapshot);
        return result.Snapshot;
    }

    public async Task<SessionSnapshot> ResumeQueue()
    {
        var session = sessions.Get(Context.ConnectionId);
        WebQueueOperation result = await session.ResumeQueueAsync();
        if (!result.RoutedToWorker && !result.Succeeded)
            throw new HubException(FormatQueueIssues(result.Issues));
        if (!result.RoutedToWorker)
            await Clients.Caller.SendAsync("queueState", result.Snapshot);
        return result.Snapshot;
    }

    public async Task<SessionSnapshot> RemovePending(string jobId)
    {
        var session = sessions.Get(Context.ConnectionId);
        WebQueueOperation result = await session.RemovePendingAsync(jobId);
        if (!result.RoutedToWorker && !result.Succeeded)
            throw new HubException(FormatQueueIssues(result.Issues));
        if (!result.RoutedToWorker)
            await Clients.Caller.SendAsync("queueState", result.Snapshot);
        return result.Snapshot;
    }

    public async Task<SessionSnapshot> GetSessionSnapshot()
    {
        var session = sessions.Get(Context.ConnectionId);
        WebQueueOperation result = await session.RequestSnapshotAsync();
        if (!result.RoutedToWorker)
            await Clients.Caller.SendAsync("queueState", result.Snapshot);
        return result.Snapshot;
    }

    public WebActiveLaunch? GetLaunchState() => sessions.TryGet(Context.ConnectionId, out SessionState session)
        ? session.ActiveLaunch : null;

    public async Task UploadMedia(byte[] content, string fileName)
    {
        if (content.Length is 0 or > 8_000_000 || content.Length % 6 != 0)
            throw new HubException("Use a dense image of 48-bit words (6 bytes each), up to 8 MB.");
        var session = sessions.Get(Context.ConnectionId);
        string stagedName;
        try
        {
            stagedName = await session.StageMediaAsync(content, fileName, cancellationToken: Context.ConnectionAborted);
        }
        catch (Besm6.Session.Resources.ResourceQuotaExceededException ex)
        {
            throw new HubException(ex.Message);
        }
        catch (IOException ex)
        {
            throw new HubException("Cannot stage the image: " + ex.Message);
        }
        string id = stagedName.StartsWith("media-", StringComparison.Ordinal) &&
                    stagedName.EndsWith(".bin", StringComparison.Ordinal)
            ? stagedName[6..^4]
            : Guid.NewGuid().ToString("N");
        await Clients.Caller.SendAsync("mediaUploaded", new MediaEntry("upload:" + id, Path.GetFileName(fileName), "000000000000", content.Length / 6));
    }
}
