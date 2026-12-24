using Besm6.Runtime.Configuration;

namespace Besm6.Session.Launch;

/// <summary>Mutable resolution state used only inside the pure planner.</summary>
internal sealed class LaunchEffectiveState
{
    public required LaunchScenario Scenario { get; init; }
    public required LaunchMachineConfiguration Machine { get; set; }
    public required LaunchAction Action { get; set; }
    public long HostedInstructionLimitDefault { get; init; }
    public long? HostedInstructionLimitRequested { get; set; }
    public long? NativeInstructionBudgetRequested { get; set; }
    public long? WallClockTimeoutRequested { get; set; }
    public long? JobInstructionLimitRequested { get; set; }
    public long? OperatorResponseTimeoutRequested { get; set; }
    public long? OperatorPlannerTimeoutRequested { get; set; }
    public long? OperatorCardJobTimeoutRequested { get; set; }
    public ExecutionSpeed Tempo { get; set; } = ExecutionSpeed.Max;
    public LaunchWorkMode WorkMode { get; set; } = LaunchWorkMode.Full;
    public bool Jit { get; set; }
    public bool GuestClock { get; set; }
    public bool Statistics { get; set; }
    public bool AutoRefresh { get; set; }
    public bool DecodeMemory { get; set; }
    public bool KeepOsReady { get; set; }
    public bool HasMachineFile { get; set; }
    public bool DispakBootImageSpecified { get; set; }
    public bool DispakReadyMarkerSpecified { get; set; }
    public SortedDictionary<string, LaunchValueProvenance> Provenance { get; } = new(StringComparer.Ordinal);

    public static LaunchEffectiveState CreateDefaults(LaunchScenario scenario, bool hasQueuedJobs)
    {
        MachineConfigurationId configId = scenario switch
        {
            LaunchScenario.HostedDubna => MachineConfigurationId.HostedDubnaFunctional,
            LaunchScenario.OsDubna => MachineConfigurationId.NativeOsDubnaFunctional,
            LaunchScenario.OsDispak => MachineConfigurationId.NativeOsDispakFunctional,
            LaunchScenario.StandaloneMachine => MachineConfigurationId.StandaloneMachineFile,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
        };
        bool isOs = scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
        var state = new LaunchEffectiveState
        {
            Scenario = scenario,
            Machine = LaunchMachineConfigurations.Create(configId),
            Action = isOs
                ? (hasQueuedJobs ? LaunchAction.LoadOsAndRunQueue : LaunchAction.LoadOs)
                : LaunchAction.RunProgram,
            HostedInstructionLimitDefault = scenario switch
            {
                LaunchScenario.HostedDubna => LaunchLimitBounds.DefaultHostedInstructionLimit,
                LaunchScenario.StandaloneMachine => LaunchLimitBounds.DefaultStandaloneInstructionLimit,
                _ => 0,
            },
            DecodeMemory = !isOs,
            DispakBootImageSpecified = scenario == LaunchScenario.OsDispak,
            DispakReadyMarkerSpecified = scenario == LaunchScenario.OsDispak,
        };
        state.SetMachineConfig(state.Machine, LaunchValueOrigin.ScenarioDefault, null);
        state.Provenance["scenario"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["tempo"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["workMode"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["jit"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["guestClock"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["statistics"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["autoRefresh"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["decodeMemory"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["action"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["keepOsReady"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["limits.hostedInstructionLimit"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["limits.nativeInstructionBudget"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["limits.wallClockTimeoutMs"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["limits.jobInstructionLimit"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["limits.operatorResponseTimeoutInstructions"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["limits.operatorPlannerTimeoutInstructions"] = new(LaunchValueOrigin.ScenarioDefault);
        state.Provenance["limits.operatorCardJobTimeoutInstructions"] = new(LaunchValueOrigin.ScenarioDefault);
        return state;
    }

    public void SetMachineConfig(LaunchMachineConfiguration configuration, LaunchValueOrigin origin, string? sourceId)
    {
        Machine = configuration;
        var provenance = new LaunchValueProvenance(origin, sourceId);
        Provenance["machineConfiguration"] = provenance;
        Provenance["environment"] = provenance;
        Provenance["path"] = provenance;
        Provenance["osFamily"] = provenance;
        Provenance["executionModel"] = provenance;
        Provenance["cpu"] = provenance;
        Provenance["memory"] = provenance;
        Provenance["bufferedMemory"] = provenance;
        Provenance["hostedSupervisorServices"] = provenance;
        Provenance["devices"] = provenance;
        Provenance["timing"] = provenance;
    }

    public void Mark(string key, LaunchValueOrigin origin, string? sourceId) =>
        Provenance[key] = new(origin, sourceId);
}
