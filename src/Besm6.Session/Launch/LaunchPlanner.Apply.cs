using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

namespace Besm6.Session.Launch;

public sealed partial class LaunchPlanner
{
    private static void ApplyMachineFile(LaunchEffectiveState state, MachineFileParameters machineFile,
        LaunchRequest request, List<LaunchIssue> issues)
    {
        state.HasMachineFile = true;
        if (state.Scenario == LaunchScenario.HostedDubna)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.UnsupportedMachineFileForScenario,
                LaunchIssueSeverity.Error, "machineFile", ("scenario", state.Scenario.ToString())));
            return;
        }
        if (machineFile.ExecutionModel is { } modelValue && !Enum.IsDefined(modelValue))
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                "machineFile.executionModel", ("value", modelValue.ToString())));
        if (machineFile.Speed is { } speedValue && !Enum.IsDefined(speedValue))
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                "machineFile.speed", ("value", speedValue.ToString())));
        if (machineFile.MemoryConfiguration is { } memoryValue && !Enum.IsDefined(memoryValue))
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                "machineFile.memoryConfiguration", ("value", memoryValue.ToString())));
        if (machineFile.NativeOsFamily is { } osValue && !Enum.IsDefined(osValue))
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                "machineFile.nativeOsFamily", ("value", osValue.ToString())));
        if (machineFile.HardwareClockProfile is { } clockValue && !Enum.IsDefined(clockValue))
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                "machineFile.hardwareClockProfile", ("value", clockValue.ToString())));
        if (machineFile.NativeOsDeviceProfile is { } deviceValue && !Enum.IsDefined(deviceValue))
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                "machineFile.nativeOsDeviceProfile", ("value", deviceValue.ToString())));

        if (state.Scenario == LaunchScenario.StandaloneMachine)
        {
            ApplyStandaloneMachineFile(state, machineFile, issues);
            return;
        }
        ApplyNativeOsMachineFile(state, machineFile, issues);
    }

    private static void ApplyStandaloneMachineFile(LaunchEffectiveState state, MachineFileParameters machineFile,
        List<LaunchIssue> issues)
    {
        if (machineFile.NativeOsFamily is { } family && family != LaunchOsFamily.None)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.OsFamilyMismatch, LaunchIssueSeverity.Error,
                "machineFile.nativeOsFamily", ("scenario", state.Scenario.ToString()),
                ("machineOsFamily", family.ToString())));
        }
        LaunchMemoryConfiguration memory = machineFile.MemoryConfiguration is { } m && Enum.IsDefined(m)
            ? m : LaunchMemoryConfiguration.Classical32K;
        MachineExecutionModel model = machineFile.ExecutionModel is { } em && Enum.IsDefined(em)
            ? em : MachineExecutionModel.Functional;
        bool hasTiming = machineFile.HasTiming == true;
        var devices = new LaunchDeviceConfiguration(
            LaunchDevicePreset.StandaloneMachineJson,
            IncludesMedia: machineFile.HasMedia ?? false,
            IncludesCardReader: false,
            IncludesPaperTapeReader: false,
            Drum25: machineFile.Drum25 ?? false,
            HasBootImage: false,
            HasReadyMarker: false,
            HasConfiguredJobs: machineFile.HasJobs ?? false);
        LaunchMachineConfiguration baseConfig =
            LaunchMachineConfigurations.Create(MachineConfigurationId.StandaloneMachineFile);
        LaunchMachineConfiguration config = baseConfig with
        {
            Memory = memory,
            ExecutionModel = model,
            Timing = new LaunchTimingConfiguration(hasTiming
                ? LaunchTimingKind.MachineJsonExplicit
                : LaunchTimingKind.MachineJsonNone),
            Devices = devices,
        };
        state.SetMachineConfig(config, LaunchValueOrigin.MachineFile, "machineFile");
        if (machineFile.Speed is { } speed && Enum.IsDefined(speed))
        {
            state.Tempo = speed;
            state.Mark("tempo", LaunchValueOrigin.MachineFile, "machineFile");
        }
        if (machineFile.InstructionLimit is { } limit)
        {
            state.HostedInstructionLimitRequested = limit;
            state.Mark("limits.hostedInstructionLimit", LaunchValueOrigin.MachineFile, "machineFile");
        }
    }

    private static void ApplyNativeOsMachineFile(LaunchEffectiveState state, MachineFileParameters machineFile,
        List<LaunchIssue> issues)
    {
        LaunchOsFamily family = state.Scenario == LaunchScenario.OsDubna ? LaunchOsFamily.Dubna : LaunchOsFamily.Dispak;
        if (machineFile.NativeOsFamily is { } declared && declared != LaunchOsFamily.None && declared != family)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.OsFamilyMismatch, LaunchIssueSeverity.Error,
                "machineFile.nativeOsFamily", ("scenario", state.Scenario.ToString()),
                ("expectedOsFamily", family.ToString()), ("machineOsFamily", declared.ToString())));
        }
        LaunchMemoryConfiguration expectedMemory = family == LaunchOsFamily.Dubna
            ? LaunchMemoryConfiguration.Dubna128K
            : LaunchMemoryConfiguration.Extended512K;
        LaunchMemoryConfiguration requestedMemory = machineFile.MemoryConfiguration is { } m && Enum.IsDefined(m)
            ? LaunchMachineConfigurations.NormalizeNativeOsMemory(m)
            : expectedMemory;
        if (requestedMemory != expectedMemory)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.MemoryConfigurationNotSupportedForOs,
                LaunchIssueSeverity.Error, "machineFile.memoryConfiguration",
                ("osFamily", family.ToString()), ("expected", expectedMemory.ToString()),
                ("actual", machineFile.MemoryConfiguration?.ToString() ?? "")));
        }
        MachineExecutionModel model = machineFile.ExecutionModel is { } em && Enum.IsDefined(em)
            ? em : MachineExecutionModel.Functional;
        MachineConfigurationId id = (family, model) switch
        {
            (LaunchOsFamily.Dubna, MachineExecutionModel.Functional) => MachineConfigurationId.NativeOsDubnaFunctional,
            (LaunchOsFamily.Dubna, MachineExecutionModel.Hardware) => MachineConfigurationId.NativeOsDubnaHardware,
            (LaunchOsFamily.Dispak, MachineExecutionModel.Functional) => MachineConfigurationId.NativeOsDispakFunctional,
            _ => MachineConfigurationId.NativeOsDispakHardware,
        };
        LaunchMachineConfiguration baseConfig = LaunchMachineConfigurations.Create(id);
        LaunchTimingConfiguration timing = model == MachineExecutionModel.Hardware
            ? new LaunchTimingConfiguration(LaunchTimingKind.NativeOsHardwarePreset,
                machineFile.HardwareClockProfile is { } clock && Enum.IsDefined(clock)
                    ? clock : HardwareClockBasis.Book110,
                machineFile.NativeOsDeviceProfile is { } device && Enum.IsDefined(device)
                    ? device : NativeOsDeviceTimingPreset.Transcript)
            : new LaunchTimingConfiguration(LaunchTimingKind.NativeOsFunctional);
        LaunchDeviceConfiguration devices = LaunchMachineConfigurations.CreateNativeOsDevices(
            state.Scenario, machineFile);
        state.DispakBootImageSpecified = state.Scenario == LaunchScenario.OsDispak && machineFile.HasBootImage == true;
        state.DispakReadyMarkerSpecified = state.Scenario == LaunchScenario.OsDispak && machineFile.HasReadyMarker == true;
        state.SetMachineConfig(baseConfig with { Memory = requestedMemory, Timing = timing, Devices = devices },
            LaunchValueOrigin.MachineFile, "machineFile");
        if (machineFile.Speed is { } speed && Enum.IsDefined(speed))
        {
            state.Tempo = speed;
            state.Mark("tempo", LaunchValueOrigin.MachineFile, "machineFile");
        }
        if (machineFile.InstructionLimit is { } limit)
        {
            state.NativeInstructionBudgetRequested = limit;
            state.Mark("limits.nativeInstructionBudget", LaunchValueOrigin.MachineFile, "machineFile");
        }
        if (state.Scenario == LaunchScenario.OsDispak &&
            (machineFile.HasBootImage != true || machineFile.HasReadyMarker != true))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.DispakBootConfigurationMissing,
                LaunchIssueSeverity.Error, "machineFile.bootImage",
                ("hasBootImage", (machineFile.HasBootImage == true).ToString()),
                ("hasReadyMarker", (machineFile.HasReadyMarker == true).ToString())));
        }
    }

    private static void ApplyOverrides(LaunchEffectiveState state, LaunchOverrides overrides,
        LaunchValueOrigin origin, string? sourceId, LaunchScenario scenario, List<LaunchIssue> issues,
        LaunchRequest request, LaunchContext context)
    {
        bool hasDirectGeometry = overrides.CpuProfile is not null || overrides.MemoryConfiguration is not null ||
            overrides.BufferedMemory is not null || overrides.HostedSupervisorServices is not null;
        bool geometryValid = ValidateGeometryEnums(overrides, issues);

        if (overrides.MachineConfiguration is { } configId)
        {
            if (!Enum.IsDefined(configId))
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                    "machineConfiguration", ("value", configId.ToString())));
            }
            else if (configId == MachineConfigurationId.StandaloneMachineFile)
            {
                if (!state.HasMachineFile)
                {
                    issues.Add(LaunchIssue.Create(LaunchIssueCode.UnsupportedMachineConfigurationForScenario,
                        LaunchIssueSeverity.Error, "machineConfiguration",
                        ("configuration", configId.ToString()), ("scenario", scenario.ToString())));
                }
                else if (state.Machine.Id != MachineConfigurationId.StandaloneMachineFile)
                {
                    state.SetMachineConfig(LaunchMachineConfigurations.Create(configId), origin, sourceId);
                }
            }
            else
            {
                LaunchMachineConfiguration config = LaunchMachineConfigurations.Create(configId);
                if (hasDirectGeometry && !GeometryMatches(config, overrides, scenario))
                {
                    issues.Add(LaunchIssue.Create(LaunchIssueCode.IncompatibleConfiguration,
                        LaunchIssueSeverity.Error, "machineConfiguration",
                        ("reason", "geometry-fields-do-not-match-selected-configuration"),
                        ("configuration", configId.ToString())));
                }
                else if (!LaunchMachineConfigurations.IsAllowedForScenario(configId, scenario))
                {
                    issues.Add(LaunchIssue.Create(LaunchIssueCode.UnsupportedMachineConfigurationForScenario,
                        LaunchIssueSeverity.Error, "machineConfiguration",
                        ("configuration", configId.ToString()), ("scenario", scenario.ToString())));
                }
                else
                {
                    state.SetMachineConfig(config, origin, sourceId);
                }
            }
        }
        else if (hasDirectGeometry && geometryValid)
        {
            MachineExecutionModel preferred = overrides.ExecutionModel is { } preferredModel &&
                Enum.IsDefined(preferredModel)
                ? preferredModel : state.Machine.ExecutionModel;
            LaunchOverrides effectiveOverrides = overrides;
            if (scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak &&
                overrides.MemoryConfiguration is { } memory)
            {
                effectiveOverrides = overrides with
                {
                    MemoryConfiguration = LaunchMachineConfigurations.NormalizeNativeOsMemory(memory),
                };
            }
            (LaunchMachineConfiguration? resolved, LaunchIssueCode? code, string? reason) =
                LaunchMachineConfigurations.ResolveGeometry(scenario, effectiveOverrides, preferred,
                    state.HasMachineFile);
            if (resolved is null)
            {
                LaunchIssueCode issueCode = code switch
                {
                    LaunchIssueCode.MemoryConfigurationNotSupportedForOs =>
                        LaunchIssueCode.MemoryConfigurationNotSupportedForOs,
                    LaunchIssueCode.AmbiguousMachineConfiguration =>
                        LaunchIssueCode.AmbiguousMachineConfiguration,
                    _ => LaunchIssueCode.IncompatibleConfiguration,
                };
                issues.Add(LaunchIssue.Create(issueCode, LaunchIssueSeverity.Error, "machineConfiguration",
                    ("reason", reason ?? ""), ("scenario", scenario.ToString())));
            }
            else
            {
                state.SetMachineConfig(resolved, origin, sourceId);
            }
        }

        if (overrides.ExecutionModel is { } model)
        {
            if (!Enum.IsDefined(model))
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                    "executionModel", ("value", model.ToString())));
            }
            else if (state.Machine.ExecutionModel != model)
            {
                LaunchMachineConfiguration? switched =
                    LaunchMachineConfigurations.WithExecutionModel(state.Machine, model);
                if (switched is null)
                {
                    issues.Add(LaunchIssue.Create(LaunchIssueCode.IncompatibleConfiguration,
                        LaunchIssueSeverity.Error, "executionModel",
                        ("configuration", state.Machine.Id.ToString()),
                        ("currentModel", state.Machine.ExecutionModel.ToString()),
                        ("requestedModel", model.ToString())));
                }
                else
                {
                    state.SetMachineConfig(switched, origin, sourceId);
                }
            }
        }

        ApplyTimingAndDeviceOverrides(state, overrides, origin, sourceId, issues);

        if (overrides.Tempo is { } tempo)
        {
            if (!Enum.IsDefined(tempo))
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                    "tempo", ("value", tempo.ToString())));
            else
            {
                state.Tempo = tempo;
                state.Mark("tempo", origin, sourceId);
            }
        }
        if (overrides.WorkMode is { } workMode)
        {
            if (!Enum.IsDefined(workMode))
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                    "workMode", ("value", workMode.ToString())));
            else
            {
                state.WorkMode = workMode;
                state.Mark("workMode", origin, sourceId);
            }
        }
        if (overrides.Jit is { } jit)
        {
            state.Jit = jit;
            state.Mark("jit", origin, sourceId);
        }
        if (overrides.GuestClock is { } guestClock)
        {
            state.GuestClock = guestClock;
            state.Mark("guestClock", origin, sourceId);
        }
        if (overrides.Statistics is { } statistics)
        {
            state.Statistics = statistics;
            state.Mark("statistics", origin, sourceId);
        }
        if (overrides.AutoRefresh is { } autoRefresh)
        {
            state.AutoRefresh = autoRefresh;
            state.Mark("autoRefresh", origin, sourceId);
        }
        if (overrides.DecodeMemory is { } decodeMemory)
        {
            state.DecodeMemory = decodeMemory;
            state.Mark("decodeMemory", origin, sourceId);
        }
        if (overrides.KeepOsReady is { } keepOsReady)
        {
            state.KeepOsReady = keepOsReady;
            state.Mark("keepOsReady", origin, sourceId);
        }
        ApplyLimitOverride(overrides.HostedInstructionLimit, value => state.HostedInstructionLimitRequested = value,
            "limits.hostedInstructionLimit", state, origin, sourceId);
        ApplyLimitOverride(overrides.NativeInstructionBudget, value => state.NativeInstructionBudgetRequested = value,
            "limits.nativeInstructionBudget", state, origin, sourceId);
        ApplyLimitOverride(overrides.WallClockTimeoutMs, value => state.WallClockTimeoutRequested = value,
            "limits.wallClockTimeoutMs", state, origin, sourceId);
        ApplyLimitOverride(overrides.JobInstructionLimit, value => state.JobInstructionLimitRequested = value,
            "limits.jobInstructionLimit", state, origin, sourceId);
        ApplyLimitOverride(overrides.OperatorResponseTimeoutInstructions,
            value => state.OperatorResponseTimeoutRequested = value,
            "limits.operatorResponseTimeoutInstructions", state, origin, sourceId);
        ApplyLimitOverride(overrides.OperatorPlannerTimeoutInstructions,
            value => state.OperatorPlannerTimeoutRequested = value,
            "limits.operatorPlannerTimeoutInstructions", state, origin, sourceId);
        ApplyLimitOverride(overrides.OperatorCardJobTimeoutInstructions,
            value => state.OperatorCardJobTimeoutRequested = value,
            "limits.operatorCardJobTimeoutInstructions", state, origin, sourceId);
    }

    private static void ApplyLimitOverride(long? value, Action<long?> setter, string provenanceKey,
        LaunchEffectiveState state, LaunchValueOrigin origin, string? sourceId)
    {
        if (value is null) return;
        setter(value);
        state.Mark(provenanceKey, origin, sourceId);
    }

    private static bool ValidateGeometryEnums(LaunchOverrides overrides, List<LaunchIssue> issues)
    {
        bool valid = true;
        if (overrides.CpuProfile is { } cpu && !Enum.IsDefined(cpu))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                "cpuProfile", ("value", cpu.ToString())));
            valid = false;
        }
        if (overrides.MemoryConfiguration is { } memory && !Enum.IsDefined(memory))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                "memoryConfiguration", ("value", memory.ToString())));
            valid = false;
        }
        return valid;
    }

    private static bool GeometryMatches(LaunchMachineConfiguration config, LaunchOverrides overrides,
        LaunchScenario scenario)
    {
        if (overrides.CpuProfile is { } cpu && config.Cpu != cpu) return false;
        if (overrides.MemoryConfiguration is { } memory)
        {
            LaunchMemoryConfiguration normalized = scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak
                ? LaunchMachineConfigurations.NormalizeNativeOsMemory(memory) : memory;
            if (config.Memory != normalized) return false;
        }
        if (overrides.BufferedMemory is { } buffered && config.BufferedMemory != buffered) return false;
        if (overrides.HostedSupervisorServices is { } hosted &&
            config.HostedSupervisorServices != hosted) return false;
        return true;
    }

    private static void ApplyTimingAndDeviceOverrides(LaunchEffectiveState state, LaunchOverrides overrides,
        LaunchValueOrigin origin, string? sourceId, List<LaunchIssue> issues)
    {
        if (overrides.HardwareClockProfile is { } clock)
        {
            if (!Enum.IsDefined(clock))
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                    "hardwareClockProfile", ("value", clock.ToString())));
            }
            else if (state.Machine.Id is MachineConfigurationId.SupervisorHardwareClassical
                or MachineConfigurationId.SupervisorHardwareHosted)
            {
                state.Machine = state.Machine with
                {
                    Timing = new LaunchTimingConfiguration(LaunchTimingKind.HardwareSupervisorDefaults, clock),
                };
                state.Mark("timing", origin, sourceId);
            }
            else if (state.Machine.Id is MachineConfigurationId.NativeOsDubnaHardware
                or MachineConfigurationId.NativeOsDispakHardware)
            {
                state.Machine = state.Machine with
                {
                    Timing = state.Machine.Timing with
                    {
                        Kind = LaunchTimingKind.NativeOsHardwarePreset,
                        HardwareClockProfile = clock,
                        DeviceTimingProfile = state.Machine.Timing.DeviceTimingProfile
                            ?? NativeOsDeviceTimingPreset.Transcript,
                    },
                };
                state.Mark("timing", origin, sourceId);
            }
            else
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.TimingOverrideUnsupportedForPath,
                    LaunchIssueSeverity.Error, "hardwareClockProfile",
                    ("configuration", state.Machine.Id.ToString()),
                    ("executionModel", state.Machine.ExecutionModel.ToString())));
            }
        }
        if (overrides.NativeOsDeviceProfile is { } device)
        {
            if (!Enum.IsDefined(device))
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                    "nativeOsDeviceProfile", ("value", device.ToString())));
            }
            else if (state.Machine.Id is MachineConfigurationId.NativeOsDubnaHardware
                or MachineConfigurationId.NativeOsDispakHardware)
            {
                state.Machine = state.Machine with
                {
                    Timing = state.Machine.Timing with
                    {
                        Kind = LaunchTimingKind.NativeOsHardwarePreset,
                        HardwareClockProfile = state.Machine.Timing.HardwareClockProfile
                            ?? HardwareClockBasis.Book110,
                        DeviceTimingProfile = device,
                    },
                };
                state.Mark("timing", origin, sourceId);
            }
            else
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.TimingOverrideUnsupportedForPath,
                    LaunchIssueSeverity.Error, "nativeOsDeviceProfile",
                    ("configuration", state.Machine.Id.ToString()),
                    ("executionModel", state.Machine.ExecutionModel.ToString())));
            }
        }
        if (overrides.Drum25 is { } drum25)
        {
            if (state.Scenario is not (LaunchScenario.OsDubna or LaunchScenario.OsDispak))
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.DeviceOverrideUnsupportedForPath,
                    LaunchIssueSeverity.Error, "drum25", ("scenario", state.Scenario.ToString())));
            }
            else
            {
                state.Machine = state.Machine with
                {
                    Devices = state.Machine.Devices with { Drum25 = drum25 },
                };
                state.Mark("devices", origin, sourceId);
            }
        }
    }

    private static void ValidatePlan(LaunchEffectiveState state, LaunchRequest request, LaunchContext context,
        ResolvedLaunchQuotas quotas, bool quotasValid, List<LaunchIssue> issues)
    {
        if (!Enum.IsDefined(state.Tempo))
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                "tempo", ("value", state.Tempo.ToString())));
        if (!Enum.IsDefined(state.WorkMode))
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                "workMode", ("value", state.WorkMode.ToString())));
        if (!Enum.IsDefined(state.Action))
            issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                "action", ("value", state.Action.ToString())));

        HostCapabilities host = context.Host;
        bool pathUnavailable = state.Machine.Environment switch
        {
            LaunchEnvironment.HostedSession => !host.HostedSessionAvailable,
            LaunchEnvironment.Hybrid => !host.HybridAvailable,
            LaunchEnvironment.StandaloneMachine => !host.StandaloneMachineAvailable,
            LaunchEnvironment.NativeOsSession => !host.NativeOsAvailable,
            _ => true,
        };
        if (pathUnavailable)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.PathUnavailableOnHost, LaunchIssueSeverity.Error,
                "environment", ("environment", state.Machine.Environment.ToString()),
                ("platform", host.Platform.ToString())));
        }

        if (state.Jit)
        {
            if (state.WorkMode != LaunchWorkMode.Full)
                issues.Add(LaunchIssue.Create(LaunchIssueCode.JitRequiresFullMode,
                    LaunchIssueSeverity.Error, "jit"));
            if (!host.JitAvailable)
                issues.Add(LaunchIssue.Create(LaunchIssueCode.JitUnavailableOnHost,
                    LaunchIssueSeverity.Error, "jit", ("platform", host.Platform.ToString())));
        }
        if (state.WorkMode == LaunchWorkMode.Debug)
        {
            if (state.Machine.Environment == LaunchEnvironment.NativeOsSession)
                issues.Add(LaunchIssue.Create(LaunchIssueCode.DebugUnsupportedForNativeOs,
                    LaunchIssueSeverity.Error, "workMode"));
            if (!host.DebugAvailable)
                issues.Add(LaunchIssue.Create(LaunchIssueCode.DebugUnavailableOnHost,
                    LaunchIssueSeverity.Error, "workMode", ("platform", host.Platform.ToString())));
            if (state.Machine.ExecutionModel == MachineExecutionModel.Hardware && !host.HardwareDebugAvailable)
                issues.Add(LaunchIssue.Create(LaunchIssueCode.HardwareDebugUnavailableOnHost,
                    LaunchIssueSeverity.Error, "workMode", ("platform", host.Platform.ToString())));
        }

        bool isOsScenario = state.Scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
        if (state.KeepOsReady && !isOsScenario)
            issues.Add(LaunchIssue.Create(LaunchIssueCode.KeepOsReadyRequiresOsScenario,
                LaunchIssueSeverity.Error, "keepOsReady", ("scenario", state.Scenario.ToString())));
        if (isOsScenario && !host.LiveOsQueueAvailable &&
            (state.KeepOsReady || state.Action == LaunchAction.LoadOsAndRunQueue))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.LiveOsQueueUnavailableOnHost,
                LaunchIssueSeverity.Error, "action", ("platform", host.Platform.ToString())));
        }

        if (Enum.IsDefined(state.Action))
        {
            if (isOsScenario && state.Action == LaunchAction.RunProgram ||
                !isOsScenario && state.Action != LaunchAction.RunProgram)
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidActionForScenario,
                    LaunchIssueSeverity.Error, "action",
                    ("action", state.Action.ToString()), ("scenario", state.Scenario.ToString())));
            }
        }
        if (isOsScenario && state.Action == LaunchAction.LoadOs &&
            request.Resources.Any(resource => resource?.Kind == LaunchResourceKind.Job))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.QueuedJobsNotExecuted,
                LaunchIssueSeverity.Warning, "action"));
        }

        if (state.Scenario == LaunchScenario.OsDubna &&
            state.Machine.Memory != LaunchMemoryConfiguration.Dubna128K &&
            !issues.Any(issue => issue.Code == LaunchIssueCode.MemoryConfigurationNotSupportedForOs))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.MemoryConfigurationNotSupportedForOs,
                LaunchIssueSeverity.Error, "memoryConfiguration",
                ("osFamily", LaunchOsFamily.Dubna.ToString()),
                ("expected", LaunchMemoryConfiguration.Dubna128K.ToString()),
                ("actual", state.Machine.Memory.ToString())));
        }
        if (state.Scenario == LaunchScenario.OsDispak &&
            state.Machine.Memory != LaunchMemoryConfiguration.Extended512K &&
            !issues.Any(issue => issue.Code == LaunchIssueCode.MemoryConfigurationNotSupportedForOs))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.MemoryConfigurationNotSupportedForOs,
                LaunchIssueSeverity.Error, "memoryConfiguration",
                ("osFamily", LaunchOsFamily.Dispak.ToString()),
                ("expected", LaunchMemoryConfiguration.Extended512K.ToString()),
                ("actual", state.Machine.Memory.ToString())));
        }

        if (state.Machine.ExecutionModel == MachineExecutionModel.Hardware &&
            state.Machine.Id == MachineConfigurationId.StandaloneMachineFile &&
            !state.Machine.Timing.HasExplicitMachineTiming)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.HardwareRequiresTiming,
                LaunchIssueSeverity.Error, "machineFile.timing"));
        }

        ValidateLimitRange(state.HostedInstructionLimitRequested, 0,
            LaunchLimitBounds.MaxHostedInstructionLimit, "limits.hostedInstructionLimit", issues);
        ValidateLimitRange(state.NativeInstructionBudgetRequested, 0,
            LaunchLimitBounds.MaxNativeInstructionBudget, "limits.nativeInstructionBudget", issues);
        ValidateLimitRange(state.WallClockTimeoutRequested, 0,
            LaunchLimitBounds.MaxWallClockTimeoutMs, "limits.wallClockTimeoutMs", issues);
        ValidateLimitRange(state.JobInstructionLimitRequested, 0,
            LaunchLimitBounds.MaxJobInstructionLimit, "limits.jobInstructionLimit", issues);
        ValidateLimitRange(state.OperatorResponseTimeoutRequested, 1,
            LaunchLimitBounds.MaxNativeInstructionBudget, "limits.operatorResponseTimeoutInstructions", issues);
        ValidateLimitRange(state.OperatorPlannerTimeoutRequested, 1,
            LaunchLimitBounds.MaxNativeInstructionBudget, "limits.operatorPlannerTimeoutInstructions", issues);
        ValidateLimitRange(state.OperatorCardJobTimeoutRequested, 1,
            LaunchLimitBounds.MaxNativeInstructionBudget, "limits.operatorCardJobTimeoutInstructions", issues);

        if (state.Machine.Environment == LaunchEnvironment.NativeOsSession &&
            state.WallClockTimeoutRequested is > 0)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.UnsupportedLimitForPath,
                LaunchIssueSeverity.Error, "limits.wallClockTimeoutMs",
                ("environment", state.Machine.Environment.ToString())));
        }
    }

    private static void ValidateLimitRange(long? value, long minimum, long maximum, string field,
        List<LaunchIssue> issues)
    {
        if (value is not { } number || number >= minimum && number <= maximum) return;
        issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidLimit, LaunchIssueSeverity.Error, field,
            ("value", number.ToString()), ("minimum", minimum.ToString()), ("maximum", maximum.ToString())));
    }

    private static List<ResolvedLaunchResource> ValidateResources(LaunchEffectiveState state,
        LaunchRequest request, LaunchContext context, ResolvedLaunchQuotas quotas, List<LaunchIssue> issues)
    {
        var resolved = new List<ResolvedLaunchResource>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int pendingJobs = 0;
        long stagedBytes = 0;
        bool isOs = state.Scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
        foreach (LaunchResourceReference? reference in request.Resources)
        {
            if (reference is null)
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                    "resources", ("reason", "null-resource-reference")));
                continue;
            }
            if (string.IsNullOrWhiteSpace(reference.Id))
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                    "resources.id", ("reason", "empty-resource-id")));
                continue;
            }
            string field = "resources." + reference.Id;
            if (!seen.Add(reference.Id))
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.DuplicateResourceId, LaunchIssueSeverity.Error,
                    field, ("id", reference.Id)));
                continue;
            }
            if (!context.ResourceMetadata.TryGetValue(reference.Id, out LaunchResourceMetadata? metadata) ||
                metadata is null)
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.ResourceMetadataMissing, LaunchIssueSeverity.Error,
                    field, ("id", reference.Id)));
                continue;
            }
            if (!Enum.IsDefined(reference.Kind) || !Enum.IsDefined(metadata.Kind))
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidValue, LaunchIssueSeverity.Error,
                    field, ("id", reference.Id), ("reason", "invalid-resource-kind")));
                continue;
            }
            if (metadata.Kind != reference.Kind)
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.ResourceKindMismatch, LaunchIssueSeverity.Error,
                    field, ("id", reference.Id), ("expected", reference.Kind.ToString()),
                    ("actual", metadata.Kind.ToString())));
            }
            if (metadata.SizeBytes is < 0)
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidResourceMetadata, LaunchIssueSeverity.Error,
                    field, ("id", reference.Id), ("reason", "negative-size")));
            }
            if (metadata.MaxBytes is <= 0)
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.InvalidResourceMetadata, LaunchIssueSeverity.Error,
                    field, ("id", reference.Id), ("reason", "non-positive-max-bytes")));
            }
            if (reference.Kind is LaunchResourceKind.Program or LaunchResourceKind.Job)
            {
                if (metadata.Format is not (LaunchResourceFormat.Unknown or LaunchResourceFormat.Dub))
                {
                    issues.Add(LaunchIssue.Create(LaunchIssueCode.ResourceFormatMismatch, LaunchIssueSeverity.Error,
                        field, ("id", reference.Id), ("expected", "dub"),
                        ("actual", metadata.Format.ToString())));
                }
            }
            else if (reference.Kind == LaunchResourceKind.MachineConfiguration &&
                metadata.Format is not (LaunchResourceFormat.Unknown or LaunchResourceFormat.MachineJson))
            {
                issues.Add(LaunchIssue.Create(LaunchIssueCode.ResourceFormatMismatch, LaunchIssueSeverity.Error,
                    field, ("id", reference.Id), ("expected", "machineJson"),
                    ("actual", metadata.Format.ToString())));
            }
            if (!metadata.Exists)
            {
                LaunchIssueCode code = isOs && reference.Kind is LaunchResourceKind.Media or LaunchResourceKind.BootImage
                    ? LaunchIssueCode.NativeOsMediaUnavailable
                    : LaunchIssueCode.ResourceNotFound;
                issues.Add(LaunchIssue.Create(code, LaunchIssueSeverity.Error, field,
                    ("id", reference.Id), ("kind", reference.Kind.ToString())));
                continue;
            }
            if (metadata.SizeBytes is { } size && size >= 0)
            {
                if (reference.Kind == LaunchResourceKind.Job) pendingJobs++;
                if (reference.Kind is LaunchResourceKind.Program or LaunchResourceKind.Job)
                {
                    long limit = quotas.MaxJobBytes;
                    if (metadata.MaxBytes is { } perInput && perInput > 0) limit = Math.Min(limit, perInput);
                    if (size > limit)
                    {
                        issues.Add(LaunchIssue.Create(LaunchIssueCode.JobSizeQuotaExceeded,
                            LaunchIssueSeverity.Error, field, ("id", reference.Id),
                            ("size", size.ToString()), ("limit", limit.ToString())));
                    }
                }
                stagedBytes = size > long.MaxValue - stagedBytes ? long.MaxValue : stagedBytes + size;
            }
            else if (reference.Kind == LaunchResourceKind.Job)
            {
                pendingJobs++;
            }
            resolved.Add(new ResolvedLaunchResource(reference.Id, reference.Kind, reference.DisplayName,
                metadata.Format, metadata.SizeBytes, metadata.RequiresHostedSupervisorToolchain ?? false));
        }
        if (pendingJobs > quotas.MaxPendingJobs)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.PendingJobsQuotaExceeded, LaunchIssueSeverity.Error,
                "resources", ("count", pendingJobs.ToString()), ("limit", quotas.MaxPendingJobs.ToString())));
        }
        if (stagedBytes > quotas.MaxStagedInputBytesPerSession)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.StagedInputQuotaExceeded, LaunchIssueSeverity.Error,
                "resources", ("size", stagedBytes.ToString()),
                ("limit", quotas.MaxStagedInputBytesPerSession.ToString())));
        }
        return resolved;
    }

    private static ResolvedLaunchLimits BuildLimits(LaunchEffectiveState state)
    {
        bool nativePath = state.Machine.Environment == LaunchEnvironment.NativeOsSession;
        bool hostedPath = !nativePath;

        long hostedEffective = state.HostedInstructionLimitRequested ?? state.HostedInstructionLimitDefault;
        var hosted = new ResolvedLimit(
            LaunchLimitKind.HostedInstructionLimit,
            LaunchLimitScope.HostedRun,
            state.HostedInstructionLimitRequested,
            hostedEffective,
            IsUnlimited: hostedEffective == 0,
            UsesDefault: state.HostedInstructionLimitRequested is null,
            AppliesToPlan: hostedPath);

        long? nativeRequested = state.NativeInstructionBudgetRequested;
        long nativeEffective = nativeRequested is null or 0
            ? LaunchLimitBounds.DefaultNativeInstructionBudget
            : nativeRequested.Value;
        var native = new ResolvedLimit(
            LaunchLimitKind.NativeInstructionBudget,
            LaunchLimitScope.NativeOsSession,
            nativeRequested,
            nativeEffective,
            IsUnlimited: false,
            UsesDefault: nativeRequested is null or 0,
            AppliesToPlan: nativePath);

        long wallEffective = state.WallClockTimeoutRequested ?? 0;
        var wall = new ResolvedLimit(
            LaunchLimitKind.WallClockTimeout,
            LaunchLimitScope.WallClock,
            state.WallClockTimeoutRequested,
            wallEffective,
            IsUnlimited: wallEffective == 0,
            UsesDefault: state.WallClockTimeoutRequested is null,
            AppliesToPlan: hostedPath);

        long operatorResponse = state.OperatorResponseTimeoutRequested
            ?? LaunchLimitBounds.DefaultOperatorResponseTimeoutInstructions;
        long operatorPlanner = state.OperatorPlannerTimeoutRequested
            ?? LaunchLimitBounds.DefaultOperatorPlannerTimeoutInstructions;
        long operatorCardJob = state.OperatorCardJobTimeoutRequested
            ?? LaunchLimitBounds.DefaultOperatorCardJobTimeoutInstructions;

        var jobRequested = state.JobInstructionLimitRequested;
        long jobEffective = jobRequested ?? 0;
        return new ResolvedLaunchLimits(
            hosted,
            native,
            wall,
            new ResolvedLimit(LaunchLimitKind.OperatorResponseTimeout, LaunchLimitScope.OperatorPhase,
                state.OperatorResponseTimeoutRequested, operatorResponse, false,
                state.OperatorResponseTimeoutRequested is null, nativePath),
            new ResolvedLimit(LaunchLimitKind.OperatorPlannerTimeout, LaunchLimitScope.OperatorPhase,
                state.OperatorPlannerTimeoutRequested, operatorPlanner, false,
                state.OperatorPlannerTimeoutRequested is null, nativePath),
            new ResolvedLimit(LaunchLimitKind.OperatorCardJobTimeout, LaunchLimitScope.OperatorPhase,
                state.OperatorCardJobTimeoutRequested, operatorCardJob, false,
                state.OperatorCardJobTimeoutRequested is null, nativePath),
            new ResolvedLimit(LaunchLimitKind.JobInstructionLimit, LaunchLimitScope.Job,
                jobRequested, jobEffective, IsUnlimited: jobEffective == 0,
                UsesDefault: jobRequested is null, AppliesToPlan: true));
    }
}
