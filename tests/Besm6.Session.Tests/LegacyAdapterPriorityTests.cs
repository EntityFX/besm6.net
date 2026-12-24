using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class LegacyAdapterPriorityTests
{
    [TestMethod]
    public void ProfileThenImportedJobOptionsThenCallOverrides()
    {
        MachineProfileCatalog catalog = LaunchTestSupport.Catalog;
        var planner = new LaunchPlanner(catalog);
        var jobOptions = new JobOptions("dub", Speed: "original", InstructionLimit: 123,
            DecodeMemory: false);
        LaunchRequest request = LegacyLaunchAdapter.FromProfile(catalog, "dubna", jobOptions,
            callOverrides: new LaunchOverrides { HostedInstructionLimit = 456 });
        LaunchResolution resolution = planner.Resolve(request);
        LaunchTestSupport.AssertNoErrors(resolution);
        ResolvedLaunchPlan plan = resolution.Plan!;
        Assert.AreEqual(ExecutionSpeed.Original, plan.Tempo);
        Assert.AreEqual(LaunchValueOrigin.CallOverride, plan.Provenance["tempo"].Origin);
        Assert.AreEqual(456, plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.IsFalse(plan.Presentation.DecodeMemory);
        Assert.AreEqual(LaunchValueOrigin.CallOverride, plan.Provenance["decodeMemory"].Origin);

        LaunchResolution callWins = planner.Resolve(LegacyLaunchAdapter.FromProfile(catalog, "dubna",
            jobOptions, new LaunchOverrides { HostedInstructionLimit = 789, Tempo = ExecutionSpeed.Max }));
        LaunchTestSupport.AssertNoErrors(callWins);
        Assert.AreEqual(789, callWins.Plan!.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.AreEqual(ExecutionSpeed.Max, callWins.Plan.Tempo);

        LaunchRequest nullJobOptions = LegacyLaunchAdapter.FromProfile(catalog, "dubna",
            new JobOptions("dub"));
        LaunchResolution profileDefaults = planner.Resolve(nullJobOptions);
        LaunchTestSupport.AssertNoErrors(profileDefaults);
        Assert.AreEqual(20_000_000, profileDefaults.Plan!.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.AreEqual(ExecutionSpeed.Max, profileDefaults.Plan.Tempo);
        Assert.IsTrue(profileDefaults.Plan.Presentation.DecodeMemory);
    }

    [TestMethod]
    public void LegacyWebJobImportSwitchesProfileLikeWebJobOptionsHandler()
    {
        MachineProfileCatalog catalog = LaunchTestSupport.Catalog;
        var planner = new LaunchPlanner(catalog);
        var options = new JobOptions("dub", MachineModel: "buffered", Speed: "original",
            Mode: "full", InstructionLimit: 1234, GuestClock: true, Statistics: false,
            AutoRefresh: true, DecodeMemory: false, Jit: false);
        LaunchRequest request = LegacyLaunchAdapter.FromLegacyWebJob(catalog, "dubna", options,
            callOverrides: new LaunchOverrides { HostedInstructionLimit = 4321 });
        LaunchResolution resolution = planner.Resolve(request);
        LaunchTestSupport.AssertNoErrors(resolution);
        Assert.AreEqual("buffered", resolution.Plan!.PresetId);
        Assert.AreEqual(MachineConfigurationId.DubnaBufferedFunctional, resolution.Plan.Machine.Id);
        Assert.AreEqual(ExecutionSpeed.Original, resolution.Plan.Tempo);
        Assert.AreEqual(4321, resolution.Plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.IsTrue(resolution.Plan.GuestClock);
        Assert.IsTrue(resolution.Plan.Presentation.AutoRefresh);
        Assert.IsFalse(resolution.Plan.Presentation.DecodeMemory);

        LaunchRequest osBootFallback = LegacyLaunchAdapter.FromLegacyWebJob(catalog, "dubna",
            new JobOptions("dub", MachineModel: "os-boot"));
        Assert.AreEqual("os-dubna-card", osBootFallback.PresetId);
        Assert.AreEqual(LaunchScenario.OsDubna, osBootFallback.Scenario);
    }

    [TestMethod]
    public void LegacyCliRunKeepsConfigDefaultsThenCliFlagsAndHeuristic()
    {
        var planner = new LaunchPlanner(LaunchTestSupport.Catalog);
        var configDefaults = new LegacyCliConfigDefaults(
            Speed: ExecutionSpeed.Original,
            DefaultLimit: 500,
            GuestClock: true,
            BufferedMemory: true);
        LaunchRequest defaults = LegacyLaunchAdapter.FromLegacyCliRun(new LegacyCliRunOptions(),
            configDefaults);
        LaunchResolution defaultPlan = planner.Resolve(defaults);
        LaunchTestSupport.AssertNoErrors(defaultPlan);
        Assert.AreEqual(LaunchScenario.HostedDubna, defaultPlan.Plan!.Scenario);
        Assert.AreEqual(ExecutionSpeed.Original, defaultPlan.Plan.Tempo);
        Assert.AreEqual(500, defaultPlan.Plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.IsTrue(defaultPlan.Plan.GuestClock);
        Assert.AreEqual(MachineConfigurationId.DubnaBufferedFunctional, defaultPlan.Plan.Machine.Id);
        Assert.AreEqual(LaunchLegacySource.LegacyCliRun, defaults.LegacySource);

        var cli = new LegacyCliRunOptions(
            Limit: 0,
            Stats: true,
            GuestClock: false,
            BufferedMemory: false,
            SupervisorHostedServices: false,
            SupervisorHardware: false,
            SpeedOverride: ExecutionSpeed.Max);
        LaunchResolution cliPlan = planner.Resolve(LegacyLaunchAdapter.FromLegacyCliRun(cli, configDefaults));
        LaunchTestSupport.AssertNoErrors(cliPlan);
        Assert.AreEqual(ExecutionSpeed.Max, cliPlan.Plan!.Tempo);
        Assert.AreEqual(0, cliPlan.Plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.IsTrue(cliPlan.Plan.Limits.HostedInstructionLimit.IsUnlimited);
        Assert.IsTrue(cliPlan.Plan.CollectStatistics);
        Assert.IsTrue(cliPlan.Plan.GuestClock, "CLI --guest-clock only enables; config guestClock remains true.");
        Assert.AreEqual(MachineConfigurationId.DubnaBufferedFunctional, cliPlan.Plan.Machine.Id);

        LaunchResolution supervisorFunctional = planner.Resolve(LegacyLaunchAdapter.FromLegacyCliRun(
            new LegacyCliRunOptions(SupervisorHostedServices: true),
            new LegacyCliConfigDefaults(BufferedMemory: false, SupervisorHostedServices: false)));
        LaunchTestSupport.AssertNoErrors(supervisorFunctional);
        Assert.AreEqual(MachineConfigurationId.SupervisorFunctionalHosted,
            supervisorFunctional.Plan!.Machine.Id);
        Assert.AreEqual(LaunchEnvironment.Hybrid, supervisorFunctional.Plan.Environment);

        LaunchResolution conflict = planner.Resolve(LegacyLaunchAdapter.FromLegacyCliRun(
            new LegacyCliRunOptions(), new LegacyCliConfigDefaults(
                BufferedMemory: true, SupervisorHostedServices: true)));
        LaunchTestSupport.AssertError(conflict, LaunchIssueCode.IncompatibleConfiguration);

        var hostedHardware = new LegacyCliRunOptions(SupervisorHardware: true, Limit: 999);
        LaunchResolution hostedToolchain = planner.Resolve(LegacyLaunchAdapter.FromLegacyCliRun(
            hostedHardware, new LegacyCliConfigDefaults(BufferedMemory: true),
            programMetadata: new LaunchResourceMetadata("program", LaunchResourceKind.Program, true, 10,
                LaunchResourceFormat.Dub, RequiresHostedSupervisorToolchain: true)));
        LaunchTestSupport.AssertNoErrors(hostedToolchain);
        Assert.AreEqual(LaunchScenario.StandaloneMachine, hostedToolchain.Plan!.Scenario);
        Assert.AreEqual(MachineConfigurationId.SupervisorHardwareHosted, hostedToolchain.Plan.Machine.Id);
        Assert.AreEqual(LaunchEnvironment.Hybrid, hostedToolchain.Plan.Environment);
        Assert.AreEqual(999, hostedToolchain.Plan.Limits.HostedInstructionLimit.EffectiveValue);

        LaunchResolution nativeHardware = planner.Resolve(LegacyLaunchAdapter.FromLegacyCliRun(
            new LegacyCliRunOptions(SupervisorHardware: true),
            programMetadata: new LaunchResourceMetadata("program", LaunchResourceKind.Program, true, 10,
                LaunchResourceFormat.Dub, RequiresHostedSupervisorToolchain: false)));
        LaunchTestSupport.AssertNoErrors(nativeHardware);
        Assert.AreEqual(MachineConfigurationId.SupervisorHardwareClassical, nativeHardware.Plan!.Machine.Id);
        Assert.AreEqual(LaunchEnvironment.StandaloneMachine, nativeHardware.Plan.Environment);
    }

    [TestMethod]
    public void LegacyCliMachineAndOsPreserveMachineFileThenFlagPriority()
    {
        var planner = new LaunchPlanner(LaunchTestSupport.Catalog);
        var machineFile = new MachineFileParameters(
            ExecutionModel: MachineExecutionModel.Hardware,
            Speed: ExecutionSpeed.Original,
            MemoryConfiguration: LaunchMemoryConfiguration.Classical32K,
            InstructionLimit: 1000,
            HasTiming: true);

        LaunchResolution machineFileOnly = planner.Resolve(
            LegacyLaunchAdapter.FromLegacyCliMachine(new LegacyCliMachineOptions(), machineFile));
        LaunchTestSupport.AssertNoErrors(machineFileOnly);
        Assert.AreEqual(MachineExecutionModel.Hardware, machineFileOnly.Plan!.Machine.ExecutionModel);
        Assert.AreEqual(ExecutionSpeed.Original, machineFileOnly.Plan.Tempo);
        Assert.AreEqual(1000, machineFileOnly.Plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.AreEqual(LaunchExecutionPath.StandaloneMachineJson, machineFileOnly.Plan.Path);

        LaunchResolution cliOverrides = planner.Resolve(LegacyLaunchAdapter.FromLegacyCliMachine(
            new LegacyCliMachineOptions(ExecutionModel: MachineExecutionModel.Functional,
                Speed: ExecutionSpeed.Max, Limit: 2000), machineFile));
        LaunchTestSupport.AssertNoErrors(cliOverrides);
        Assert.AreEqual(MachineExecutionModel.Functional, cliOverrides.Plan!.Machine.ExecutionModel);
        Assert.AreEqual(ExecutionSpeed.Max, cliOverrides.Plan.Tempo);
        Assert.AreEqual(2000, cliOverrides.Plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.AreEqual(LaunchValueOrigin.CallOverride, cliOverrides.Plan.Provenance["executionModel"].Origin);
        Assert.AreEqual(LaunchLegacySource.LegacyCliMachine,
            LegacyLaunchAdapter.FromLegacyCliMachine(new LegacyCliMachineOptions(), machineFile).LegacySource);

        var osMachineFile = new MachineFileParameters(
            ExecutionModel: MachineExecutionModel.Hardware,
            Speed: ExecutionSpeed.Original,
            MemoryConfiguration: LaunchMemoryConfiguration.Extended512K,
            NativeOsFamily: LaunchOsFamily.Dispak,
            InstructionLimit: 5000,
            HasBootImage: true,
            HasReadyMarker: true);
        LaunchResolution osDefault = planner.Resolve(
            LegacyLaunchAdapter.FromLegacyCliOs(new LegacyCliOsOptions(), osMachineFile));
        LaunchTestSupport.AssertNoErrors(osDefault);
        Assert.AreEqual(LaunchScenario.OsDispak, osDefault.Plan!.Scenario);
        Assert.AreEqual(MachineExecutionModel.Functional, osDefault.Plan.Machine.ExecutionModel);
        Assert.AreEqual(ExecutionSpeed.Original, osDefault.Plan.Tempo);
        Assert.AreEqual(5000, osDefault.Plan.Limits.NativeInstructionBudget.EffectiveValue);

        LaunchResolution osFlags = planner.Resolve(LegacyLaunchAdapter.FromLegacyCliOs(
            new LegacyCliOsOptions(Limit: 9000, Speed: ExecutionSpeed.Max,
                ExecutionModel: MachineExecutionModel.Hardware, Drum25: true,
                ClockProfile: HardwareClockBasis.ToIi100,
                DeviceProfile: NativeOsDeviceTimingPreset.Historical,
                RunCardJob: false), osMachineFile));
        LaunchTestSupport.AssertNoErrors(osFlags);
        Assert.AreEqual(MachineExecutionModel.Hardware, osFlags.Plan!.Machine.ExecutionModel);
        Assert.AreEqual(ExecutionSpeed.Max, osFlags.Plan.Tempo);
        Assert.AreEqual(9000, osFlags.Plan.Limits.NativeInstructionBudget.EffectiveValue);
        Assert.AreEqual(HardwareClockBasis.ToIi100, osFlags.Plan.Machine.Timing.HardwareClockProfile);
        Assert.AreEqual(NativeOsDeviceTimingPreset.Historical,
            osFlags.Plan.Machine.Timing.DeviceTimingProfile);
        Assert.IsTrue(osFlags.Plan.Machine.Devices.Drum25);
        Assert.AreEqual(LaunchAction.LoadOs, osFlags.Plan.Action);
        Assert.AreEqual(LaunchLegacySource.LegacyCliOs,
            LegacyLaunchAdapter.FromLegacyCliOs(new LegacyCliOsOptions(), osMachineFile).LegacySource);

        LaunchResolution osZeroLimit = planner.Resolve(LegacyLaunchAdapter.FromLegacyCliOs(
            new LegacyCliOsOptions(Limit: 0), osMachineFile));
        LaunchTestSupport.AssertNoErrors(osZeroLimit);
        Assert.AreEqual(5000, osZeroLimit.Plan!.Limits.NativeInstructionBudget.EffectiveValue,
            "OsCommand ignores non-positive CLI limit and falls back to machine config limit.");
    }

    [TestMethod]
    public void LegacyNativeWithNativeOsMachineJsonBootsRealOsInHardwareWithoutHosted()
    {
        MachineProfileCatalog catalog = LaunchTestSupport.Catalog;
        var planner = new LaunchPlanner(catalog);
        MachineFileParameters machineFile = LaunchTestSupport.OsMachineFile(LaunchOsFamily.Dubna,
            model: MachineExecutionModel.Functional, memory: LaunchMemoryConfiguration.Dubna128K);
        var resources = new[] { LaunchTestSupport.Job("job") };
        LaunchContext context = LaunchTestSupport.JobContext();
        LaunchRequest request = LegacyLaunchAdapter.FromProfile(catalog, "native",
            machineFile: machineFile, resources: resources);
        LaunchResolution resolution = planner.Resolve(request, context);
        LaunchTestSupport.AssertNoErrors(resolution);
        Assert.AreEqual(LaunchScenario.OsDubna, resolution.Plan!.Scenario);
        Assert.AreEqual(LaunchEnvironment.NativeOsSession, resolution.Plan.Environment);
        Assert.AreEqual(MachineExecutionModel.Hardware, resolution.Plan.Machine.ExecutionModel);
        Assert.AreEqual(MachineConfigurationId.NativeOsDubnaHardware, resolution.Plan.Machine.Id);
        Assert.IsFalse(resolution.Plan.Machine.HostedSupervisorServices);
        Assert.AreEqual(LaunchAction.LoadOsAndRunQueue, resolution.Plan.Action);
        Assert.IsTrue(resolution.Issues.Any(issue => issue.Code == LaunchIssueCode.LegacyProfileScenarioAdjusted));
    }

    [TestMethod]
    public void LegacySupervisorFunctionalJsonUsesStandaloneFunctionalSupervisor()
    {
        MachineProfileCatalog catalog = LaunchTestSupport.Catalog;
        var planner = new LaunchPlanner(catalog);
        var machineFile = new MachineFileParameters(
            ExecutionModel: MachineExecutionModel.Hardware,
            MemoryConfiguration: LaunchMemoryConfiguration.Dubna128K,
            InstructionLimit: 10,
            HasTiming: true);
        LaunchResolution resolution = planner.Resolve(LegacyLaunchAdapter.FromProfile(catalog,
            "supervisor-functional", machineFile: machineFile));
        LaunchTestSupport.AssertNoErrors(resolution);
        Assert.AreEqual(LaunchScenario.StandaloneMachine, resolution.Plan!.Scenario);
        Assert.AreEqual(LaunchExecutionPath.StandaloneMachineJson, resolution.Plan.Path);
        Assert.AreEqual(MachineExecutionModel.Functional, resolution.Plan.Machine.ExecutionModel);
        Assert.AreEqual(LaunchMemoryConfiguration.Dubna128K, resolution.Plan.Machine.Memory);
        Assert.AreEqual(10, resolution.Plan.Limits.HostedInstructionLimit.EffectiveValue);
    }
}
