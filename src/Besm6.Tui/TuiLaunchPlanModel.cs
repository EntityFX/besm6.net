using System.Globalization;
using System.Text.Json;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Tui;

/// <summary>Inputs of one TUI launch preview resolved by the shared planner.</summary>
public sealed record TuiLaunchPlanInput(
    string ProfileId,
    JobOptions? JobOptions,
    string Speed,
    string Mode,
    long InstructionLimit,
    long WallClockLimitMs,
    bool GuestClock,
    bool Statistics,
    bool Jit,
    bool DecodeMemory,
    bool AutoRefresh,
    bool KeepOsReady,
    IReadOnlyList<string>? QueuedJobs = null,
    MachineFileParameters? MachineFile = null);

/// <summary>Result of a TUI launch plan preview; never throws for user-facing validation errors.</summary>
public sealed record TuiLaunchPlanPreview(LaunchResolution? Resolution, string? InputError = null)
{
    public bool Succeeded => InputError is null && Resolution is { Succeeded: true };

    public ResolvedLaunchPlan? Plan => Resolution?.Plan;

    public static TuiLaunchPlanPreview Failed(string message) => new(null, message);
}

/// <summary>
/// TUI glue over <see cref="LaunchPlanner"/> and <see cref="LegacyLaunchAdapter"/>: maps controls
/// and the staged machine configuration to a typed launch request and formats the resolved plan.
/// </summary>
public static class TuiLaunchPlanning
{
    /// <summary>Resolves the typed scenario for a legacy profile ID or alias through the planner adapter.</summary>
    public static LaunchScenario ResolveScenario(MachineProfileCatalog catalog, string profileId,
        JobOptions? importedJobOptions = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        LaunchRequest request = LegacyLaunchAdapter.FromProfile(catalog, profileId, importedJobOptions);
        return request.Scenario ?? LaunchScenario.HostedDubna;
    }

    /// <summary>Builds and resolves the launch plan for the current TUI controls without starting a machine.</summary>
    public static TuiLaunchPlanPreview Preview(MachineProfileCatalog catalog, TuiLaunchPlanInput input,
        LaunchContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(input);
        if (!ExecutionSpeedNames.TryParse(input.Speed, out ExecutionSpeed speed))
            return TuiLaunchPlanPreview.Failed("Темп: выберите max, original или virtual.");
        if (input.Mode is not ("full" or "debug"))
            return TuiLaunchPlanPreview.Failed("Режим: выберите full или debug.");
        if (input.InstructionLimit < 0)
            return TuiLaunchPlanPreview.Failed("Лимит команд: не может быть отрицательным.");
        if (input.WallClockLimitMs < 0)
            return TuiLaunchPlanPreview.Failed("Лимит времени: не может быть отрицательным.");

        LaunchRequest probe = LegacyLaunchAdapter.FromProfile(catalog, input.ProfileId, input.JobOptions,
            machineFile: input.MachineFile);
        LaunchScenario scenario = probe.Scenario ?? LaunchScenario.HostedDubna;
        bool isOs = scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;

        var resources = new List<LaunchResourceReference>();
        var metadata = context?.ResourceMetadata is { Count: > 0 } existing
            ? new Dictionary<string, LaunchResourceMetadata>(existing, StringComparer.Ordinal)
            : new Dictionary<string, LaunchResourceMetadata>(StringComparer.Ordinal);
        if (isOs && input.QueuedJobs is { Count: > 0 } queued)
        {
            for (int index = 0; index < queued.Count; index++)
            {
                string id = "job" + index.ToString(CultureInfo.InvariantCulture);
                resources.Add(new LaunchResourceReference(id, LaunchResourceKind.Job, queued[index]));
                metadata[id] = new LaunchResourceMetadata(id, LaunchResourceKind.Job, Exists: true,
                    SizeBytes: 0, Format: LaunchResourceFormat.Dub);
            }
        }

        var overrides = new LaunchOverrides
        {
            Tempo = speed,
            WorkMode = input.Mode == "debug" ? LaunchWorkMode.Debug : LaunchWorkMode.Full,
            Jit = input.Jit,
            GuestClock = input.GuestClock,
            Statistics = input.Statistics,
            AutoRefresh = input.AutoRefresh,
            DecodeMemory = input.DecodeMemory,
            KeepOsReady = input.KeepOsReady,
            WallClockTimeoutMs = input.WallClockLimitMs,
        };
        overrides = isOs
            ? overrides with { NativeInstructionBudget = input.InstructionLimit }
            : overrides with { HostedInstructionLimit = input.InstructionLimit };

        LaunchRequest request = LegacyLaunchAdapter.FromProfile(catalog, input.ProfileId,
            importedJobOptions: input.JobOptions,
            callOverrides: overrides,
            machineFile: input.MachineFile,
            resources: resources,
            keepOsReady: input.KeepOsReady);
        LaunchContext effectiveContext = (context ?? new LaunchContext()) with { ResourceMetadata = metadata };
        var planner = new LaunchPlanner(catalog);
        return new TuiLaunchPlanPreview(planner.Resolve(request, effectiveContext));
    }
}

/// <summary>Maps a staged machine JSON to explicit planner machine-file parameters (same rules as CLI launch).</summary>
public static class TuiMachineFileDescriptor
{
    public static MachineFileParameters Describe(MachineJobConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        LaunchOsFamily? family = configuration.NativeOs?.Trim().ToLowerInvariant() switch
        {
            "dubna" or "os" or "os-dubna" => LaunchOsFamily.Dubna,
            "dispak" or "os-dispak" => LaunchOsFamily.Dispak,
            _ => null,
        };
        LaunchMemoryConfiguration memory = configuration.MemoryConfiguration.ToLowerInvariant() switch
        {
            "extended512k" => LaunchMemoryConfiguration.Extended512K,
            "dubna128k" => LaunchMemoryConfiguration.Dubna128K,
            _ => LaunchMemoryConfiguration.Classical32K,
        };
        MachineExecutionModel model = configuration.ParseExecutionModel();
        ExecutionSpeed speed = configuration.ParseSpeed();
        HardwareClockBasis? clock = Enum.TryParse(configuration.HardwareClockProfile, ignoreCase: true,
            out HardwareClockBasis parsedClock) ? parsedClock : null;
        NativeOsDeviceTimingPreset? device = Enum.TryParse(configuration.NativeOsDeviceProfile, ignoreCase: true,
            out NativeOsDeviceTimingPreset parsedDevice) ? parsedDevice : null;
        return new MachineFileParameters(
            ExecutionModel: model,
            Speed: speed,
            MemoryConfiguration: memory,
            NativeOsFamily: family,
            InstructionLimit: configuration.InstructionLimit > 0 ? configuration.InstructionLimit : null,
            Drum25: configuration.Drum25,
            HasTiming: configuration.Timing is not null,
            HasMedia: configuration.Devices?.Media.Count > 0,
            HasJobs: configuration.Jobs.Count > 0,
            HasBootImage: configuration.BootImage is not null,
            HasReadyMarker: !string.IsNullOrWhiteSpace(configuration.ReadyMarker),
            HardwareClockProfile: clock,
            NativeOsDeviceProfile: device);
    }

    public static MachineFileParameters? TryLoad(string path, out string? error)
    {
        error = null;
        if (!File.Exists(path)) return null;
        try
        {
            return Describe(MachineJobConfiguration.Load(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or ArgumentException or InvalidOperationException)
        {
            error = ex.Message;
            return null;
        }
    }
}

/// <summary>Russian TUI rendering of resolved launch plans, option availability and structured issues.</summary>
public static class TuiLaunchPlanFormatting
{
    public static List<string> FormatSummary(TuiLaunchPlanPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.InputError is { Length: > 0 } inputError)
            return ["[red]✖ План не разрешён:[/] " + TuiFormatting.Escape(inputError)];
        LaunchResolution? resolution = preview.Resolution;
        if (resolution is null)
            return ["[red]✖ План не разрешён.[/]"];

        var lines = new List<string>();
        if (resolution.Plan is { } plan) AppendPlan(lines, plan, resolution);

        if (resolution.Warnings.Count > 0)
        {
            lines.Add("[yellow]Предупреждения плана:[/]");
            foreach (LaunchIssue warning in resolution.Warnings)
                lines.Add("  [yellow]![/] " + TuiFormatting.Escape(DescribeIssue(warning)));
        }
        if (resolution.Errors.Count > 0)
        {
            lines.Add("[red]Ошибки плана:[/]");
            foreach (LaunchIssue error in resolution.Errors)
                lines.Add("  [red]✖[/] " + TuiFormatting.Escape(DescribeIssue(error)));
        }
        if (resolution.Issues.Count > 0 &&
            resolution.Errors.Count == 0 && resolution.Warnings.Count == 0)
        {
            foreach (LaunchIssue info in resolution.Issues)
                lines.Add("[dim]· " + TuiFormatting.Escape(DescribeIssue(info)) + "[/]");
        }
        return lines;
    }

    private static void AppendPlan(List<string> lines, ResolvedLaunchPlan plan, LaunchResolution resolution)
    {
        lines.Add($"[bold cyan]Итог плана[/] · {TuiFormatting.Escape(DescribeScenario(plan.Scenario))}" +
                  (plan.PresetId is { Length: > 0 } preset
                      ? $" · [dim]профиль[/] {TuiFormatting.Escape(preset)}" +
                        (plan.PresetVersion is { } version
                            ? $" [dim]v{version.ToString(CultureInfo.InvariantCulture)}[/]"
                            : "")
                      : ""));
        lines.Add($"[dim]Окружение:[/] {TuiFormatting.Escape(DescribeEnvironment(plan))}");
        lines.Add($"[dim]Путь:[/] {TuiFormatting.Escape(DescribePath(plan.Path))}");
        lines.Add($"[dim]Модель исполнения:[/] {TuiFormatting.Escape(DescribeExecutionModel(plan.Machine))}");
        lines.Add($"[dim]Память:[/] {TuiFormatting.Escape(DescribeMemory(plan.Machine))}");
        lines.Add($"[dim]Устройства:[/] {TuiFormatting.Escape(DescribeDevices(plan.Machine.Devices))}");
        lines.Add($"[dim]Темп:[/] {TuiFormatting.Escape(DescribeTempo(plan.Tempo))} · " +
                  $"[dim]JIT:[/] {(plan.JitEnabled ? "включён" : "выключен")} · " +
                  $"[dim]режим:[/] {(plan.WorkMode == LaunchWorkMode.Debug ? "отладка" : "полный")}");
        lines.Add($"[dim]Лимиты:[/] {TuiFormatting.Escape(DescribeLimits(plan.Limits))}");
        lines.Add($"[dim]Действие:[/] {TuiFormatting.Escape(DescribeAction(plan.Action))}" +
                  $"; [dim]после очереди:[/] {TuiFormatting.Escape(DescribeAfterQueue(plan))}");
        lines.Add($"[dim]Очередь ОС:[/] {TuiFormatting.Escape(DescribeSessionCapabilities(resolution.Capabilities.Session))}");

        List<LaunchOptionCapability> unavailable = resolution.Capabilities.Options
            .Where(option => !option.Available)
            .ToList();
        if (unavailable.Count > 0)
        {
            lines.Add("[dim]Недоступные опции:[/]");
            foreach (IGrouping<string, LaunchOptionCapability> group in unavailable
                         .GroupBy(option => option.ReasonCode?.ToString() ?? "Unavailable"))
            {
                LaunchOptionCapability first = group.First();
                string names = string.Join(", ", group.Select(option => DescribeOption(option.Option)));
                lines.Add($"  [yellow]•[/] {TuiFormatting.Escape(names)} — " +
                          TuiFormatting.Escape(DescribeOptionReason(first)));
            }
        }
    }

    public static string DescribeScenario(LaunchScenario scenario) => scenario switch
    {
        LaunchScenario.HostedDubna => "программа Дубны (hosted, без загрузки ОС)",
        LaunchScenario.OsDubna => "ОС Дубна",
        LaunchScenario.OsDispak => "ОС Диспак",
        LaunchScenario.StandaloneMachine => "самостоятельная машина",
        _ => scenario.ToString(),
    };

    public static string DescribeEnvironment(ResolvedLaunchPlan plan) => plan.Environment switch
    {
        LaunchEnvironment.HostedSession => "Hosted-Дубна (сервисы и экстракоды эмулятора, ОС не загружается)",
        LaunchEnvironment.Hybrid => "гибридное: " +
            (plan.Machine.ExecutionModel == MachineExecutionModel.Hardware
                ? "аппаратная модель + hosted-инструментарий супервизора"
                : "CPU Supervisor + hosted-сервисы супервизора"),
        LaunchEnvironment.StandaloneMachine => "самостоятельная машина (гостевая ОС не загружается)",
        LaunchEnvironment.NativeOsSession => plan.OsFamily switch
        {
            LaunchOsFamily.Dubna => "настоящая гостевая ОС Дубна (native boot)",
            LaunchOsFamily.Dispak => "настоящая гостевая ОС Диспак (native boot)",
            _ => "настоящая гостевая ОС",
        },
        _ => plan.Environment.ToString(),
    };

    public static string DescribePath(LaunchExecutionPath path) => path switch
    {
        LaunchExecutionPath.HostedRunSession => "Hosted-сессия исполнения",
        LaunchExecutionPath.HostedSupervisorMachine => "Hosted-машина Supervisor",
        LaunchExecutionPath.HostedHardwareSupervisor => "Аппаратный Supervisor с hosted-инструментарием",
        LaunchExecutionPath.StandaloneHardwareSupervisor => "Автономный аппаратный Supervisor",
        LaunchExecutionPath.StandaloneMachineJson => "Машинный JSON (самостоятельная машина)",
        LaunchExecutionPath.NativeOsBoot => "NativeOsBootSession (холодная загрузка ОС)",
        _ => path.ToString(),
    };

    public static string DescribeExecutionModel(LaunchMachineConfiguration machine)
    {
        string model = machine.ExecutionModel == MachineExecutionModel.Hardware ? "аппаратная" : "функциональная";
        return $"{model} · CPU {machine.Cpu} · {machine.Id}";
    }

    public static string DescribeMemory(LaunchMachineConfiguration machine)
    {
        string size = machine.Memory switch
        {
            LaunchMemoryConfiguration.Classical32K => "32K",
            LaunchMemoryConfiguration.Dubna128K => "128K",
            LaunchMemoryConfiguration.Extended512K => "512K",
            _ => machine.Memory.ToString(),
        };
        var details = new List<string> { size };
        if (machine.BufferedMemory) details.Add("буферы записи/команд");
        if (machine.HostedSupervisorServices) details.Add("hosted-сервисы супервизора");
        if (machine.Timing.Kind == LaunchTimingKind.NativeOsHardwarePreset && machine.Timing.HardwareClockProfile is { } clock)
            details.Add("часы " + clock);
        return string.Join(" · ", details);
    }

    public static string DescribeDevices(LaunchDeviceConfiguration devices)
    {
        var parts = new List<string> { devices.Preset.ToString() };
        if (devices.IncludesMedia) parts.Add("медиа");
        if (devices.IncludesCardReader) parts.Add("считыватель перфокарт");
        if (devices.IncludesPaperTapeReader) parts.Add("считыватель перфоленты");
        if (devices.Drum25) parts.Add("барабан 25");
        if (devices.HasBootImage) parts.Add("загрузочный образ");
        if (devices.HasReadyMarker) parts.Add("маркер готовности");
        if (devices.HasConfiguredJobs) parts.Add("настроенная очередь");
        return string.Join(" · ", parts);
    }

    public static string DescribeTempo(ExecutionSpeed speed) => speed switch
    {
        ExecutionSpeed.Max => "максимальный",
        ExecutionSpeed.Original => "исходный",
        _ => speed.ToString().ToLowerInvariant(),
    };

    public static string DescribeLimits(ResolvedLaunchLimits limits)
    {
        var parts = new List<string>();
        if (limits.HostedInstructionLimit.AppliesToPlan)
            parts.Add(DescribeLimit("команд за запуск", limits.HostedInstructionLimit));
        if (limits.NativeInstructionBudget.AppliesToPlan)
            parts.Add(DescribeLimit("бюджет ОС на сеанс", limits.NativeInstructionBudget));
        if (limits.WallClockTimeoutMs.AppliesToPlan)
            parts.Add(DescribeWallClock(limits.WallClockTimeoutMs));
        if (limits.OperatorResponseTimeoutInstructions.AppliesToPlan)
            parts.Add(DescribeLimit("ответ оператора", limits.OperatorResponseTimeoutInstructions));
        if (limits.OperatorPlannerTimeoutInstructions.AppliesToPlan)
            parts.Add(DescribeLimit("планировщик ОС", limits.OperatorPlannerTimeoutInstructions));
        if (limits.OperatorCardJobTimeoutInstructions.AppliesToPlan)
            parts.Add(DescribeLimit("задание ОС", limits.OperatorCardJobTimeoutInstructions));
        parts.Add(DescribeLimit("на задание", limits.JobInstructionLimit));
        return string.Join(" · ", parts);
    }

    private static string DescribeLimit(string label, ResolvedLimit limit)
    {
        string value = limit.IsUnlimited
            ? "без лимита"
            : limit.EffectiveValue.ToString(CultureInfo.InvariantCulture);
        if (limit.UsesDefault) value += " (по умолчанию)";
        return $"{label}: {value}";
    }

    private static string DescribeWallClock(ResolvedLimit limit)
    {
        string value = limit.IsUnlimited
            ? "без лимита"
            : limit.EffectiveValue.ToString(CultureInfo.InvariantCulture) + " мс";
        if (limit.UsesDefault) value += " (по умолчанию)";
        return "время хоста: " + value;
    }

    public static string DescribeAction(LaunchAction action) => action switch
    {
        LaunchAction.RunProgram => "выполнить программу",
        LaunchAction.LoadOs => "загрузить ОС до готовности",
        LaunchAction.LoadOsAndRunQueue => "загрузить ОС и выполнить очередь",
        _ => action.ToString(),
    };

    public static string DescribeAfterQueue(ResolvedLaunchPlan plan)
    {
        if (plan.OsFamily is not (LaunchOsFamily.Dubna or LaunchOsFamily.Dispak))
            return "не применимо (гостевая ОС не используется)";
        return plan.KeepOsReady
            ? "оставить ОС загруженной (тот же экземпляр; очередь можно пополнять)"
            : "завершить сеанс после опустошения очереди (ОС не удерживается)";
    }

    public static string DescribeSessionCapabilities(LaunchSessionCapabilities session)
    {
        if (!session.SupportsLiveQueue) return "живая очередь недоступна для этого сценария";
        var parts = new List<string>();
        if (session.CanAcceptJobsBeforeBoot) parts.Add("до загрузки");
        if (session.CanAcceptJobsWhileBooting) parts.Add("во время загрузки");
        if (session.CanAcceptJobsWhileBusy) parts.Add("во время работы");
        if (session.CanReuseAfterQueue) parts.Add("повторно после опустошения");
        return parts.Count == 0 ? "недоступна" : "поддерживается: " + string.Join(", ", parts);
    }

    public static string DescribeOption(LaunchOption option) => option switch
    {
        LaunchOption.FunctionalExecutionModel => "функциональная модель",
        LaunchOption.HardwareExecutionModel => "аппаратная модель",
        LaunchOption.Jit => "JIT",
        LaunchOption.DebugMode => "отладка",
        LaunchOption.HardwareDebugMode => "аппаратная отладка",
        LaunchOption.KeepOsReady => "оставить ОС загруженной",
        LaunchOption.LiveJobQueue => "живая очередь ОС",
        LaunchOption.WallClockTimeout => "лимит времени хоста",
        LaunchOption.HostedInstructionLimit => "лимит команд hosted/standalone",
        LaunchOption.NativeInstructionBudget => "бюджет команд гостевой ОС",
        LaunchOption.MultiplePendingJobs => "несколько ожидающих заданий",
        LaunchOption.PreloadJobsBeforeOsBoot => "задания до загрузки ОС",
        LaunchOption.AddJobsWhileOsBooting => "добавление во время загрузки ОС",
        LaunchOption.AddJobsWhileOsBusy => "добавление во время работы ОС",
        LaunchOption.ReuseOsAfterQueue => "повторное использование ОС после очереди",
        _ => option.ToString(),
    };

    public static string DescribeOptionReason(LaunchOptionCapability option) =>
        DescribeReason(option.ReasonCode, option.Parameters);

    public static string DescribeReason(LaunchIssueCode? code,
        IReadOnlyDictionary<string, string>? parameters = null) => code switch
    {
        LaunchIssueCode.OsScenarioRequired => "только для сценариев гостевой ОС (Дубна или Диспак)",
        LaunchIssueCode.UnsupportedLimitForPath => "не поддерживается выбранным путём исполнения",
        LaunchIssueCode.JitUnavailableOnHost => "JIT недоступен на этой платформе",
        LaunchIssueCode.JitRequiresFullMode => "JIT доступен только в полном режиме, не в отладке",
        LaunchIssueCode.DebugUnsupportedForNativeOs => "отладка недоступна для сценария гостевой ОС",
        LaunchIssueCode.DebugUnavailableOnHost => "отладка недоступна на этой платформе",
        LaunchIssueCode.HardwareDebugUnavailableOnHost => "аппаратная отладка недоступна на этой платформе",
        LaunchIssueCode.IncompatibleConfiguration => "несовместимо с выбранной конфигурацией машины",
        LaunchIssueCode.HardwareRequiresTiming => "аппаратной модели требуется явная конфигурация таймингов",
        LaunchIssueCode.LiveOsQueueUnavailableOnHost => "живая очередь ОС недоступна на этой платформе",
        LaunchIssueCode.InvalidHostPolicy => "ограничение политики хоста",
        null => "недоступно",
        _ => code.Value.ToString(),
    };

    public static string DescribeIssue(LaunchIssue issue)
    {
        ArgumentNullException.ThrowIfNull(issue);
        IReadOnlyDictionary<string, string>? p = issue.Parameters;
        string Get(string key) => p is not null && p.TryGetValue(key, out string? value) ? value : "";
        return issue.Code switch
        {
            LaunchIssueCode.UnknownPreset => $"Неизвестный профиль или пресет '{Get("presetId")}'.",
            LaunchIssueCode.UnsupportedPresetVersion =>
                $"Неподдерживаемая версия пресета {Get("presetId")}: запрошена {Get("requested")}, доступна {Get("supported")}.",
            LaunchIssueCode.PresetScenarioMismatch =>
                $"Профиль {Get("presetId")} относится к сценарию {Get("presetScenario")}, а запрошен {Get("requestedScenario")}.",
            LaunchIssueCode.InvalidScenario => $"Недопустимый сценарий запуска '{Get("scenario")}'.",
            LaunchIssueCode.InvalidValue => $"Недопустимое значение поля {issue.Field}: {Get("value")}.",
            LaunchIssueCode.InvalidLimit =>
                $"Недопустимый лимит {issue.Field}: {Get("value")} (допустимо {Get("minimum")}..{Get("maximum")}).",
            LaunchIssueCode.UnsupportedLimitForPath =>
                $"Лимит {issue.Field} не поддерживается этим путём исполнения ({Get("environment")}).",
            LaunchIssueCode.IncompatibleConfiguration =>
                $"Несовместимая конфигурация машины ({Get("reason")}{Get("configuration")}).",
            LaunchIssueCode.AmbiguousMachineConfiguration =>
                "Неоднозначная конфигурация машины: выберите целостную конфигурацию.",
            LaunchIssueCode.UnsupportedMachineConfigurationForScenario =>
                $"Конфигурация {Get("configuration")} не поддерживается сценарием {Get("scenario")}.",
            LaunchIssueCode.UnsupportedMachineFileForScenario =>
                $"JSON-конфигурация машины не поддерживается сценарием {Get("scenario")}: выберите самостоятельную машину, Supervisor или профиль гостевой ОС.",
            LaunchIssueCode.OsFamilyMismatch =>
                $"Семейство ОС в JSON ({Get("machineOsFamily")}) не совпадает со сценарием {Get("scenario")} (ожидается {Get("expectedOsFamily")}).",
            LaunchIssueCode.MemoryConfigurationNotSupportedForOs =>
                $"Память {Get("actual")} не поддерживается ОС {Get("osFamily")}: требуется {Get("expected")}.",
            LaunchIssueCode.HardwareRequiresTiming =>
                "Аппаратной модели самостоятельной машины нужна явная секция timing в JSON.",
            LaunchIssueCode.DispakBootConfigurationMissing =>
                "Для Диспака нужны bootImage и readyMarker в конфигурации машины.",
            LaunchIssueCode.TimingOverrideUnsupportedForPath =>
                "Переопределение таймингов не поддерживается выбранной конфигурацией.",
            LaunchIssueCode.DeviceOverrideUnsupportedForPath =>
                "Переопределение устройств не поддерживается выбранным сценарием.",
            LaunchIssueCode.JitRequiresFullMode => "JIT доступен только в полном режиме (не в отладке).",
            LaunchIssueCode.JitUnavailableOnHost =>
                $"JIT недоступен на платформе {Get("platform")}.",
            LaunchIssueCode.DebugUnsupportedForNativeOs =>
                "Пошаговая отладка недоступна для сценария гостевой ОС.",
            LaunchIssueCode.DebugUnavailableOnHost =>
                $"Отладка недоступна на платформе {Get("platform")}.",
            LaunchIssueCode.HardwareDebugUnavailableOnHost =>
                $"Аппаратная отладка недоступна на платформе {Get("platform")}.",
            LaunchIssueCode.KeepOsReadyRequiresOsScenario =>
                "Оставлять ОС загруженной можно только для сценария гостевой ОС Дубна или Диспак.",
            LaunchIssueCode.OsScenarioRequired =>
                "Опция доступна только для сценария гостевой ОС Дубна или Диспак.",
            LaunchIssueCode.LiveOsQueueUnavailableOnHost =>
                $"Живая очередь ОС недоступна на платформе {Get("platform")}.",
            LaunchIssueCode.InvalidActionForScenario =>
                $"Действие {Get("action")} недопустимо для сценария {Get("scenario")}.",
            LaunchIssueCode.QueuedJobsNotExecuted =>
                "Задания очереди не будут выполнены при действии «загрузить ОС».",
            LaunchIssueCode.PathUnavailableOnHost =>
                $"Путь {Get("environment")} недоступен на платформе {Get("platform")}.",
            LaunchIssueCode.LegacyHostedToolchainFallback =>
                $"Для профиля {Get("presetId")} выбран гибридный путь {Get("configuration")} с hosted-сервисами: программа требует hosted-инструментарий.",
            LaunchIssueCode.LegacyHostedToolchainHeuristicIgnored =>
                $"Эвристика hosted-инструментария игнорируется для строгого сценария {Get("scenario")}.",
            LaunchIssueCode.LegacyProfileScenarioAdjusted =>
                $"Сценарий профиля {Get("presetId")} уточнён: {Get("profileScenario")} → {Get("resolvedScenario")}.",
            LaunchIssueCode.ResourceMetadataMissing =>
                $"Нет метаданных ресурса {Get("id")}.",
            LaunchIssueCode.ResourceKindMismatch =>
                $"Ресурс {Get("id")}: ожидался тип {Get("expected")}, получен {Get("actual")}.",
            LaunchIssueCode.ResourceNotFound => $"Ресурс {Get("id")} не найден.",
            LaunchIssueCode.NativeOsMediaUnavailable => $"Носитель ОС {Get("id")} недоступен.",
            LaunchIssueCode.ResourceFormatMismatch =>
                $"Ресурс {Get("id")}: ожидался формат {Get("expected")}, получен {Get("actual")}.",
            LaunchIssueCode.InvalidResourceMetadata => $"Некорректные метаданные ресурса {Get("id")}.",
            LaunchIssueCode.DuplicateResourceId => $"Ресурс {Get("id")} указан дважды.",
            LaunchIssueCode.JobSizeQuotaExceeded =>
                $"Файл задания превышает лимит {Get("limit")} байт (размер {Get("size")}).",
            LaunchIssueCode.PendingJobsQuotaExceeded =>
                $"Превышен лимит ожидающих заданий: {Get("count")} при допустимых {Get("limit")}.",
            LaunchIssueCode.StagedInputQuotaExceeded =>
                $"Суммарный объём входных файлов превышает лимит {Get("limit")} байт (запрошено {Get("size")}).",
            LaunchIssueCode.InvalidHostPolicy => $"Некорректная политика хоста: {issue.Field} = {Get("value")}.",
            LaunchIssueCode.ProfileSchemaInvalid => "Некорректная схема профиля.",
            LaunchIssueCode.UnsupportedProfileSchemaVersion => "Неподдерживаемая версия схемы профиля.",
            LaunchIssueCode.ProfileFieldInvalid => $"Некорректное поле профиля {issue.Field}.",
            _ => issue.Code + (p is { Count: > 0 }
                ? " (" + string.Join(", ", p.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => pair.Key + "=" + pair.Value)) + ")"
                : ""),
        };
    }
}
