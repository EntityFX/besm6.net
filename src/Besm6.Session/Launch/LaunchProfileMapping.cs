using Besm6.Runtime.Configuration;
using Besm6.Runtime.Machine;
using Besm6.Session.Hosting;

namespace Besm6.Session.Launch;

/// <summary>Maps legacy profile entries to typed launch overrides without changing legacy priority order.</summary>
internal static class LaunchProfileMapping
{
    public static LaunchScenario ResolveScenario(MachineProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.Scenario) &&
            Enum.TryParse(profile.Scenario, ignoreCase: true, out LaunchScenario parsed) && Enum.IsDefined(parsed))
        {
            return parsed;
        }
        string model = profile.MachineModel ?? "";
        if (model is "os-boot" or "native-boot")
        {
            bool dispak = string.Equals(profile.Id, "dispak", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(profile.OsFamily, nameof(LaunchOsFamily.Dispak), StringComparison.OrdinalIgnoreCase) ||
                (profile.DefaultExample?.Contains("dispak", StringComparison.OrdinalIgnoreCase) ?? false);
            return dispak ? LaunchScenario.OsDispak : LaunchScenario.OsDubna;
        }
        if (model is "supervisor-hardware" or "native") return LaunchScenario.StandaloneMachine;
        return LaunchScenario.HostedDubna;
    }

    public static LaunchOverrides BuildOverrides(MachineProfile profile, LaunchScenario scenario,
        LaunchRequest request, LaunchContext context, List<LaunchIssue> issues)
    {
        var overrides = new LaunchOverrides();
        if (ExecutionSpeedNames.TryParse(profile.Speed, out ExecutionSpeed speed))
            overrides = overrides with { Tempo = speed };
        overrides = overrides with
        {
            WorkMode = string.Equals(profile.Mode, "debug", StringComparison.OrdinalIgnoreCase)
                ? LaunchWorkMode.Debug : LaunchWorkMode.Full,
            Jit = profile.Jit,
            GuestClock = profile.GuestClock,
            Statistics = profile.Statistics,
            AutoRefresh = profile.AutoRefresh,
            DecodeMemory = profile.DecodeMemory,
        };
        bool hasMachineFile = request.MachineFile is not null;
        bool isOsScenario = scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
        // An explicit machine JSON limit must not be clobbered by stored profile defaults;
        // imported job options and call overrides still win above the machine file.
        if (!hasMachineFile)
        {
            overrides = isOsScenario
                ? overrides with { NativeInstructionBudget = profile.InstructionLimit }
                : overrides with { HostedInstructionLimit = profile.InstructionLimit };
        }
        overrides = overrides with { WallClockTimeoutMs = profile.WallClockLimitMs };
        if (profile.KeepOsReady is { } keepOsReady)
            overrides = overrides with { KeepOsReady = keepOsReady };

        bool requiresToolchain = ProgramRequiresHostedSupervisorToolchain(request, context,
            out string? resourceId);
        if (isOsScenario && requiresToolchain)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.LegacyHostedToolchainHeuristicIgnored,
                LaunchIssueSeverity.Info, "machineConfiguration",
                ("presetId", profile.Id), ("scenario", scenario.ToString()),
                ("resourceId", resourceId ?? "")));
        }

        switch (profile.MachineModel)
        {
            case "hosted":
            case "dubna":
                if (!hasMachineFile)
                    overrides = overrides with { MachineConfiguration = MachineConfigurationId.HostedDubnaFunctional };
                break;
            case "buffered":
                overrides = overrides with { MachineConfiguration = MachineConfigurationId.DubnaBufferedFunctional };
                break;
            case "supervisor-functional":
                if (hasMachineFile)
                    overrides = overrides with { ExecutionModel = MachineExecutionModel.Functional };
                else
                    overrides = overrides with { MachineConfiguration = MachineConfigurationId.SupervisorFunctionalHosted };
                break;
            case "supervisor-hardware":
            case "native":
                if (isOsScenario)
                {
                    // Legacy ResolveNativeOsExecutionModel treats native/supervisor-hardware as hardware,
                    // but never installs hosted supervisor services for a real guest OS boot.
                    overrides = overrides with { ExecutionModel = MachineExecutionModel.Hardware };
                }
                else if (hasMachineFile)
                {
                    overrides = overrides with { ExecutionModel = MachineExecutionModel.Hardware };
                }
                else if (request.LegacySource is not null && requiresToolchain)
                {
                    overrides = overrides with
                    {
                        MachineConfiguration = MachineConfigurationId.SupervisorHardwareHosted,
                    };
                    issues.Add(LaunchIssue.Create(LaunchIssueCode.LegacyHostedToolchainFallback,
                        LaunchIssueSeverity.Warning, "machineConfiguration",
                        ("presetId", profile.Id), ("resourceId", resourceId ?? ""),
                        ("configuration", MachineConfigurationId.SupervisorHardwareHosted.ToString()),
                        ("environment", LaunchEnvironment.Hybrid.ToString()),
                        ("reason", "requiresHostedSupervisorToolchain"),
                        ("recommended", "Use explicit OsDubna/OsDispak scenarios or an explicit new machine configuration.")));
                }
                else
                {
                    overrides = overrides with
                    {
                        MachineConfiguration = MachineConfigurationId.SupervisorHardwareClassical,
                    };
                }
                break;
            case "os-boot":
            case "native-boot":
                break;
        }
        return overrides;
    }

    public static bool ProgramRequiresHostedSupervisorToolchain(LaunchRequest request, LaunchContext context,
        out string? resourceId)
    {
        foreach (LaunchResourceReference? reference in request.Resources)
        {
            if (reference is null ||
                reference.Kind is not (LaunchResourceKind.Program or LaunchResourceKind.Job)) continue;
            if (context.ResourceMetadata.TryGetValue(reference.Id, out LaunchResourceMetadata? metadata) &&
                metadata?.RequiresHostedSupervisorToolchain == true)
            {
                resourceId = reference.Id;
                return true;
            }
        }
        resourceId = null;
        return false;
    }
}
