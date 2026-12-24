using System.Globalization;
using System.Text;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Machine;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Android.Services;

/// <summary>One selectable launch scenario/preset on the Android first level or in extended configurations.</summary>
public sealed record AndroidLaunchScenarioOption(
    string PresetId,
    LaunchScenario Scenario,
    string Title,
    string Description,
    bool IsDefault = false,
    bool IsExtended = false);

/// <summary>
/// First-level Android scenarios (Hosted Dubna by default, OS Dubna, OS DISPAK, standalone machine)
/// and extended presets, all resolved through the shared <see cref="LaunchPlanner"/>. The text is
/// presentation only; decisions are made from the structured plan/capability values.
/// </summary>
public static class AndroidLaunchPresets
{
    public const string DefaultPresetId = "hosted";

    public static IReadOnlyList<AndroidLaunchScenarioOption> FirstLevel { get; } =
    [
        new("hosted", LaunchScenario.HostedDubna,
            "Программа Дубны (hosted)",
            "ОС не загружается; сервисы и экстракоды предоставляет эмулятор. Режим по умолчанию.",
            IsDefault: true),
        new("os-dubna", LaunchScenario.OsDubna,
            "ОС Дубна",
            "Настоящая гостевая ОС Дубна: загрузка и собственная очередь заданий."),
        new("dispak", LaunchScenario.OsDispak,
            "ОС Диспак",
            "Настоящая гостевая ОС Диспак: загрузка и собственная очередь заданий."),
        new("supervisor-hardware", LaunchScenario.StandaloneMachine,
            "Самостоятельная машина",
            "Supervisor без гостевой ОС: программа .dub или машинный JSON."),
    ];

    public static IReadOnlyList<AndroidLaunchScenarioOption> Extended { get; } =
    [
        new("dubna", LaunchScenario.HostedDubna,
            "Дубна (.dub)",
            "Программа Дубны без загрузки ОС.", IsExtended: true),
        new("buffered", LaunchScenario.HostedDubna,
            "Дубна + БРЗ/БРС",
            "Дубна с буферной памятью (видимость записей и команд отличается).", IsExtended: true),
        new("supervisor-functional", LaunchScenario.HostedDubna,
            "Supervisor функциональный",
            "Гибрид: CPU Supervisor, hosted-сервисы, функциональная модель.", IsExtended: true),
    ];

    public static AndroidLaunchScenarioOption Default => FirstLevel[0];

    /// <summary>Finds a preset option by stable preset id; unknown or empty ids map to hosted default.</summary>
    public static AndroidLaunchScenarioOption FindOption(string? presetId)
    {
        if (!string.IsNullOrWhiteSpace(presetId))
        {
            foreach (AndroidLaunchScenarioOption option in FirstLevel.Concat(Extended))
            {
                if (string.Equals(option.PresetId, presetId, StringComparison.OrdinalIgnoreCase))
                    return option;
            }
        }
        return Default;
    }

    public static bool IsOsPreset(string? presetId) =>
        IsOsScenario(FindOption(presetId).Scenario);

    public static bool IsOsScenario(LaunchScenario scenario) =>
        scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;

    public static LaunchResolution Resolve(MachineProfileCatalog catalog, string presetId,
        long? instructionLimit = null, bool keepOsReady = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        AndroidLaunchScenarioOption option = FindOption(presetId);
        return LaunchPresetService.Resolve(catalog, option.PresetId, instructionLimit, keepOsReady);
    }

    /// <summary>Russian presentation of the resolved plan: real OS vs hosted, machine, tempo, JIT, limits, after-queue behavior.</summary>
    public static string FormatPlan(LaunchResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        if (!resolution.Succeeded || resolution.Plan is null)
            return "План запуска не сформирован:\n" + FormatIssues(resolution);

        ResolvedLaunchPlan plan = resolution.Plan;
        var builder = new StringBuilder();
        builder.Append("Выбранный путь: ").AppendLine(DescribeScenario(plan));
        builder.Append("Окружение: ").AppendLine(DescribeEnvironment(plan.Environment, plan.Path));
        builder.Append("Машина: ").Append(plan.Machine.Id)
            .Append(" · память ").Append(plan.Machine.Memory)
            .Append(" · буферы ").Append(plan.Machine.BufferedMemory ? "да" : "нет")
            .Append(" · hosted-сервисы ").Append(plan.Machine.HostedSupervisorServices ? "да" : "нет")
            .AppendLine();
        builder.Append("Модель исполнения: ").AppendLine(DescribeExecutionModel(plan.Machine.ExecutionModel));
        builder.Append("Темп: ").Append(DescribeTempo(plan.Tempo))
            .Append(" · Действие: ").Append(DescribeAction(plan.Action))
            .Append(" · Режим: ").Append(plan.WorkMode == LaunchWorkMode.Debug ? "отладка" : "выполнение")
            .AppendLine();
        builder.Append("JIT: ").AppendLine(IsOptionAvailable(resolution, LaunchOption.Jit)
            ? "доступен"
            : "недоступен на Android (только интерпретатор)");
        builder.Append("После очереди: ").AppendLine(plan.KeepOsReady
            ? "оставить ОС загруженной (тот же экземпляр машины)"
            : "завершить сеанс после опустошения очереди и вывода");
        builder.Append("Лимиты: ");
        if (plan.Limits.HostedInstructionLimit.AppliesToPlan)
            builder.Append("команд hosted ").Append(FormatLimit(plan.Limits.HostedInstructionLimit));
        else
            builder.Append("бюджет ОС ").Append(FormatLimit(plan.Limits.NativeInstructionBudget));
        if (plan.Limits.WallClockTimeoutMs.AppliesToPlan)
            builder.Append(" · время, мс ").Append(FormatLimit(plan.Limits.WallClockTimeoutMs));
        builder.AppendLine();
        builder.Append("Квоты: ожидающих ").Append(plan.Quotas.MaxPendingJobs.ToString(CultureInfo.InvariantCulture))
            .Append(", .dub до ").Append(plan.Quotas.MaxJobBytes.ToString(CultureInfo.InvariantCulture))
            .Append(" байт, вход сеанса до ")
            .Append(plan.Quotas.MaxStagedInputBytesPerSession.ToString(CultureInfo.InvariantCulture))
            .AppendLine(" байт");
        string unavailable = FormatUnavailable(resolution);
        if (unavailable.Length > 0) builder.Append(unavailable);
        string issues = FormatIssues(resolution);
        if (issues.Length > 0) builder.Append(issues);
        return builder.ToString().TrimEnd();
    }

    /// <summary>Lists unavailable options with an explanation; never silently hides a restriction.</summary>
    public static string FormatUnavailable(LaunchResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        var lines = new List<string>();
        foreach (LaunchOptionCapability option in resolution.Capabilities.Options)
        {
            if (option.Available) continue;
            string? text = DescribeUnavailable(option);
            if (text is not null) lines.Add("Недоступно: " + text);
        }
        return lines.Count == 0 ? string.Empty : string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    public static string FormatIssues(LaunchResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        if (resolution.Issues.Count == 0) return string.Empty;
        var builder = new StringBuilder();
        foreach (LaunchIssue issue in resolution.Issues)
        {
            builder.Append("• ").Append(DescribeIssue(issue)).AppendLine();
        }
        return builder.ToString();
    }

    private static bool IsOptionAvailable(LaunchResolution resolution, LaunchOption option) =>
        resolution.Capabilities.Options.Any(entry => entry.Option == option && entry.Available);

    private static string DescribeScenario(ResolvedLaunchPlan plan) => plan.Scenario switch
    {
        LaunchScenario.HostedDubna => "программа Дубны без загрузки ОС (hosted)",
        LaunchScenario.OsDubna => "настоящая гостевая ОС Дубна",
        LaunchScenario.OsDispak => "настоящая гостевая ОС Диспак",
        LaunchScenario.StandaloneMachine => "самостоятельная машина без гостевой ОС",
        _ => plan.Scenario.ToString(),
    };

    private static string DescribeEnvironment(LaunchEnvironment environment, LaunchExecutionPath path) =>
        environment switch
        {
            LaunchEnvironment.HostedSession => "hosted-сессия (экстракоды эмулятора)",
            LaunchEnvironment.NativeOsSession => "гостевая ОС на native supervisor (" + path + ")",
            LaunchEnvironment.Hybrid => "гибрид supervisor с hosted-сервисами (" + path + ")",
            LaunchEnvironment.StandaloneMachine => "самостоятельная машина (" + path + ")",
            _ => environment.ToString(),
        };

    private static string DescribeExecutionModel(MachineExecutionModel model) =>
        model == MachineExecutionModel.Hardware ? "аппаратная" : "функциональная";

    private static string DescribeTempo(ExecutionSpeed speed) => speed switch
    {
        ExecutionSpeed.Original => "исходный (original, с pacing)",
        ExecutionSpeed.Virtual => "виртуальный (virtual)",
        _ => "максимальный",
    };

    private static string DescribeAction(LaunchAction action) => action switch
    {
        LaunchAction.LoadOs => "загрузить ОС до планировщика",
        LaunchAction.LoadOsAndRunQueue => "загрузить ОС и выполнить очередь",
        _ => "выполнить программу",
    };

    private static string FormatLimit(ResolvedLimit limit) =>
        limit.EffectiveValue.ToString(CultureInfo.InvariantCulture) +
        (limit.IsUnlimited ? " (без лимита)" : "");

    private static string? DescribeUnavailable(LaunchOptionCapability option) => option.Option switch
    {
        LaunchOption.Jit => "JIT" + DescribeReason(option),
        LaunchOption.HardwareDebugMode => "пошаговая отладка аппаратной модели" + DescribeReason(option),
        LaunchOption.DebugMode => "отладка" + DescribeReason(option),
        LaunchOption.HardwareExecutionModel => "аппаратная модель исполнения" + DescribeReason(option),
        LaunchOption.KeepOsReady when option.ReasonCode == LaunchIssueCode.OsScenarioRequired =>
            "«Оставить ОС загруженной» — только для сценариев настоящей ОС",
        _ => null,
    };

    private static string DescribeReason(LaunchOptionCapability option) => option.ReasonCode switch
    {
        LaunchIssueCode.JitUnavailableOnHost => " — недоступен на Android",
        LaunchIssueCode.DebugUnsupportedForNativeOs => " — недоступна для настоящей ОС",
        LaunchIssueCode.DebugUnavailableOnHost => " — недоступна на Android",
        LaunchIssueCode.HardwareDebugUnavailableOnHost => " — недоступна на Android",
        LaunchIssueCode.HardwareRequiresTiming => " — требуется явная конфигурация таймингов",
        LaunchIssueCode.IncompatibleConfiguration => " — несовместима с выбранной конфигурацией",
        LaunchIssueCode.JitRequiresFullMode => " — только в режиме полного выполнения",
        _ => option.ReasonCode is null ? "" : " (" + option.ReasonCode + ")",
    };

    private static string DescribeIssue(LaunchIssue issue) => issue.Code switch
    {
        LaunchIssueCode.UnknownPreset => $"неизвестный пресет ({issue.Field})",
        LaunchIssueCode.JitUnavailableOnHost => "JIT недоступен на Android",
        LaunchIssueCode.HardwareDebugUnavailableOnHost => "отладка аппаратной модели недоступна на Android",
        LaunchIssueCode.DebugUnsupportedForNativeOs => "отладка недоступна для настоящей ОС",
        LaunchIssueCode.DebugUnavailableOnHost => "отладка недоступна на Android",
        LaunchIssueCode.KeepOsReadyRequiresOsScenario => "«Оставить ОС загруженной» требует сценария ОС",
        LaunchIssueCode.OsScenarioRequired => "опция доступна только для сценария ОС",
        LaunchIssueCode.LiveOsQueueUnavailableOnHost => "живая очередь ОС недоступна на этом хосте",
        LaunchIssueCode.NativeOsMediaUnavailable => "не заданы образы носителей настоящей ОС",
        _ => issue.Code + " (" + issue.Field + ")",
    };
}
