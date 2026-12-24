using System.Globalization;
using System.Text;

namespace Besm6.Session.Launch;

/// <summary>Deterministic text rendering of a launch resolution (explain without execution).</summary>
public static class LaunchExplanationFormatter
{
    public static string Format(LaunchResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        var builder = new StringBuilder();
        if (resolution.Plan is { } plan) AppendPlan(builder, plan);
        else builder.AppendLine("Plan: <unresolved>");

        builder.AppendLine("Capabilities:");
        foreach (LaunchOptionCapability option in resolution.Capabilities.Options)
        {
            if (option.Available)
            {
                builder.Append("  ").Append(option.Option).AppendLine(": available");
            }
            else
            {
                builder.Append("  ").Append(option.Option).Append(": unavailable reason=")
                    .Append(option.ReasonCode?.ToString() ?? "").Append(" field=")
                    .Append(option.Field ?? "").AppendLine();
            }
        }
        builder.Append("  Session: live=").Append(resolution.Capabilities.Session.IsLive)
            .Append(" supportsLiveQueue=").Append(resolution.Capabilities.Session.SupportsLiveQueue)
            .AppendLine();

        if (resolution.Issues.Count > 0)
        {
            builder.AppendLine("Issues:");
            foreach (LaunchIssue issue in resolution.Issues)
            {
                builder.Append("  [").Append(issue.Severity).Append("] ").Append(issue.Code)
                    .Append(" field=").Append(issue.Field);
                if (issue.Parameters is { Count: > 0 })
                {
                    builder.Append(" {");
                    builder.Append(string.Join(", ", issue.Parameters
                        .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => pair.Key + "=" + pair.Value)));
                    builder.Append('}');
                }
                builder.AppendLine();
            }
        }
        return builder.ToString();
    }

    private static void AppendPlan(StringBuilder builder, ResolvedLaunchPlan plan)
    {
        builder.Append("Scenario: ").AppendLine(plan.Scenario.ToString());
        if (plan.PresetId is not null)
        {
            builder.Append("Preset: ").Append(plan.PresetId).Append('@')
                .Append(plan.PresetVersion?.ToString(CultureInfo.InvariantCulture) ?? "").AppendLine();
        }
        builder.Append("Environment: ").Append(plan.Environment).AppendLine();
        builder.Append("Path: ").Append(plan.Path).AppendLine();
        builder.Append("OS family: ").Append(plan.OsFamily).AppendLine();
        builder.Append("Machine: ").Append(plan.Machine.Id)
            .Append(" cpu=").Append(plan.Machine.Cpu)
            .Append(" executionModel=").Append(plan.Machine.ExecutionModel)
            .Append(" memory=").Append(plan.Machine.Memory)
            .Append(" buffered=").Append(plan.Machine.BufferedMemory)
            .Append(" hostedSupervisorServices=").Append(plan.Machine.HostedSupervisorServices)
            .AppendLine();
        builder.Append("Timing: ").Append(plan.Machine.Timing.Kind)
            .Append(" clock=").Append(plan.Machine.Timing.HardwareClockProfile?.ToString() ?? "")
            .Append(" devicesPreset=").Append(plan.Machine.Timing.DeviceTimingProfile?.ToString() ?? "")
            .AppendLine();
        builder.Append("Devices: ").Append(plan.Machine.Devices.Preset)
            .Append(" media=").Append(plan.Machine.Devices.IncludesMedia)
            .Append(" cardReader=").Append(plan.Machine.Devices.IncludesCardReader)
            .Append(" paperTape=").Append(plan.Machine.Devices.IncludesPaperTapeReader)
            .Append(" drum25=").Append(plan.Machine.Devices.Drum25)
            .Append(" bootImage=").Append(plan.Machine.Devices.HasBootImage)
            .Append(" readyMarker=").Append(plan.Machine.Devices.HasReadyMarker)
            .AppendLine();
        builder.Append("Tempo: ").Append(plan.Tempo)
            .Append(" JIT: ").Append(plan.JitEnabled)
            .Append(" Mode: ").Append(plan.WorkMode)
            .Append(" Action: ").Append(plan.Action)
            .Append(" KeepOsReady: ").Append(plan.KeepOsReady)
            .AppendLine();
        builder.Append("GuestClock: ").Append(plan.GuestClock)
            .Append(" Statistics: ").Append(plan.CollectStatistics)
            .Append(" AutoRefresh: ").Append(plan.Presentation.AutoRefresh)
            .Append(" DecodeMemory: ").Append(plan.Presentation.DecodeMemory)
            .AppendLine();
        builder.Append("Limits:").AppendLine();
        foreach (ResolvedLimit limit in new[]
                 {
                     plan.Limits.HostedInstructionLimit,
                     plan.Limits.NativeInstructionBudget,
                     plan.Limits.WallClockTimeoutMs,
                     plan.Limits.OperatorResponseTimeoutInstructions,
                     plan.Limits.OperatorPlannerTimeoutInstructions,
                     plan.Limits.OperatorCardJobTimeoutInstructions,
                     plan.Limits.JobInstructionLimit,
                 })
        {
            builder.Append("  ").Append(limit.Kind).Append(" scope=").Append(limit.Scope)
                .Append(" effective=").Append(limit.EffectiveValue.ToString(CultureInfo.InvariantCulture))
                .Append(" requested=").Append(limit.RequestedValue?.ToString(CultureInfo.InvariantCulture) ?? "absent")
                .Append(" unlimited=").Append(limit.IsUnlimited)
                .Append(" default=").Append(limit.UsesDefault)
                .Append(" applies=").Append(limit.AppliesToPlan)
                .AppendLine();
        }
        builder.Append("Quotas: pendingJobs=").Append(plan.Quotas.MaxPendingJobs.ToString(CultureInfo.InvariantCulture))
            .Append(" jobBytes=").Append(plan.Quotas.MaxJobBytes.ToString(CultureInfo.InvariantCulture))
            .Append(" stagedBytes=").Append(plan.Quotas.MaxStagedInputBytesPerSession.ToString(CultureInfo.InvariantCulture))
            .AppendLine();
        if (plan.Resources.Count > 0)
        {
            builder.AppendLine("Resources:");
            foreach (ResolvedLaunchResource resource in plan.Resources)
            {
                builder.Append("  ").Append(resource.Id).Append(" kind=").Append(resource.Kind)
                    .Append(" format=").Append(resource.Format)
                    .Append(" size=").Append(resource.SizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "")
                    .AppendLine();
            }
        }
        builder.AppendLine("Provenance:");
        foreach (var pair in plan.Provenance.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            builder.Append("  ").Append(pair.Key).Append('=').Append(pair.Value.Origin);
            if (!string.IsNullOrEmpty(pair.Value.SourceId)) builder.Append('(').Append(pair.Value.SourceId).Append(')');
            if (pair.Value.ConstrainedByHostPolicy) builder.Append("[host-policy]");
            builder.AppendLine();
        }
    }
}
