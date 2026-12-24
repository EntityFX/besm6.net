using Besm6.Runtime.Configuration;
using Besm6.Runtime.Machine;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class LegacyProfileResolutionTests
{
    [TestMethod]
    public void AllNineLegacyIdsResolveToExpectedPlans()
    {
        LaunchContext context = LaunchTestSupport.ProgramContext();
        var resources = new[] { LaunchTestSupport.Program() };

        LaunchResolution hosted = LaunchTestSupport.ResolveProfile("hosted", context, resources: resources);
        LaunchTestSupport.AssertNoErrors(hosted);
        Assert.AreEqual(LaunchScenario.HostedDubna, hosted.Plan!.Scenario);
        Assert.AreEqual(LaunchEnvironment.HostedSession, hosted.Plan.Environment);
        Assert.AreEqual(LaunchExecutionPath.HostedRunSession, hosted.Plan.Path);
        Assert.AreEqual(MachineConfigurationId.HostedDubnaFunctional, hosted.Plan.Machine.Id);
        Assert.AreEqual(MachineCpuProfile.Dubna, hosted.Plan.Machine.Cpu);
        Assert.AreEqual(LaunchMemoryConfiguration.Classical32K, hosted.Plan.Machine.Memory);
        Assert.IsFalse(hosted.Plan.Machine.BufferedMemory);
        Assert.IsFalse(hosted.Plan.Machine.HostedSupervisorServices);
        Assert.AreEqual(MachineExecutionModel.Functional, hosted.Plan.Machine.ExecutionModel);
        Assert.AreEqual(ExecutionSpeed.Max, hosted.Plan.Tempo);
        Assert.AreEqual(LaunchWorkMode.Full, hosted.Plan.WorkMode);
        Assert.IsFalse(hosted.Plan.JitEnabled);
        Assert.IsTrue(hosted.Plan.Presentation.DecodeMemory);
        Assert.IsFalse(hosted.Plan.KeepOsReady);
        Assert.AreEqual(LaunchAction.RunProgram, hosted.Plan.Action);
        Assert.AreEqual(20_000_000, hosted.Plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.AreEqual("hosted", hosted.Plan.PresetId);
        Assert.AreEqual(1, hosted.Plan.PresetVersion);

        LaunchResolution dubna = LaunchTestSupport.ResolveProfile("dubna", context, resources: resources);
        LaunchTestSupport.AssertNoErrors(dubna);
        Assert.AreEqual(LaunchScenario.HostedDubna, dubna.Plan!.Scenario);
        Assert.AreEqual(LaunchEnvironment.HostedSession, dubna.Plan.Environment);
        Assert.AreEqual(MachineConfigurationId.HostedDubnaFunctional, dubna.Plan.Machine.Id);
        Assert.IsFalse(dubna.Plan.Machine.BufferedMemory);
        Assert.AreEqual("dubna", dubna.Plan.PresetId);

        LaunchResolution buffered = LaunchTestSupport.ResolveProfile("buffered", context, resources: resources);
        LaunchTestSupport.AssertNoErrors(buffered);
        Assert.AreEqual(LaunchScenario.HostedDubna, buffered.Plan!.Scenario);
        Assert.AreEqual(LaunchEnvironment.HostedSession, buffered.Plan.Environment);
        Assert.AreEqual(MachineConfigurationId.DubnaBufferedFunctional, buffered.Plan.Machine.Id);
        Assert.IsTrue(buffered.Plan.Machine.BufferedMemory);
        Assert.AreEqual(LaunchMemoryConfiguration.Classical32K, buffered.Plan.Machine.Memory);

        LaunchResolution supervisorFunctional =
            LaunchTestSupport.ResolveProfile("supervisor-functional", context, resources: resources);
        LaunchTestSupport.AssertNoErrors(supervisorFunctional);
        Assert.AreEqual(LaunchScenario.HostedDubna, supervisorFunctional.Plan!.Scenario);
        Assert.AreEqual(LaunchEnvironment.Hybrid, supervisorFunctional.Plan.Environment);
        Assert.AreEqual(LaunchExecutionPath.HostedSupervisorMachine, supervisorFunctional.Plan.Path);
        Assert.AreEqual(MachineConfigurationId.SupervisorFunctionalHosted, supervisorFunctional.Plan.Machine.Id);
        Assert.AreEqual(MachineCpuProfile.Supervisor, supervisorFunctional.Plan.Machine.Cpu);
        Assert.IsTrue(supervisorFunctional.Plan.Machine.HostedSupervisorServices);
        Assert.AreEqual(MachineExecutionModel.Functional, supervisorFunctional.Plan.Machine.ExecutionModel);

        LaunchResolution supervisorHardware =
            LaunchTestSupport.ResolveProfile("supervisor-hardware", context, resources: resources);
        LaunchTestSupport.AssertNoErrors(supervisorHardware);
        Assert.AreEqual(LaunchScenario.StandaloneMachine, supervisorHardware.Plan!.Scenario);
        Assert.AreEqual(LaunchEnvironment.StandaloneMachine, supervisorHardware.Plan.Environment);
        Assert.AreEqual(LaunchExecutionPath.StandaloneHardwareSupervisor, supervisorHardware.Plan.Path);
        Assert.AreEqual(MachineConfigurationId.SupervisorHardwareClassical, supervisorHardware.Plan.Machine.Id);
        Assert.AreEqual(MachineCpuProfile.Supervisor, supervisorHardware.Plan.Machine.Cpu);
        Assert.AreEqual(MachineExecutionModel.Hardware, supervisorHardware.Plan.Machine.ExecutionModel);
        Assert.AreEqual(LaunchMemoryConfiguration.Classical32K, supervisorHardware.Plan.Machine.Memory);
        Assert.IsFalse(supervisorHardware.Plan.Machine.HostedSupervisorServices);
        Assert.IsFalse(supervisorHardware.Issues.Any(issue => issue.Code == LaunchIssueCode.LegacyHostedToolchainFallback));

        LaunchResolution native = LaunchTestSupport.ResolveProfile("native", context, resources: resources);
        LaunchTestSupport.AssertNoErrors(native);
        Assert.AreEqual(LaunchScenario.StandaloneMachine, native.Plan!.Scenario);
        Assert.AreEqual(LaunchEnvironment.StandaloneMachine, native.Plan.Environment);
        Assert.AreEqual(LaunchExecutionPath.StandaloneHardwareSupervisor, native.Plan.Path);
        Assert.AreEqual(MachineConfigurationId.SupervisorHardwareClassical, native.Plan.Machine.Id);
        Assert.AreEqual(MachineExecutionModel.Hardware, native.Plan.Machine.ExecutionModel);

        foreach (string profileId in new[] { "os-dubna", "os-dubna-card" })
        {
            LaunchResolution os = LaunchTestSupport.ResolveProfile(profileId, LaunchTestSupport.ProgramContext(),
                resources: resources);
            LaunchTestSupport.AssertNoErrors(os);
            Assert.AreEqual(LaunchScenario.OsDubna, os.Plan!.Scenario, profileId);
            Assert.AreEqual(LaunchEnvironment.NativeOsSession, os.Plan.Environment, profileId);
            Assert.AreEqual(LaunchExecutionPath.NativeOsBoot, os.Plan.Path, profileId);
            Assert.AreEqual(LaunchOsFamily.Dubna, os.Plan.OsFamily, profileId);
            Assert.AreEqual(MachineConfigurationId.NativeOsDubnaFunctional, os.Plan.Machine.Id, profileId);
            Assert.AreEqual(LaunchMemoryConfiguration.Dubna128K, os.Plan.Machine.Memory, profileId);
            Assert.AreEqual(MachineExecutionModel.Functional, os.Plan.Machine.ExecutionModel, profileId);
            Assert.IsFalse(os.Plan.Machine.HostedSupervisorServices, profileId);
            Assert.IsFalse(os.Plan.Presentation.DecodeMemory, profileId);
            Assert.AreEqual(LaunchAction.LoadOs, os.Plan.Action, profileId);
            Assert.AreEqual(1_000_000_000, os.Plan.Limits.NativeInstructionBudget.EffectiveValue, profileId);
            Assert.AreEqual(LaunchLimitScope.NativeOsSession, os.Plan.Limits.NativeInstructionBudget.Scope, profileId);
            Assert.IsTrue(os.Plan.Limits.NativeInstructionBudget.AppliesToPlan, profileId);
            Assert.IsFalse(os.Plan.Limits.HostedInstructionLimit.AppliesToPlan, profileId);
            Assert.IsFalse(os.Plan.KeepOsReady, profileId);
        }

        LaunchResolution dispak = LaunchTestSupport.ResolveProfile("dispak", LaunchTestSupport.ProgramContext(),
            resources: resources);
        LaunchTestSupport.AssertNoErrors(dispak);
        Assert.AreEqual(LaunchScenario.OsDispak, dispak.Plan!.Scenario);
        Assert.AreEqual(LaunchEnvironment.NativeOsSession, dispak.Plan.Environment);
        Assert.AreEqual(LaunchExecutionPath.NativeOsBoot, dispak.Plan.Path);
        Assert.AreEqual(LaunchOsFamily.Dispak, dispak.Plan.OsFamily);
        Assert.AreEqual(MachineConfigurationId.NativeOsDispakFunctional, dispak.Plan.Machine.Id);
        Assert.AreEqual(LaunchMemoryConfiguration.Extended512K, dispak.Plan.Machine.Memory);
        Assert.IsTrue(dispak.Plan.Machine.Devices.HasBootImage);
        Assert.IsTrue(dispak.Plan.Machine.Devices.HasReadyMarker);
        Assert.IsTrue(dispak.Plan.Machine.Devices.IncludesPaperTapeReader);
        Assert.IsFalse(dispak.Plan.Machine.HostedSupervisorServices);
        Assert.AreEqual(1_000_000_000, dispak.Plan.Limits.NativeInstructionBudget.EffectiveValue);
        LaunchOptionCapability live = dispak.Capabilities.Options.Single(o => o.Option == LaunchOption.LiveJobQueue);
        Assert.IsTrue(live.Available);
        Assert.IsTrue(dispak.Capabilities.Session.SupportsLiveQueue);
        Assert.IsFalse(LaunchTestSupport.Catalog.Get("dispak").LiveOs,
            "Legacy liveOs=false field must stay for compatibility tests.");
    }

    [TestMethod]
    public void LegacyAliasesResolveToCanonicalProfilesWithoutConflatingBuffered()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;
        LaunchResolution hostedAlias = planner.Resolve(new LaunchRequest { PresetId = "hosted-dubna" });
        LaunchTestSupport.AssertNoErrors(hostedAlias);
        Assert.AreEqual("hosted", hostedAlias.Plan!.PresetId);

        LaunchResolution dispakAlias = planner.Resolve(new LaunchRequest { PresetId = "os-dispak" });
        LaunchTestSupport.AssertNoErrors(dispakAlias);
        Assert.AreEqual("dispak", dispakAlias.Plan!.PresetId);
        Assert.AreEqual(LaunchScenario.OsDispak, dispakAlias.Plan.Scenario);

        LaunchResolution bufferedAlias = planner.Resolve(new LaunchRequest { PresetId = "dubna-buffered" });
        LaunchTestSupport.AssertNoErrors(bufferedAlias);
        Assert.AreEqual("buffered", bufferedAlias.Plan!.PresetId);
        Assert.IsTrue(bufferedAlias.Plan.Machine.BufferedMemory);

        LaunchResolution plain = planner.Resolve(new LaunchRequest { PresetId = "dubna" });
        LaunchTestSupport.AssertNoErrors(plain);
        Assert.IsFalse(plain.Plan!.Machine.BufferedMemory);
        Assert.AreEqual(MachineConfigurationId.HostedDubnaFunctional, plain.Plan.Machine.Id);
        Assert.AreEqual(MachineConfigurationId.DubnaBufferedFunctional, bufferedAlias.Plan.Machine.Id);
        Assert.AreNotEqual(plain.Plan.Machine.Id, bufferedAlias.Plan.Machine.Id);
    }

    [TestMethod]
    public void UnknownPresetAndUnknownVersionAreStructuredErrors()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;
        LaunchResolution unknown = planner.Resolve(new LaunchRequest { PresetId = "does-not-exist" });
        LaunchTestSupport.AssertError(unknown, LaunchIssueCode.UnknownPreset);
        Assert.IsNotNull(unknown.Capabilities);

        LaunchResolution version = planner.Resolve(new LaunchRequest
        {
            PresetId = "os-dubna",
            PresetVersion = 0,
        });
        LaunchTestSupport.AssertError(version, LaunchIssueCode.UnsupportedPresetVersion);

        LaunchResolution mismatch = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            PresetId = "os-dubna",
        });
        LaunchTestSupport.AssertError(mismatch, LaunchIssueCode.PresetScenarioMismatch);
    }

    [TestMethod]
    public void LegacyNativeAndSupervisorHardwareKeepHostedToolchainHeuristicWithVisibleResolution()
    {
        LaunchContext toolchain = LaunchTestSupport.ProgramContext(requiresToolchain: true);
        var resources = new[] { LaunchTestSupport.Program() };
        foreach (string profileId in new[] { "native", "supervisor-hardware" })
        {
            LaunchResolution resolution = LaunchTestSupport.ResolveProfile(profileId, toolchain, resources: resources);
            LaunchTestSupport.AssertNoErrors(resolution);
            Assert.AreEqual(LaunchEnvironment.Hybrid, resolution.Plan!.Environment, profileId);
            Assert.AreEqual(LaunchExecutionPath.HostedHardwareSupervisor, resolution.Plan.Path, profileId);
            Assert.AreEqual(MachineConfigurationId.SupervisorHardwareHosted, resolution.Plan.Machine.Id, profileId);
            Assert.IsTrue(resolution.Plan.Machine.HostedSupervisorServices, profileId);
            Assert.AreEqual(MachineExecutionModel.Hardware, resolution.Plan.Machine.ExecutionModel, profileId);
            Assert.AreEqual(LaunchMemoryConfiguration.Extended512K, resolution.Plan.Machine.Memory, profileId);
            LaunchIssue? warning = resolution.Issues.FirstOrDefault(issue =>
                issue.Code == LaunchIssueCode.LegacyHostedToolchainFallback);
            Assert.IsNotNull(warning, profileId);
            Assert.AreEqual(LaunchIssueSeverity.Warning, warning.Severity);
            Assert.AreEqual("SupervisorHardwareHosted", warning.Parameters!["configuration"]);
            Assert.AreEqual("Hybrid", warning.Parameters["environment"]);
            Assert.AreEqual("requiresHostedSupervisorToolchain", warning.Parameters["reason"]);
            Assert.IsTrue(warning.Parameters.ContainsKey("recommended"));
        }

        LaunchResolution plain = LaunchTestSupport.ResolveProfile("native", LaunchTestSupport.ProgramContext(false),
            resources: resources);
        LaunchTestSupport.AssertNoErrors(plain);
        Assert.AreEqual(MachineConfigurationId.SupervisorHardwareClassical, plain.Plan!.Machine.Id);
        Assert.IsFalse(plain.Issues.Any(issue => issue.Code == LaunchIssueCode.LegacyHostedToolchainFallback));
    }

    [TestMethod]
    public void StrictOsScenariosNeverSelectHostedFallbackEvenForToolchainDub()
    {
        LaunchContext toolchain = LaunchTestSupport.ProgramContext(requiresToolchain: true);
        var resources = new[] { LaunchTestSupport.Program() };
        foreach ((LaunchScenario scenario, MachineConfigurationId expectedConfig, LaunchExecutionPath expectedPath) in new[]
                 {
                     (LaunchScenario.OsDubna, MachineConfigurationId.NativeOsDubnaFunctional,
                         LaunchExecutionPath.NativeOsBoot),
                     (LaunchScenario.OsDispak, MachineConfigurationId.NativeOsDispakFunctional,
                         LaunchExecutionPath.NativeOsBoot),
                 })
        {
            LaunchResolution resolution = LaunchTestSupport.Planner.Resolve(new LaunchRequest
            {
                Scenario = scenario,
                Resources = resources,
            }, toolchain);
            LaunchTestSupport.AssertNoErrors(resolution);
            Assert.AreEqual(LaunchEnvironment.NativeOsSession, resolution.Plan!.Environment);
            Assert.AreEqual(expectedPath, resolution.Plan.Path);
            Assert.AreEqual(expectedConfig, resolution.Plan.Machine.Id);
            Assert.IsFalse(resolution.Plan.Machine.HostedSupervisorServices);
            Assert.AreNotEqual(LaunchEnvironment.Hybrid, resolution.Plan.Environment);
            Assert.IsFalse(resolution.Issues.Any(issue => issue.Code == LaunchIssueCode.LegacyHostedToolchainFallback));
        }

        // Legacy OS profile for the same toolchain .dub must also stay native and report ignored heuristic.
        LaunchResolution legacy = LaunchTestSupport.ResolveProfile("os-dubna", toolchain, resources: resources);
        LaunchTestSupport.AssertNoErrors(legacy);
        Assert.AreEqual(LaunchEnvironment.NativeOsSession, legacy.Plan!.Environment);
        Assert.AreEqual(MachineConfigurationId.NativeOsDubnaFunctional, legacy.Plan.Machine.Id);
        Assert.IsFalse(legacy.Plan.Machine.HostedSupervisorServices);
        Assert.IsTrue(legacy.Issues.Any(issue =>
            issue.Code == LaunchIssueCode.LegacyHostedToolchainHeuristicIgnored));
        Assert.IsFalse(legacy.Issues.Any(issue => issue.Code == LaunchIssueCode.LegacyHostedToolchainFallback));

        // New explicit Standalone scenario does not apply the legacy fallback either.
        LaunchResolution standalone = LaunchTestSupport.Planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.StandaloneMachine,
            PresetId = "native",
            Resources = resources,
        }, toolchain);
        LaunchTestSupport.AssertNoErrors(standalone);
        Assert.AreEqual(MachineConfigurationId.SupervisorHardwareClassical, standalone.Plan!.Machine.Id);
        Assert.AreEqual(LaunchEnvironment.StandaloneMachine, standalone.Plan.Environment);
    }
}
