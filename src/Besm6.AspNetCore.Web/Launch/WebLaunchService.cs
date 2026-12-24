using System.Text;
using System.Text.Json;
using Besm6.AspNetCore.Web.Sessions;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Session.Hosting;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Protocol;
using Besm6.Session.Sessions;

namespace Besm6.AspNetCore.Web.Launch;

/// <summary>
/// Trusted Web launch adapter/explain service. It converts the selected legacy profile/scenario and
/// form values into the shared <see cref="LaunchRequest"/>/<see cref="LaunchContext"/>, resolves them
/// with <see cref="LaunchPlanner"/> and never executes a machine or performs I/O outside the session.
/// </summary>
public sealed class WebLaunchService
{
    private readonly MachineProfileCatalog _profiles;
    private readonly ExampleCatalog _examples;
    private readonly LaunchPlanner _planner;

    public WebLaunchService(MachineProfileCatalog profiles, ExampleCatalog examples)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(examples);
        _profiles = profiles;
        _examples = examples;
        _planner = new LaunchPlanner(profiles);
    }

    public IReadOnlyList<WebScenarioDescriptor> GetScenarios() =>
    [
        new("hosted", "hosted", nameof(LaunchScenario.HostedDubna),
            "Programs of Dubna — no OS boot"),
        new("os-dubna", "os-dubna", nameof(LaunchScenario.OsDubna), "OS Dubna"),
        new("os-dispak", "dispak", nameof(LaunchScenario.OsDispak), "OS Dispak"),
        new("standalone", "supervisor-hardware", nameof(LaunchScenario.StandaloneMachine), "Standalone machine"),
    ];

    public WebLaunchExplanation Explain(WebLaunchRequest? request, SessionState? session = null) =>
        Resolve(request, session).Explanation;

    /// <summary>Maps a legacy Command("start") shape onto the trusted launch request.</summary>
    public WebLaunchRequest FromLegacyStartCommand(WorkerCommand command, string? profileId = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        bool nativeOsProfile = !string.IsNullOrWhiteSpace(profileId) &&
            _profiles.TryGet(profileId, out MachineProfile? profile) &&
            ProfileScenario(profile) is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
        return new WebLaunchRequest
        {
            ProfileId = profileId,
            Mode = command.Mode,
            Speed = command.Speed,
            InstructionLimit = command.InstructionLimit,
            // Legacy Worker ignored the wall-clock timeout for native OS runs; keep that behavior
            // instead of turning an old idle form value into a strict planner error.
            WallClockLimitMs = nativeOsProfile ? null : command.WallClockLimitMs,
            GuestClock = command.GuestClock,
            Statistics = command.Statistics,
            DecodeMemory = command.DecodeMemory,
            Jit = command.Jit,
            KeepOsReady = command.KeepOsReady,
        };
    }

    public WebLaunchEvaluation Resolve(WebLaunchRequest? request, SessionState? session = null)
    {
        request ??= new WebLaunchRequest();
        var customIssues = new List<LaunchIssue>();
        (string profileId, MachineProfile? profile, bool invalidScenario) = ResolveProfile(request);
        if (invalidScenario)
        {
            customIssues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidScenario, LaunchIssueSeverity.Error,
                "scenario", ("scenario", request.Scenario ?? "")));
            return Failure(customIssues, null, null);
        }
        LaunchScenario selectedScenario = profile is not null
            ? ProfileScenario(profile)
            : ParseScenario(request.Scenario) ?? LaunchScenario.HostedDubna;

        var resources = new List<LaunchResourceReference>();
        var metadata = new Dictionary<string, LaunchResourceMetadata>(StringComparer.Ordinal);
        MachineFileParameters? machineFile = null;
        bool machineFileFromSession = false;

        byte[]? sessionJob = null;
        string? sessionJobPath = null;
        bool sessionJobIsJson = false;
        if (session is not null)
        {
            string path = Path.Combine(session.Directory, "job.dub");
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                if (info.Length is > 0 and <= 20_000_000)
                {
                    sessionJob = File.ReadAllBytes(path);
                    sessionJobPath = path;
                    sessionJobIsJson = LooksLikeJson(sessionJob);
                }
            }
        }

        byte[]? catalogJob = null;
        string? catalogJobPath = null;
        if (request.ExampleId is not null && _examples.TryGetPath(request.ExampleId, out string examplePath) &&
            File.Exists(examplePath))
        {
            var info = new FileInfo(examplePath);
            if (info.Length is > 0 and <= 20_000_000)
            {
                catalogJob = File.ReadAllBytes(examplePath);
                catalogJobPath = examplePath;
            }
        }

        byte[]? machineJson = null;
        string? machineSource = null;
        if (sessionJob is not null && sessionJobIsJson)
        {
            machineJson = sessionJob;
            machineSource = "session";
        }
        else if (catalogJob is not null && LooksLikeJson(catalogJob))
        {
            machineJson = catalogJob;
            machineSource = "example";
        }
        else if (selectedScenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak && profile is not null &&
                 profile.DefaultExample is not null &&
                 _examples.TryGetPath(profile.DefaultExample, out string defaultPath) &&
                 File.Exists(defaultPath))
        {
            machineJson = File.ReadAllBytes(defaultPath);
            machineSource = "profile";
        }

        if (machineJson is not null)
        {
            machineFile = ParseMachineFile(machineJson);
            machineFileFromSession = machineSource == "session";
            string resourceId = machineSource == "session" ? "machine-session"
                : machineSource == "example" ? "machine-example" : "machine-profile";
            AddResource(resources, metadata, resourceId, LaunchResourceKind.MachineConfiguration,
                machineJson.Length, LaunchResourceFormat.MachineJson, displayName: "machine.json");
            AddConfiguredJobResources(machineJson, session?.Directory, resources, metadata);
            if (selectedScenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak)
            {
                LaunchOsFamily expected = selectedScenario == LaunchScenario.OsDubna
                    ? LaunchOsFamily.Dubna : LaunchOsFamily.Dispak;
                LaunchOsFamily actual = machineFile?.NativeOsFamily ?? LaunchOsFamily.None;
                if (actual != expected)
                {
                    customIssues.Add(LaunchIssue.Create(LaunchIssueCode.OsFamilyMismatch,
                        LaunchIssueSeverity.Error, "machineFile.nativeOsFamily",
                        ("scenario", selectedScenario.ToString()),
                        ("expectedOsFamily", expected.ToString()),
                        ("machineOsFamily", actual.ToString())));
                }
            }
        }
        else if (selectedScenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak)
        {
            customIssues.Add(LaunchIssue.Create(LaunchIssueCode.ResourceNotFound, LaunchIssueSeverity.Error,
                "profile.defaultExample", ("id", profile?.DefaultExample ?? ""),
                ("kind", LaunchResourceKind.MachineConfiguration.ToString())));
        }

        bool osScenario = selectedScenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
        if (sessionJob is not null && !sessionJobIsJson)
        {
            string id = "program";
            AddResource(resources, metadata, id, osScenario ? LaunchResourceKind.Job : LaunchResourceKind.Program,
                sessionJob.Length, LaunchResourceFormat.Dub, "job.dub",
                sessionJobPath is not null && RequiresHostedToolchain(sessionJobPath));
        }
        else if (sessionJob is null && catalogJob is not null && !LooksLikeJson(catalogJob))
        {
            AddResource(resources, metadata, "example", osScenario ? LaunchResourceKind.Job : LaunchResourceKind.Program,
                catalogJob.Length, LaunchResourceFormat.Dub, request.ExampleId,
                catalogJobPath is not null && RequiresHostedToolchain(catalogJobPath));
        }

        if (!osScenario && machineJson is null && session?.ActiveLaunch is null)
        {
            // No resource reference is required for planning; the worker validates the uploaded file.
        }

        if (session is not null)
        {
            SessionSnapshot snapshot = session.QueueSnapshot;
            foreach (JobSnapshot job in snapshot.Jobs
                         .Where(job => job.Status is JobStatus.Pending or JobStatus.Submitted
                             or JobStatus.Running or JobStatus.DrainingOutput)
                         .OrderBy(job => job.Order))
            {
                long? size = null;
                bool requiresToolchain = false;
                if (IsSafeStagedName(job.ContentId))
                {
                    string stagedPath = Path.Combine(session.Directory, job.ContentId);
                    if (File.Exists(stagedPath))
                    {
                        size = new FileInfo(stagedPath).Length;
                        requiresToolchain = RequiresHostedToolchain(stagedPath);
                    }
                }
                AddResource(resources, metadata, "queue:" + job.JobId, LaunchResourceKind.Job,
                    size, LaunchResourceFormat.Dub, job.DisplayName, requiresToolchain);
            }
        }

        var jobOptions = new JobOptions("dub", MachineModel: null, request.Speed, request.Mode,
            request.InstructionLimit, request.GuestClock, request.Statistics, request.AutoRefresh,
            request.DecodeMemory, request.Jit);
        var callOverrides = new LaunchOverrides { WallClockTimeoutMs = request.WallClockLimitMs };
        LaunchRequest launchRequest = LegacyLaunchAdapter.FromProfile(_profiles, profileId, jobOptions,
            callOverrides, machineFile, resources, action: null, keepOsReady: request.KeepOsReady);

        HostCapabilities host = new(Platform: HostPlatform.Desktop);
        var context = new LaunchContext
        {
            Host = host,
            Quotas = session?.Quotas ?? new HostQuotaPolicy(),
            ResourceMetadata = metadata,
        };
        LaunchResolution resolution = _planner.Resolve(launchRequest, context);
        return BuildEvaluation(resolution, profile, customIssues, session);
    }

    private WebLaunchEvaluation BuildEvaluation(LaunchResolution resolution, MachineProfile? profile,
        List<LaunchIssue> customIssues, SessionState? session)
    {
        var issues = new List<WebLaunchIssue>();
        foreach (LaunchIssue issue in resolution.Issues) issues.Add(ToWebIssue(issue));
        foreach (LaunchIssue issue in customIssues) issues.Add(ToWebIssue(issue));
        bool succeeded = resolution.Plan is not null &&
            !issues.Any(issue => issue.Severity == nameof(LaunchIssueSeverity.Error));
        WebLaunchPlan? plan = resolution.Plan is null ? null : ToWebPlan(resolution.Plan);
        var capabilities = resolution.Capabilities.Options
            .Select(option => new WebLaunchOptionCapability(option.Option.ToString(), option.Available,
                option.ReasonCode?.ToString(), option.Field, option.Parameters))
            .ToArray();
        LaunchSessionCapabilities sessionCaps = resolution.Capabilities.Session;
        var sessionState = new WebLaunchSessionCapabilities(
            sessionCaps.SupportsLiveQueue,
            sessionCaps.CanAcceptJobsBeforeBoot,
            sessionCaps.CanAcceptJobsWhileBooting,
            sessionCaps.CanAcceptJobsWhileBusy,
            sessionCaps.CanReuseAfterQueue,
            IsLive: session?.IsLiveQueueRoute ?? false,
            Revision: session?.QueueRevision ?? 0);
        string text = LaunchExplanationFormatter.Format(
            new LaunchResolution(resolution.Plan, resolution.Issues, resolution.Capabilities));
        if (customIssues.Count > 0)
        {
            var builder = new StringBuilder(text);
            foreach (LaunchIssue issue in customIssues)
            {
                builder.Append("  [").Append(issue.Severity).Append("] ").Append(issue.Code)
                    .Append(" field=").AppendLine(issue.Field);
            }
            text = builder.ToString();
        }
        var explanation = new WebLaunchExplanation(succeeded, plan, issues, capabilities, sessionState, text);
        return new WebLaunchEvaluation(succeeded, succeeded ? resolution.Plan : null, explanation, profile);
    }

    private WebLaunchEvaluation Failure(List<LaunchIssue> issues, MachineProfile? profile, WebLaunchPlan? plan)
    {
        WebLaunchIssue[] converted = issues.Select(ToWebIssue).ToArray();
        var sessionCaps = new WebLaunchSessionCapabilities(false, false, false, false, false, false, 0);
        var explanation = new WebLaunchExplanation(false, plan, converted, [], sessionCaps,
            string.Join(Environment.NewLine, converted.Select(issue => $"[{issue.Severity}] {issue.Message}")));
        return new WebLaunchEvaluation(false, null, explanation, profile);
    }

    private (string ProfileId, MachineProfile? Profile, bool InvalidScenario) ResolveProfile(WebLaunchRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.ProfileId))
        {
            string requested = request.ProfileId.Trim();
            if (_profiles.TryGet(requested, out MachineProfile? direct))
                return (direct.Id, direct, false);
            return (requested, null, false);
        }
        if (!string.IsNullOrWhiteSpace(request.Scenario))
        {
            if (!TryScenarioProfileId(request.Scenario, out string? mapped))
                return (request.Scenario, null, true);
            if (_profiles.TryGet(mapped!, out MachineProfile? scenarioProfile))
                return (scenarioProfile.Id, scenarioProfile, false);
            return (mapped!, null, false);
        }
        if (_profiles.TryGet("hosted", out MachineProfile? hosted))
            return (hosted.Id, hosted, false);
        return ("hosted", null, false);
    }

    private static bool TryScenarioProfileId(string scenario, out string? profileId)
    {
        string value = scenario.Trim();
        if (Enum.TryParse(scenario, ignoreCase: true, out LaunchScenario parsed) && Enum.IsDefined(parsed))
        {
            profileId = ScenarioProfileId(parsed);
            return true;
        }
        profileId = value.ToLowerInvariant() switch
        {
            "hosted" or "hosted-dubna" or "hosteddubna" or "programs" => "hosted",
            "os-dubna" or "osdubna" => "os-dubna",
            "os-dispak" or "osdispak" or "dispak" => "dispak",
            "standalone" or "standalone-machine" or "standalonemachine" => "supervisor-hardware",
            _ => null,
        };
        return profileId is not null;
    }

    private static string ScenarioProfileId(LaunchScenario scenario) => scenario switch
    {
        LaunchScenario.HostedDubna => "hosted",
        LaunchScenario.OsDubna => "os-dubna",
        LaunchScenario.OsDispak => "dispak",
        LaunchScenario.StandaloneMachine => "supervisor-hardware",
        _ => "hosted",
    };

    private static LaunchScenario? ParseScenario(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (Enum.TryParse(text.Trim(), ignoreCase: true, out LaunchScenario scenario) &&
            Enum.IsDefined(scenario)) return scenario;
        return null;
    }

    private static LaunchScenario ProfileScenario(MachineProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.Scenario) &&
            Enum.TryParse(profile.Scenario, ignoreCase: true, out LaunchScenario scenario) &&
            Enum.IsDefined(scenario))
            return scenario;
        if (string.Equals(profile.OsFamily, nameof(LaunchOsFamily.Dispak), StringComparison.OrdinalIgnoreCase))
            return LaunchScenario.OsDispak;
        if (profile.OsProfile || string.Equals(profile.OsFamily, nameof(LaunchOsFamily.Dubna),
                StringComparison.OrdinalIgnoreCase) || profile.MachineModel is "os-boot" or "native-boot")
            return LaunchScenario.OsDubna;
        if (profile.MachineModel is "supervisor-hardware" or "native") return LaunchScenario.StandaloneMachine;
        return LaunchScenario.HostedDubna;
    }

    private static bool LooksLikeJson(byte[] content)
    {
        string text = Encoding.UTF8.GetString(content).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        return text.StartsWith('{');
    }

    private static bool RequiresHostedToolchain(string path)
    {
        try { return DubnaLoader.RequiresHostedSupervisorToolchain(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or FormatException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsSafeStagedName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        string.Equals(name, Path.GetFileName(name), StringComparison.Ordinal) &&
        name is not "." and not "..";

    private static void AddResource(List<LaunchResourceReference> resources,
        Dictionary<string, LaunchResourceMetadata> metadata, string id, LaunchResourceKind kind,
        long? sizeBytes, LaunchResourceFormat format, string? displayName, bool requiresToolchain = false)
    {
        if (metadata.ContainsKey(id)) return;
        resources.Add(new LaunchResourceReference(id, kind, displayName));
        metadata[id] = new LaunchResourceMetadata(id, kind, Exists: true, SizeBytes: sizeBytes,
            Format: format, RequiresHostedSupervisorToolchain: requiresToolchain);
    }

    private static void AddConfiguredJobResources(byte[] machineJson, string? sessionDirectory,
        List<LaunchResourceReference> resources, Dictionary<string, LaunchResourceMetadata> metadata)
    {
        try
        {
            string text = Encoding.UTF8.GetString(machineJson).TrimStart('\uFEFF');
            using JsonDocument document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("jobs", out JsonElement jobs) ||
                jobs.ValueKind != JsonValueKind.Array) return;
            int index = 0;
            foreach (JsonElement job in jobs.EnumerateArray())
            {
                index++;
                string? file = job.ValueKind == JsonValueKind.Object &&
                    job.TryGetProperty("file", out JsonElement fileElement) &&
                    fileElement.ValueKind == JsonValueKind.String ? fileElement.GetString() : null;
                string? name = job.ValueKind == JsonValueKind.Object &&
                    job.TryGetProperty("name", out JsonElement nameElement) &&
                    nameElement.ValueKind == JsonValueKind.String ? nameElement.GetString() : null;
                long? size = null;
                bool requiresToolchain = false;
                if (file is not null && sessionDirectory is not null && IsSafeStagedName(file))
                {
                    string path = Path.Combine(sessionDirectory, file);
                    if (File.Exists(path))
                    {
                        size = new FileInfo(path).Length;
                        requiresToolchain = RequiresHostedToolchain(path);
                    }
                }
                AddResource(resources, metadata, $"machine-job:{index}", LaunchResourceKind.Job, size,
                    LaunchResourceFormat.Dub, name ?? file ?? $"job-{index}", requiresToolchain);
            }
        }
        catch (JsonException) { }
    }

    private static MachineFileParameters? ParseMachineFile(byte[] content)
    {
        string text = Encoding.UTF8.GetString(content).TrimStart('\uFEFF');
        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            MachineExecutionModel? executionModel = null;
            string? modelText = ReadString(root, "executionModel");
            if (string.Equals(modelText, "functional", StringComparison.OrdinalIgnoreCase))
                executionModel = MachineExecutionModel.Functional;
            else if (string.Equals(modelText, "hardware", StringComparison.OrdinalIgnoreCase))
                executionModel = MachineExecutionModel.Hardware;
            ExecutionSpeed? speed = null;
            if (ExecutionSpeedNames.TryParse(ReadString(root, "speed"), out ExecutionSpeed parsedSpeed))
                speed = parsedSpeed;
            LaunchMemoryConfiguration? memory = ParseMemory(ReadString(root, "memoryConfiguration"));
            LaunchOsFamily? family = null;
            string? nativeOs = ReadString(root, "nativeOs")?.Trim().ToLowerInvariant();
            if (nativeOs is not null)
            {
                family = nativeOs switch
                {
                    "dubna" or "os" or "os-dubna" => LaunchOsFamily.Dubna,
                    "dispak" or "os-dispak" => LaunchOsFamily.Dispak,
                    _ => LaunchOsFamily.None,
                };
            }
            long? instructionLimit = null;
            if (root.TryGetProperty("instructionLimit", out JsonElement limitElement) &&
                limitElement.ValueKind == JsonValueKind.Number && limitElement.TryGetInt64(out long limit))
                instructionLimit = limit;
            bool? drum25 = ReadBool(root, "drum25");
            bool? hasTiming = root.TryGetProperty("timing", out JsonElement timing)
                ? timing.ValueKind == JsonValueKind.Object : null;
            bool? hasMedia = null;
            bool? hasJobs = null;
            if (root.TryGetProperty("devices", out JsonElement devices) && devices.ValueKind == JsonValueKind.Object)
            {
                if (devices.TryGetProperty("media", out JsonElement media))
                    hasMedia = media.ValueKind == JsonValueKind.Array && media.GetArrayLength() > 0;
                if (devices.TryGetProperty("paperTapes", out JsonElement tapes))
                    hasMedia = (hasMedia ?? false) ||
                        (tapes.ValueKind == JsonValueKind.Array && tapes.GetArrayLength() > 0);
            }
            if (root.TryGetProperty("jobs", out JsonElement jobs))
                hasJobs = jobs.ValueKind == JsonValueKind.Array && jobs.GetArrayLength() > 0;
            bool? hasBootImage = root.TryGetProperty("bootImage", out JsonElement bootImage)
                ? bootImage.ValueKind == JsonValueKind.Object : null;
            string? readyMarker = ReadString(root, "readyMarker");
            bool? hasReadyMarker = readyMarker is null ? null : !string.IsNullOrWhiteSpace(readyMarker);
            HardwareClockBasis? clockProfile = ParseClock(ReadString(root, "hardwareClockProfile"));
            NativeOsDeviceTimingPreset? deviceProfile = ParseDeviceProfile(ReadString(root, "nativeOsDeviceProfile"));
            return new MachineFileParameters(executionModel, speed, memory, family, instructionLimit, drum25,
                hasTiming, hasMedia, hasJobs, hasBootImage, hasReadyMarker, clockProfile, deviceProfile);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static LaunchMemoryConfiguration? ParseMemory(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "classical32k" => LaunchMemoryConfiguration.Classical32K,
        "dubna128k" => LaunchMemoryConfiguration.Dubna128K,
        "extended512k" => LaunchMemoryConfiguration.Extended512K,
        _ => null,
    };

    private static HardwareClockBasis? ParseClock(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "book110" => HardwareClockBasis.Book110,
        "toii100" => HardwareClockBasis.ToIi100,
        _ => null,
    };

    private static NativeOsDeviceTimingPreset? ParseDeviceProfile(string? text) => text?.Trim().ToLowerInvariant()
        switch
        {
            "transcript" => NativeOsDeviceTimingPreset.Transcript,
            "historical" => NativeOsDeviceTimingPreset.Historical,
            _ => null,
        };

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() : null;

    private static bool? ReadBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? element.GetBoolean() : null;

    private static WebLaunchIssue ToWebIssue(LaunchIssue issue) =>
        new(issue.Code.ToString(), issue.Severity.ToString(), issue.Field, issue.Parameters,
            FormatMessage(issue.Code.ToString(), issue.Field, issue.Parameters));

    private static string FormatMessage(string code, string field, IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters is null || parameters.Count == 0) return $"{code} ({field})";
        string details = string.Join(", ", parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={pair.Value}"));
        return $"{code} ({field}): {details}";
    }

    private static WebLaunchPlan ToWebPlan(ResolvedLaunchPlan plan)
    {
        bool native = plan.Machine.Environment == LaunchEnvironment.NativeOsSession;
        ResolvedLimit instruction = native ? plan.Limits.NativeInstructionBudget : plan.Limits.HostedInstructionLimit;
        return new WebLaunchPlan
        {
            Scenario = plan.Scenario.ToString(),
            PresetId = plan.PresetId,
            PresetVersion = plan.PresetVersion,
            Environment = plan.Environment.ToString(),
            ExecutionPath = plan.Path.ToString(),
            OsFamily = plan.OsFamily.ToString(),
            MachineConfiguration = plan.Machine.Id.ToString(),
            Cpu = plan.Machine.Cpu.ToString(),
            Memory = plan.Machine.Memory.ToString(),
            ExecutionModel = plan.Machine.ExecutionModel.ToString(),
            TimingKind = plan.Machine.Timing.Kind.ToString(),
            BufferedMemory = plan.Machine.BufferedMemory,
            HostedSupervisorServices = plan.Machine.HostedSupervisorServices,
            DevicePreset = plan.Machine.Devices.Preset.ToString(),
            IncludesMedia = plan.Machine.Devices.IncludesMedia,
            IncludesCardReader = plan.Machine.Devices.IncludesCardReader,
            IncludesPaperTapeReader = plan.Machine.Devices.IncludesPaperTapeReader,
            Drum25 = plan.Machine.Devices.Drum25,
            HasBootImage = plan.Machine.Devices.HasBootImage,
            HasReadyMarker = plan.Machine.Devices.HasReadyMarker,
            Tempo = plan.Tempo.ToString(),
            JitEnabled = plan.JitEnabled,
            WorkMode = plan.WorkMode.ToString(),
            Action = plan.Action.ToString(),
            KeepOsReady = plan.KeepOsReady,
            GuestClock = plan.GuestClock,
            CollectStatistics = plan.CollectStatistics,
            AutoRefresh = plan.Presentation.AutoRefresh,
            DecodeMemory = plan.Presentation.DecodeMemory,
            InstructionLimit = instruction.EffectiveValue,
            InstructionLimitUnlimited = instruction.IsUnlimited,
            WallClockTimeoutMs = plan.Limits.WallClockTimeoutMs.EffectiveValue,
            WallClockTimeoutUnlimited = plan.Limits.WallClockTimeoutMs.IsUnlimited,
            MaxPendingJobs = plan.Quotas.MaxPendingJobs,
            MaxJobBytes = plan.Quotas.MaxJobBytes,
            MaxStagedInputBytes = plan.Quotas.MaxStagedInputBytesPerSession,
            ResourceIds = plan.Resources.Select(resource => resource.Id).ToArray(),
        };
    }
}
