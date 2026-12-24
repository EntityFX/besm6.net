using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

namespace Besm6.Session.Launch;

internal static class LaunchMachineConfigurations
{
    private static readonly LaunchDeviceConfiguration HostedDevices = new(
        LaunchDevicePreset.HostedStandard, IncludesMedia: true, IncludesCardReader: false,
        IncludesPaperTapeReader: false, Drum25: false, HasBootImage: false, HasReadyMarker: false,
        HasConfiguredJobs: false);

    private static readonly LaunchDeviceConfiguration DubnaDevices = new(
        LaunchDevicePreset.NativeOsDubna, IncludesMedia: false, IncludesCardReader: true,
        IncludesPaperTapeReader: false, Drum25: false, HasBootImage: false, HasReadyMarker: false,
        HasConfiguredJobs: false);

    private static readonly LaunchDeviceConfiguration DispakDevices = new(
        LaunchDevicePreset.NativeOsDispak, IncludesMedia: false, IncludesCardReader: false,
        IncludesPaperTapeReader: true, Drum25: false, HasBootImage: true, HasReadyMarker: true,
        HasConfiguredJobs: false);

    private static readonly LaunchDeviceConfiguration StandaloneDevices = new(
        LaunchDevicePreset.StandaloneMachineJson, IncludesMedia: false, IncludesCardReader: false,
        IncludesPaperTapeReader: false, Drum25: false, HasBootImage: false, HasReadyMarker: false,
        HasConfiguredJobs: false);

    public static LaunchMachineConfiguration Create(MachineConfigurationId id) => id switch
    {
        MachineConfigurationId.HostedDubnaFunctional => new(id, MachineCpuProfile.Dubna,
            LaunchMemoryConfiguration.Classical32K, false, false, MachineExecutionModel.Functional,
            new(LaunchTimingKind.HostedDefault), HostedDevices, LaunchOsFamily.None,
            LaunchEnvironment.HostedSession, LaunchExecutionPath.HostedRunSession),
        MachineConfigurationId.DubnaBufferedFunctional => new(id, MachineCpuProfile.Dubna,
            LaunchMemoryConfiguration.Classical32K, true, false, MachineExecutionModel.Functional,
            new(LaunchTimingKind.HostedDefault), HostedDevices, LaunchOsFamily.None,
            LaunchEnvironment.HostedSession, LaunchExecutionPath.HostedRunSession),
        MachineConfigurationId.SupervisorFunctionalHosted => new(id, MachineCpuProfile.Supervisor,
            LaunchMemoryConfiguration.Classical32K, false, true, MachineExecutionModel.Functional,
            new(LaunchTimingKind.HostedDefault), HostedDevices, LaunchOsFamily.None,
            LaunchEnvironment.Hybrid, LaunchExecutionPath.HostedSupervisorMachine),
        MachineConfigurationId.SupervisorHardwareClassical => new(id, MachineCpuProfile.Supervisor,
            LaunchMemoryConfiguration.Classical32K, false, false, MachineExecutionModel.Hardware,
            new(LaunchTimingKind.HardwareSupervisorDefaults, HardwareClockBasis.Book110), HostedDevices,
            LaunchOsFamily.None, LaunchEnvironment.StandaloneMachine,
            LaunchExecutionPath.StandaloneHardwareSupervisor),
        MachineConfigurationId.SupervisorHardwareHosted => new(id, MachineCpuProfile.Supervisor,
            LaunchMemoryConfiguration.Extended512K, false, true, MachineExecutionModel.Hardware,
            new(LaunchTimingKind.HardwareSupervisorDefaults, HardwareClockBasis.Book110), HostedDevices,
            LaunchOsFamily.None, LaunchEnvironment.Hybrid, LaunchExecutionPath.HostedHardwareSupervisor),
        MachineConfigurationId.NativeOsDubnaFunctional => new(id, MachineCpuProfile.Supervisor,
            LaunchMemoryConfiguration.Dubna128K, false, false, MachineExecutionModel.Functional,
            new(LaunchTimingKind.NativeOsFunctional), DubnaDevices, LaunchOsFamily.Dubna,
            LaunchEnvironment.NativeOsSession, LaunchExecutionPath.NativeOsBoot),
        MachineConfigurationId.NativeOsDubnaHardware => new(id, MachineCpuProfile.Supervisor,
            LaunchMemoryConfiguration.Dubna128K, false, false, MachineExecutionModel.Hardware,
            new(LaunchTimingKind.NativeOsHardwarePreset, HardwareClockBasis.Book110,
                NativeOsDeviceTimingPreset.Transcript), DubnaDevices, LaunchOsFamily.Dubna,
            LaunchEnvironment.NativeOsSession, LaunchExecutionPath.NativeOsBoot),
        MachineConfigurationId.NativeOsDispakFunctional => new(id, MachineCpuProfile.Supervisor,
            LaunchMemoryConfiguration.Extended512K, false, false, MachineExecutionModel.Functional,
            new(LaunchTimingKind.NativeOsFunctional), DispakDevices, LaunchOsFamily.Dispak,
            LaunchEnvironment.NativeOsSession, LaunchExecutionPath.NativeOsBoot),
        MachineConfigurationId.NativeOsDispakHardware => new(id, MachineCpuProfile.Supervisor,
            LaunchMemoryConfiguration.Extended512K, false, false, MachineExecutionModel.Hardware,
            new(LaunchTimingKind.NativeOsHardwarePreset, HardwareClockBasis.Book110,
                NativeOsDeviceTimingPreset.Transcript), DispakDevices, LaunchOsFamily.Dispak,
            LaunchEnvironment.NativeOsSession, LaunchExecutionPath.NativeOsBoot),
        MachineConfigurationId.StandaloneMachineFile => new(id, MachineCpuProfile.Supervisor,
            LaunchMemoryConfiguration.Classical32K, false, false, MachineExecutionModel.Functional,
            new(LaunchTimingKind.MachineJsonNone), StandaloneDevices, LaunchOsFamily.None,
            LaunchEnvironment.StandaloneMachine, LaunchExecutionPath.StandaloneMachineJson),
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown machine configuration."),
    };

    public static LaunchMachineConfiguration? WithExecutionModel(LaunchMachineConfiguration configuration,
        MachineExecutionModel model)
    {
        if (configuration.ExecutionModel == model) return configuration;
        return configuration.Id switch
        {
            MachineConfigurationId.StandaloneMachineFile => configuration with { ExecutionModel = model },
            MachineConfigurationId.NativeOsDubnaFunctional or MachineConfigurationId.NativeOsDubnaHardware =>
                WithNativeOsModel(configuration, model, LaunchOsFamily.Dubna),
            MachineConfigurationId.NativeOsDispakFunctional or MachineConfigurationId.NativeOsDispakHardware =>
                WithNativeOsModel(configuration, model, LaunchOsFamily.Dispak),
            _ => null,
        };
    }

    private static LaunchMachineConfiguration WithNativeOsModel(LaunchMachineConfiguration configuration,
        MachineExecutionModel model, LaunchOsFamily family)
    {
        MachineConfigurationId id = (family, model) switch
        {
            (LaunchOsFamily.Dubna, MachineExecutionModel.Functional) => MachineConfigurationId.NativeOsDubnaFunctional,
            (LaunchOsFamily.Dubna, MachineExecutionModel.Hardware) => MachineConfigurationId.NativeOsDubnaHardware,
            (LaunchOsFamily.Dispak, MachineExecutionModel.Functional) => MachineConfigurationId.NativeOsDispakFunctional,
            _ => MachineConfigurationId.NativeOsDispakHardware,
        };
        var baseConfig = Create(id);
        var timing = model == MachineExecutionModel.Hardware
            ? (configuration.Timing.Kind == LaunchTimingKind.NativeOsHardwarePreset
                ? configuration.Timing
                : baseConfig.Timing)
            : new LaunchTimingConfiguration(LaunchTimingKind.NativeOsFunctional);
        return configuration with { Id = id, ExecutionModel = model, Timing = timing };
    }

    public static bool IsAllowedForScenario(MachineConfigurationId id, LaunchScenario scenario) => scenario switch
    {
        LaunchScenario.HostedDubna => id is MachineConfigurationId.HostedDubnaFunctional
            or MachineConfigurationId.DubnaBufferedFunctional
            or MachineConfigurationId.SupervisorFunctionalHosted
            or MachineConfigurationId.SupervisorHardwareHosted,
        LaunchScenario.OsDubna => id is MachineConfigurationId.NativeOsDubnaFunctional
            or MachineConfigurationId.NativeOsDubnaHardware,
        LaunchScenario.OsDispak => id is MachineConfigurationId.NativeOsDispakFunctional
            or MachineConfigurationId.NativeOsDispakHardware,
        LaunchScenario.StandaloneMachine => id is MachineConfigurationId.StandaloneMachineFile
            or MachineConfigurationId.SupervisorHardwareClassical
            or MachineConfigurationId.SupervisorHardwareHosted,
        _ => false,
    };

    /// <summary>Resolve explicit geometry fields to one whole configuration, never to a partial merge.</summary>
    public static (LaunchMachineConfiguration? Configuration, LaunchIssueCode? Code, string? Reason) ResolveGeometry(
        LaunchScenario scenario, LaunchOverrides overrides, MachineExecutionModel preferredModel,
        bool hasMachineFile)
    {
        if (overrides.BufferedMemory == true && overrides.HostedSupervisorServices == true)
            return (null, LaunchIssueCode.IncompatibleConfiguration, "buffered-memory-with-hosted-supervisor");
        if (scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak && overrides.BufferedMemory == true)
            return (null, LaunchIssueCode.IncompatibleConfiguration, "buffered-memory-not-supported-by-native-os");
        if (hasMachineFile && overrides.MemoryConfiguration is { } memory && scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak)
        {
            LaunchOsFamily family = scenario == LaunchScenario.OsDubna ? LaunchOsFamily.Dubna : LaunchOsFamily.Dispak;
            LaunchMemoryConfiguration expected = family == LaunchOsFamily.Dubna
                ? LaunchMemoryConfiguration.Dubna128K : LaunchMemoryConfiguration.Extended512K;
            if (NormalizeNativeOsMemory(memory) != expected)
                return (null, LaunchIssueCode.MemoryConfigurationNotSupportedForOs, family.ToString());
        }
        if (hasMachineFile && scenario == LaunchScenario.StandaloneMachine)
            return (null, LaunchIssueCode.IncompatibleConfiguration, "standalone-geometry-is-defined-by-machine-file");

        var candidates = new List<LaunchMachineConfiguration>();
        foreach (MachineConfigurationId id in Enum.GetValues<MachineConfigurationId>())
        {
            if (id == MachineConfigurationId.StandaloneMachineFile || !IsAllowedForScenario(id, scenario)) continue;
            var config = Create(id);
            // A partial geometry override must not silently switch the execution model:
            // switching Functional <-> Hardware requires an explicit ExecutionModel override.
            if (overrides.ExecutionModel is null && config.ExecutionModel != preferredModel) continue;
            if (overrides.CpuProfile is { } cpu && config.Cpu != cpu) continue;
            if (overrides.MemoryConfiguration is { } mem && config.Memory != mem) continue;
            if (overrides.BufferedMemory is { } buffered && config.BufferedMemory != buffered) continue;
            if (overrides.HostedSupervisorServices is { } hosted && config.HostedSupervisorServices != hosted) continue;
            candidates.Add(config);
        }
        if (candidates.Count == 0)
        {
            if (scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak &&
                overrides.MemoryConfiguration is { } wanted)
            {
                LaunchOsFamily family = scenario == LaunchScenario.OsDubna ? LaunchOsFamily.Dubna : LaunchOsFamily.Dispak;
                LaunchMemoryConfiguration expected = family == LaunchOsFamily.Dubna
                    ? LaunchMemoryConfiguration.Dubna128K : LaunchMemoryConfiguration.Extended512K;
                if (NormalizeNativeOsMemory(wanted) != expected)
                    return (null, LaunchIssueCode.MemoryConfigurationNotSupportedForOs, family.ToString());
            }
            return (null, LaunchIssueCode.IncompatibleConfiguration, "no-coherent-machine-configuration");
        }
        if (candidates.Count > 1)
        {
            var preferred = candidates.Where(config => config.ExecutionModel == preferredModel).ToList();
            if (preferred.Count == 1) return (preferred[0], null, null);
            return (null, LaunchIssueCode.AmbiguousMachineConfiguration, "select-whole-machine-configuration");
        }
        return (candidates[0], null, null);
    }

    public static LaunchMemoryConfiguration NormalizeNativeOsMemory(LaunchMemoryConfiguration memory) =>
        memory == LaunchMemoryConfiguration.Classical32K ? LaunchMemoryConfiguration.Dubna128K : memory;

    public static LaunchDeviceConfiguration CreateNativeOsDevices(LaunchScenario scenario, MachineFileParameters? machineFile)
    {
        bool isDubna = scenario == LaunchScenario.OsDubna;
        return new LaunchDeviceConfiguration(
            isDubna ? LaunchDevicePreset.NativeOsDubna : LaunchDevicePreset.NativeOsDispak,
            IncludesMedia: machineFile?.HasMedia ?? false,
            IncludesCardReader: isDubna,
            IncludesPaperTapeReader: !isDubna,
            Drum25: machineFile?.Drum25 ?? false,
            HasBootImage: isDubna ? false : machineFile?.HasBootImage ?? true,
            HasReadyMarker: isDubna ? false : machineFile?.HasReadyMarker ?? true,
            HasConfiguredJobs: machineFile?.HasJobs ?? false);
    }
}
