using Besm6.Runtime.Configuration;
using Besm6.Runtime.Machine;
using Besm6.Session.Hosting;

namespace Besm6.Session.Launch;

/// <summary>
/// Compatibility adapter converting legacy profile IDs, WebJobPreset/JobOptions imports and CLI option
/// shapes into <see cref="LaunchRequest"/> while preserving each legacy entry's real priority order.
/// </summary>
public static class LegacyLaunchAdapter
{
    /// <summary>
    /// Builds a request for a legacy TUI/Web profile entry. The planner applies the profile's stored values
    /// at the profile layer (after explicit machine file parameters); imported job options then override them,
    /// and explicit user/call overrides win last — matching ApplyProfileDefaults → ApplyOptions → RunJob.
    /// </summary>
    public static LaunchRequest FromProfile(
        MachineProfileCatalog catalog,
        string profileId,
        JobOptions? importedJobOptions = null,
        LaunchOverrides? callOverrides = null,
        MachineFileParameters? machineFile = null,
        IReadOnlyList<LaunchResourceReference>? resources = null,
        LaunchAction? action = null,
        bool? keepOsReady = null,
        LaunchLegacySource source = LaunchLegacySource.LegacyProfile)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (string.IsNullOrWhiteSpace(profileId) || !catalog.TryGet(profileId, out MachineProfile? profile))
        {
            return new LaunchRequest
            {
                PresetId = profileId,
                Overrides = callOverrides ?? new LaunchOverrides(),
                Action = action,
                KeepOsReady = keepOsReady,
                Resources = resources ?? [],
                MachineFile = machineFile,
                LegacySource = source,
            };
        }

        LaunchScenario scenario = LaunchProfileMapping.ResolveScenario(profile);
        if (machineFile is not null)
        {
            if (scenario == LaunchScenario.HostedDubna && profile.MachineModel == "supervisor-functional")
                scenario = LaunchScenario.StandaloneMachine;
            if (profile.MachineModel is "supervisor-hardware" or "native" &&
                machineFile.NativeOsFamily is LaunchOsFamily.Dubna or LaunchOsFamily.Dispak)
            {
                scenario = machineFile.NativeOsFamily == LaunchOsFamily.Dubna
                    ? LaunchScenario.OsDubna : LaunchScenario.OsDispak;
            }
            if (profile.MachineModel is "os-boot" or "native-boot" &&
                machineFile.NativeOsFamily is LaunchOsFamily.Dubna or LaunchOsFamily.Dispak)
            {
                scenario = machineFile.NativeOsFamily == LaunchOsFamily.Dubna
                    ? LaunchScenario.OsDubna : LaunchScenario.OsDispak;
            }
        }

        var effectiveCall = callOverrides ?? new LaunchOverrides();
        if (importedJobOptions is not null)
        {
            LaunchOverrides fromJobOptions = JobOptionsToOverrides(importedJobOptions, scenario);
            effectiveCall = Overlay(fromJobOptions, effectiveCall);
        }

        LaunchAction resolvedAction = action ?? DefaultAction(scenario, resources);
        return new LaunchRequest
        {
            Scenario = scenario,
            PresetId = profile.Id,
            Overrides = effectiveCall,
            Action = resolvedAction,
            KeepOsReady = keepOsReady,
            Resources = resources ?? [],
            MachineFile = machineFile,
            LegacySource = source,
        };
    }

    /// <summary>
    /// Compatible WebJobPreset/JobOptions import. A `machineModel` option switches the legacy profile selection
    /// like the Web jobOptions handler (`os-boot` keeps an OS profile or falls back to `os-dubna-card`).
    /// </summary>
    public static LaunchRequest FromLegacyWebJob(
        MachineProfileCatalog catalog,
        string selectedProfileId,
        JobOptions options,
        LaunchOverrides? callOverrides = null,
        MachineFileParameters? machineFile = null,
        IReadOnlyList<LaunchResourceReference>? resources = null,
        LaunchAction? action = null,
        bool? keepOsReady = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(options);
        string profileId = selectedProfileId;
        if (!string.IsNullOrWhiteSpace(options.MachineModel))
        {
            string incoming = options.MachineModel;
            if (incoming == "os-boot")
            {
                bool selectedIsOs = catalog.TryGet(selectedProfileId, out MachineProfile? selected) &&
                    LaunchProfileMapping.ResolveScenario(selected) is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
                if (!selectedIsOs && catalog.TryGet("os-dubna-card", out _)) profileId = "os-dubna-card";
            }
            else if (catalog.TryGet(incoming, out MachineProfile? target))
            {
                profileId = target.Id;
            }
        }
        return FromProfile(catalog, profileId, options, callOverrides, machineFile, resources, action,
            keepOsReady, LaunchLegacySource.LegacyWebJob);
    }

    /// <summary>
    /// Builds a request for legacy CLI `run`: besm6.json defaults first, then CLI flags. The hardware supervisor
    /// hosted-toolchain heuristic is preserved for `.dub` resources via the supplied program metadata.
    /// </summary>
    public static LaunchRequest FromLegacyCliRun(
        LegacyCliRunOptions options,
        LegacyCliConfigDefaults? configDefaults = null,
        LaunchResourceMetadata? programMetadata = null,
        IReadOnlyList<LaunchResourceReference>? resources = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        LegacyCliConfigDefaults config = configDefaults ?? new LegacyCliConfigDefaults();
        ExecutionSpeed speed = options.SpeedOverride ?? config.Speed;
        long limit = options.Limit ?? config.DefaultLimit;
        bool guestClock = config.GuestClock || options.GuestClock;
        bool buffered = config.BufferedMemory || options.BufferedMemory;
        bool supervisorFunctional = config.SupervisorHostedServices || options.SupervisorHostedServices;
        var overrides = new LaunchOverrides
        {
            Tempo = speed,
            GuestClock = guestClock,
            Statistics = options.Stats,
            WorkMode = LaunchWorkMode.Full,
            Jit = false,
        };
        LaunchScenario scenario;
        if (options.SupervisorHardware)
        {
            scenario = LaunchScenario.StandaloneMachine;
            bool hostedToolchain = programMetadata?.RequiresHostedSupervisorToolchain == true;
            overrides = overrides with
            {
                MachineConfiguration = hostedToolchain
                    ? MachineConfigurationId.SupervisorHardwareHosted
                    : MachineConfigurationId.SupervisorHardwareClassical,
                HostedInstructionLimit = limit,
            };
        }
        else
        {
            scenario = LaunchScenario.HostedDubna;
            overrides = overrides with { HostedInstructionLimit = limit };
            if (buffered && supervisorFunctional)
            {
                overrides = overrides with { BufferedMemory = true, HostedSupervisorServices = true };
            }
            else if (buffered)
            {
                overrides = overrides with { BufferedMemory = true };
            }
            else if (supervisorFunctional)
            {
                overrides = overrides with { HostedSupervisorServices = true };
            }
        }
        return new LaunchRequest
        {
            Scenario = scenario,
            Overrides = overrides,
            Resources = resources ?? [],
            LegacySource = LaunchLegacySource.LegacyCliRun,
        };
    }

    /// <summary>Builds a request for legacy CLI `machine`: machine JSON parameters first, then CLI flags.</summary>
    public static LaunchRequest FromLegacyCliMachine(LegacyCliMachineOptions options,
        MachineFileParameters machineFile, IReadOnlyList<LaunchResourceReference>? resources = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(machineFile);
        var overrides = new LaunchOverrides();
        if (options.ExecutionModel is { } model) overrides = overrides with { ExecutionModel = model };
        if (options.Speed is { } speed) overrides = overrides with { Tempo = speed };
        if (options.Limit is { } limit) overrides = overrides with { HostedInstructionLimit = limit };
        return new LaunchRequest
        {
            Scenario = LaunchScenario.StandaloneMachine,
            Overrides = overrides,
            MachineFile = machineFile,
            Resources = resources ?? [],
            LegacySource = LaunchLegacySource.LegacyCliMachine,
        };
    }

    /// <summary>
    /// Builds a request for legacy CLI `os`: machine JSON values, then CLI flags; execution model defaults
    /// to Functional like OsCommand (which ignores machine JSON executionModel unless a CLI flag sets it).
    /// </summary>
    public static LaunchRequest FromLegacyCliOs(LegacyCliOsOptions options, MachineFileParameters machineFile,
        IReadOnlyList<LaunchResourceReference>? resources = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(machineFile);
        LaunchScenario scenario = machineFile.NativeOsFamily == LaunchOsFamily.Dispak
            ? LaunchScenario.OsDispak : LaunchScenario.OsDubna;
        MachineExecutionModel effectiveModel = options.ExecutionModel ?? MachineExecutionModel.Functional;
        var overrides = new LaunchOverrides { ExecutionModel = effectiveModel };
        if (options.Speed is { } speed) overrides = overrides with { Tempo = speed };
        if (options.Limit is > 0)
            overrides = overrides with { NativeInstructionBudget = options.Limit };
        if (options.Drum25 == true) overrides = overrides with { Drum25 = true };
        if (options.ClockProfile is { } clock)
            overrides = overrides with { HardwareClockProfile = clock };
        if (options.DeviceProfile is { } device)
            overrides = overrides with { NativeOsDeviceProfile = device };
        return new LaunchRequest
        {
            Scenario = scenario,
            Overrides = overrides,
            Action = options.RunCardJob == false ? LaunchAction.LoadOs : null,
            MachineFile = machineFile,
            Resources = resources ?? [],
            LegacySource = LaunchLegacySource.LegacyCliOs,
        };
    }

    private static LaunchAction DefaultAction(LaunchScenario scenario,
        IReadOnlyList<LaunchResourceReference>? resources)
    {
        if (scenario is not (LaunchScenario.OsDubna or LaunchScenario.OsDispak))
            return LaunchAction.RunProgram;
        bool hasJobs = resources?.Any(resource => resource?.Kind == LaunchResourceKind.Job) == true;
        return hasJobs ? LaunchAction.LoadOsAndRunQueue : LaunchAction.LoadOs;
    }

    private static LaunchOverrides JobOptionsToOverrides(JobOptions options, LaunchScenario scenario)
    {
        var overrides = new LaunchOverrides();
        if (options.Speed is not null && ExecutionSpeedNames.TryParse(options.Speed, out ExecutionSpeed speed))
            overrides = overrides with { Tempo = speed };
        if (options.Mode is "full" or "debug")
            overrides = overrides with
            {
                WorkMode = options.Mode == "debug" ? LaunchWorkMode.Debug : LaunchWorkMode.Full,
            };
        if (options.InstructionLimit is { } limit)
        {
            overrides = scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak
                ? overrides with { NativeInstructionBudget = limit }
                : overrides with { HostedInstructionLimit = limit };
        }
        if (options.GuestClock is { } guestClock) overrides = overrides with { GuestClock = guestClock };
        if (options.Statistics is { } statistics) overrides = overrides with { Statistics = statistics };
        if (options.AutoRefresh is { } autoRefresh) overrides = overrides with { AutoRefresh = autoRefresh };
        if (options.DecodeMemory is { } decodeMemory) overrides = overrides with { DecodeMemory = decodeMemory };
        if (options.Jit is { } jit) overrides = overrides with { Jit = jit };
        return overrides;
    }

    private static LaunchOverrides Overlay(LaunchOverrides lower, LaunchOverrides upper) => new()
    {
        MachineConfiguration = upper.MachineConfiguration ?? lower.MachineConfiguration,
        CpuProfile = upper.CpuProfile ?? lower.CpuProfile,
        MemoryConfiguration = upper.MemoryConfiguration ?? lower.MemoryConfiguration,
        BufferedMemory = upper.BufferedMemory ?? lower.BufferedMemory,
        HostedSupervisorServices = upper.HostedSupervisorServices ?? lower.HostedSupervisorServices,
        ExecutionModel = upper.ExecutionModel ?? lower.ExecutionModel,
        Tempo = upper.Tempo ?? lower.Tempo,
        WorkMode = upper.WorkMode ?? lower.WorkMode,
        Jit = upper.Jit ?? lower.Jit,
        GuestClock = upper.GuestClock ?? lower.GuestClock,
        Statistics = upper.Statistics ?? lower.Statistics,
        AutoRefresh = upper.AutoRefresh ?? lower.AutoRefresh,
        DecodeMemory = upper.DecodeMemory ?? lower.DecodeMemory,
        KeepOsReady = upper.KeepOsReady ?? lower.KeepOsReady,
        HostedInstructionLimit = upper.HostedInstructionLimit ?? lower.HostedInstructionLimit,
        NativeInstructionBudget = upper.NativeInstructionBudget ?? lower.NativeInstructionBudget,
        WallClockTimeoutMs = upper.WallClockTimeoutMs ?? lower.WallClockTimeoutMs,
        JobInstructionLimit = upper.JobInstructionLimit ?? lower.JobInstructionLimit,
        OperatorResponseTimeoutInstructions = upper.OperatorResponseTimeoutInstructions
            ?? lower.OperatorResponseTimeoutInstructions,
        OperatorPlannerTimeoutInstructions = upper.OperatorPlannerTimeoutInstructions
            ?? lower.OperatorPlannerTimeoutInstructions,
        OperatorCardJobTimeoutInstructions = upper.OperatorCardJobTimeoutInstructions
            ?? lower.OperatorCardJobTimeoutInstructions,
        HardwareClockProfile = upper.HardwareClockProfile ?? lower.HardwareClockProfile,
        NativeOsDeviceProfile = upper.NativeOsDeviceProfile ?? lower.NativeOsDeviceProfile,
        Drum25 = upper.Drum25 ?? lower.Drum25,
    };
}
