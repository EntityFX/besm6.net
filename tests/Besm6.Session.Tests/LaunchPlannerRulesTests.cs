using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Session.Launch;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class LaunchPlannerRulesTests
{
    [TestMethod]
    public void AbsenceIsDistinctFromFalseAndZero()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;

        LaunchResolution defaults = planner.Resolve(new LaunchRequest { Scenario = LaunchScenario.HostedDubna });
        LaunchTestSupport.AssertNoErrors(defaults);
        Assert.IsFalse(defaults.Plan!.KeepOsReady);
        Assert.AreEqual(LaunchValueOrigin.ScenarioDefault, defaults.Plan.Provenance["keepOsReady"].Origin);
        Assert.IsNull(defaults.Plan.Limits.HostedInstructionLimit.RequestedValue);
        Assert.AreEqual(20_000_000, defaults.Plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.IsTrue(defaults.Plan.Limits.HostedInstructionLimit.UsesDefault);
        Assert.AreEqual(LaunchValueOrigin.ScenarioDefault, defaults.Plan.Provenance["limits.hostedInstructionLimit"].Origin);

        LaunchResolution explicitZero = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { HostedInstructionLimit = 0, Jit = false },
        });
        LaunchTestSupport.AssertNoErrors(explicitZero);
        Assert.AreEqual(0, explicitZero.Plan!.Limits.HostedInstructionLimit.RequestedValue);
        Assert.AreEqual(0, explicitZero.Plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.IsTrue(explicitZero.Plan.Limits.HostedInstructionLimit.IsUnlimited);
        Assert.IsFalse(explicitZero.Plan.Limits.HostedInstructionLimit.UsesDefault);
        Assert.AreEqual(LaunchValueOrigin.CallOverride, explicitZero.Plan.Provenance["limits.hostedInstructionLimit"].Origin);
        Assert.AreEqual(LaunchValueOrigin.CallOverride, explicitZero.Plan.Provenance["jit"].Origin);

        LaunchResolution nativeAbsent = planner.Resolve(new LaunchRequest { Scenario = LaunchScenario.OsDubna });
        LaunchTestSupport.AssertNoErrors(nativeAbsent);
        Assert.IsNull(nativeAbsent.Plan!.Limits.NativeInstructionBudget.RequestedValue);
        Assert.AreEqual(2_000_000_000, nativeAbsent.Plan.Limits.NativeInstructionBudget.EffectiveValue);
        Assert.IsTrue(nativeAbsent.Plan.Limits.NativeInstructionBudget.UsesDefault);

        LaunchResolution nativeZero = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Overrides = new LaunchOverrides { NativeInstructionBudget = 0 },
        });
        LaunchTestSupport.AssertNoErrors(nativeZero);
        Assert.AreEqual(0, nativeZero.Plan!.Limits.NativeInstructionBudget.RequestedValue);
        Assert.AreEqual(2_000_000_000, nativeZero.Plan.Limits.NativeInstructionBudget.EffectiveValue);
        Assert.IsTrue(nativeZero.Plan.Limits.NativeInstructionBudget.UsesDefault);
        Assert.IsFalse(nativeZero.Plan.Limits.NativeInstructionBudget.IsUnlimited);
        Assert.AreEqual(LaunchValueOrigin.CallOverride,
            nativeZero.Plan.Provenance["limits.nativeInstructionBudget"].Origin);
    }

    [TestMethod]
    public void LimitScopesAndBoundsAreEnforced()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;
        LaunchResolution hosted = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { HostedInstructionLimit = 42 },
        });
        LaunchTestSupport.AssertNoErrors(hosted);
        Assert.AreEqual(42, hosted.Plan!.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.AreEqual(LaunchLimitScope.HostedRun, hosted.Plan.Limits.HostedInstructionLimit.Scope);
        Assert.AreEqual(LaunchLimitKind.HostedInstructionLimit, hosted.Plan.Limits.HostedInstructionLimit.Kind);
        Assert.IsTrue(hosted.Plan.Limits.HostedInstructionLimit.AppliesToPlan);

        LaunchResolution negative = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { HostedInstructionLimit = -1 },
        });
        LaunchTestSupport.AssertError(negative, LaunchIssueCode.InvalidLimit);

        LaunchResolution tooLarge = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { HostedInstructionLimit = 1_000_000_001 },
        });
        LaunchTestSupport.AssertError(tooLarge, LaunchIssueCode.InvalidLimit);

        LaunchResolution nativeMax = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Overrides = new LaunchOverrides { NativeInstructionBudget = 100_000_000_001 },
        });
        LaunchTestSupport.AssertError(nativeMax, LaunchIssueCode.InvalidLimit);

        LaunchResolution nativeNegative = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Overrides = new LaunchOverrides { NativeInstructionBudget = -5 },
        });
        LaunchTestSupport.AssertError(nativeNegative, LaunchIssueCode.InvalidLimit);

        LaunchResolution wallNegative = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { WallClockTimeoutMs = -1 },
        });
        LaunchTestSupport.AssertError(wallNegative, LaunchIssueCode.InvalidLimit);

        LaunchResolution wallTooLarge = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { WallClockTimeoutMs = 3_600_001 },
        });
        LaunchTestSupport.AssertError(wallTooLarge, LaunchIssueCode.InvalidLimit);

        LaunchResolution wallOnOs = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Overrides = new LaunchOverrides { WallClockTimeoutMs = 1000 },
        });
        LaunchTestSupport.AssertError(wallOnOs, LaunchIssueCode.UnsupportedLimitForPath);

        LaunchResolution jobAbsent = planner.Resolve(new LaunchRequest { Scenario = LaunchScenario.OsDubna });
        LaunchTestSupport.AssertNoErrors(jobAbsent);
        Assert.IsNull(jobAbsent.Plan!.Limits.JobInstructionLimit.RequestedValue);
        Assert.IsTrue(jobAbsent.Plan.Limits.JobInstructionLimit.IsUnlimited);
        Assert.IsTrue(jobAbsent.Plan.Limits.JobInstructionLimit.UsesDefault);
        Assert.AreEqual(LaunchLimitScope.Job, jobAbsent.Plan.Limits.JobInstructionLimit.Scope);
        Assert.AreEqual(2_000_000_000, jobAbsent.Plan.Limits.NativeInstructionBudget.EffectiveValue);

        LaunchResolution jobZero = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Overrides = new LaunchOverrides { JobInstructionLimit = 0 },
        });
        LaunchTestSupport.AssertNoErrors(jobZero);
        Assert.IsFalse(jobZero.Plan!.Limits.JobInstructionLimit.UsesDefault);
        Assert.IsTrue(jobZero.Plan.Limits.JobInstructionLimit.IsUnlimited);

        LaunchResolution jobPositive = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Overrides = new LaunchOverrides { JobInstructionLimit = 1000, NativeInstructionBudget = 5_000_000 },
        });
        LaunchTestSupport.AssertNoErrors(jobPositive);
        Assert.AreEqual(1000, jobPositive.Plan!.Limits.JobInstructionLimit.EffectiveValue);
        Assert.AreEqual(LaunchLimitScope.Job, jobPositive.Plan.Limits.JobInstructionLimit.Scope);
        Assert.AreEqual(5_000_000, jobPositive.Plan.Limits.NativeInstructionBudget.EffectiveValue);
        Assert.AreEqual(LaunchLimitScope.NativeOsSession, jobPositive.Plan.Limits.NativeInstructionBudget.Scope);
        Assert.IsTrue(jobPositive.Plan.Limits.NativeInstructionBudget.AppliesToPlan);

        LaunchResolution operatorLimits = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Overrides = new LaunchOverrides
            {
                OperatorResponseTimeoutInstructions = 0,
                OperatorPlannerTimeoutInstructions = 10_000_000,
            },
        });
        LaunchTestSupport.AssertError(operatorLimits, LaunchIssueCode.InvalidLimit);
        LaunchResolution operatorDefault = planner.Resolve(new LaunchRequest { Scenario = LaunchScenario.OsDubna });
        Assert.IsTrue(operatorDefault.Plan!.Limits.OperatorResponseTimeoutInstructions.AppliesToPlan);
        Assert.AreEqual(5_000_000,
            operatorDefault.Plan.Limits.OperatorResponseTimeoutInstructions.EffectiveValue);
        Assert.AreEqual(LaunchLimitScope.OperatorPhase,
            operatorDefault.Plan.Limits.OperatorResponseTimeoutInstructions.Scope);
        Assert.AreEqual(500_000_000,
            operatorDefault.Plan.Limits.OperatorPlannerTimeoutInstructions.EffectiveValue);
        Assert.AreEqual(300_000_000,
            operatorDefault.Plan.Limits.OperatorCardJobTimeoutInstructions.EffectiveValue);
    }

    [TestMethod]
    public void RelatedMachineConfigurationsResolveWholeOrFailStructured()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;

        LaunchResolution buffered = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { BufferedMemory = true },
        });
        LaunchTestSupport.AssertNoErrors(buffered);
        Assert.AreEqual(MachineConfigurationId.DubnaBufferedFunctional, buffered.Plan!.Machine.Id);
        Assert.IsTrue(buffered.Plan.Machine.BufferedMemory);
        Assert.AreEqual(LaunchValueOrigin.CallOverride, buffered.Plan.Provenance["machineConfiguration"].Origin);

        LaunchResolution conflict = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { BufferedMemory = true, HostedSupervisorServices = true },
        });
        LaunchTestSupport.AssertError(conflict, LaunchIssueCode.IncompatibleConfiguration);
        Assert.AreEqual("buffered-memory-with-hosted-supervisor",
            conflict.Issues.First(issue => issue.Code == LaunchIssueCode.IncompatibleConfiguration).Parameters!["reason"]);

        LaunchResolution partialMemory = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { MemoryConfiguration = LaunchMemoryConfiguration.Extended512K },
        });
        LaunchTestSupport.AssertError(partialMemory, LaunchIssueCode.IncompatibleConfiguration);

        LaunchResolution explicitWhole = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides
            {
                MachineConfiguration = MachineConfigurationId.DubnaBufferedFunctional,
                BufferedMemory = true,
                MemoryConfiguration = LaunchMemoryConfiguration.Classical32K,
            },
        });
        LaunchTestSupport.AssertNoErrors(explicitWhole);
        Assert.AreEqual(MachineConfigurationId.DubnaBufferedFunctional, explicitWhole.Plan!.Machine.Id);

        LaunchResolution mismatchedWhole = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides
            {
                MachineConfiguration = MachineConfigurationId.SupervisorFunctionalHosted,
                BufferedMemory = true,
            },
        });
        LaunchTestSupport.AssertError(mismatchedWhole, LaunchIssueCode.IncompatibleConfiguration);

        LaunchResolution supervisorHardwareFunctional = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            PresetId = "supervisor-functional",
            Overrides = new LaunchOverrides { ExecutionModel = MachineExecutionModel.Hardware },
        });
        LaunchTestSupport.AssertError(supervisorHardwareFunctional, LaunchIssueCode.IncompatibleConfiguration);

        LaunchResolution wrongScenarioConfig = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { MachineConfiguration = MachineConfigurationId.NativeOsDispakFunctional },
        });
        LaunchTestSupport.AssertError(wrongScenarioConfig,
            LaunchIssueCode.UnsupportedMachineConfigurationForScenario);

        LaunchResolution osWrongMemory = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            MachineFile = LaunchTestSupport.OsMachineFile(LaunchOsFamily.Dubna, memory: LaunchMemoryConfiguration.Extended512K),
        });
        LaunchTestSupport.AssertError(osWrongMemory, LaunchIssueCode.MemoryConfigurationNotSupportedForOs);

        LaunchResolution dispakWrongMemory = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDispak,
            MachineFile = new MachineFileParameters(
                ExecutionModel: MachineExecutionModel.Functional,
                MemoryConfiguration: LaunchMemoryConfiguration.Dubna128K,
                NativeOsFamily: LaunchOsFamily.Dispak,
                HasBootImage: true, HasReadyMarker: true),
        });
        LaunchTestSupport.AssertError(dispakWrongMemory, LaunchIssueCode.MemoryConfigurationNotSupportedForOs);

        LaunchResolution osWrongFamily = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            MachineFile = LaunchTestSupport.OsMachineFile(LaunchOsFamily.Dispak),
        });
        LaunchTestSupport.AssertError(osWrongFamily, LaunchIssueCode.OsFamilyMismatch);

        LaunchResolution standaloneOs = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.StandaloneMachine,
            MachineFile = new MachineFileParameters(NativeOsFamily: LaunchOsFamily.Dubna),
        });
        LaunchTestSupport.AssertError(standaloneOs, LaunchIssueCode.OsFamilyMismatch);

        LaunchResolution hostedWithMachineFile = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            MachineFile = new MachineFileParameters(Speed: ExecutionSpeed.Max),
        });
        LaunchTestSupport.AssertError(hostedWithMachineFile, LaunchIssueCode.UnsupportedMachineFileForScenario);
    }

    [TestMethod]
    public void HardwareStandaloneRequiresExplicitTiming()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;
        LaunchResolution noTiming = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.StandaloneMachine,
            MachineFile = new MachineFileParameters(ExecutionModel: MachineExecutionModel.Hardware,
                HasTiming: false),
        });
        LaunchTestSupport.AssertError(noTiming, LaunchIssueCode.HardwareRequiresTiming);

        LaunchResolution timing = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.StandaloneMachine,
            MachineFile = new MachineFileParameters(ExecutionModel: MachineExecutionModel.Hardware,
                HasTiming: true, Speed: ExecutionSpeed.Original, InstructionLimit: 12345,
                MemoryConfiguration: LaunchMemoryConfiguration.Extended512K),
        });
        LaunchTestSupport.AssertNoErrors(timing);
        Assert.AreEqual(MachineConfigurationId.StandaloneMachineFile, timing.Plan!.Machine.Id);
        Assert.AreEqual(MachineExecutionModel.Hardware, timing.Plan.Machine.ExecutionModel);
        Assert.AreEqual(LaunchTimingKind.MachineJsonExplicit, timing.Plan.Machine.Timing.Kind);
        Assert.AreEqual(ExecutionSpeed.Original, timing.Plan.Tempo);
        Assert.AreEqual(12345, timing.Plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.AreEqual(LaunchMemoryConfiguration.Extended512K, timing.Plan.Machine.Memory);
        Assert.AreEqual(LaunchExecutionPath.StandaloneMachineJson, timing.Plan.Path);
        Assert.AreEqual(LaunchEnvironment.StandaloneMachine, timing.Plan.Environment);
    }

    [TestMethod]
    public void JitDebugAndPlatformRestrictionsAreStructuredAndNeverSwitchedSilently()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;

        LaunchResolution jitDebug = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { Jit = true, WorkMode = LaunchWorkMode.Debug },
        });
        LaunchTestSupport.AssertError(jitDebug, LaunchIssueCode.JitRequiresFullMode);

        LaunchResolution osDebug = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Overrides = new LaunchOverrides { WorkMode = LaunchWorkMode.Debug },
        });
        LaunchTestSupport.AssertError(osDebug, LaunchIssueCode.DebugUnsupportedForNativeOs);
        Assert.IsFalse(osDebug.Issues.Any(issue => issue.Field == "workMode" &&
            issue.Severity == LaunchIssueSeverity.Error && issue.Code == LaunchIssueCode.DebugUnavailableOnHost));

        var android = new LaunchContext
        {
            Host = new HostCapabilities(Platform: HostPlatform.Android, JitAvailable: false,
                DebugAvailable: true, HardwareDebugAvailable: false),
        };
        LaunchResolution jitAndroid = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { Jit = true },
        }, android);
        LaunchTestSupport.AssertError(jitAndroid, LaunchIssueCode.JitUnavailableOnHost);

        LaunchResolution noJitAndroid = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { Jit = false },
        }, android);
        LaunchTestSupport.AssertNoErrors(noJitAndroid);
        LaunchOptionCapability jitCapability = noJitAndroid.Capabilities.Options
            .Single(option => option.Option == LaunchOption.Jit);
        Assert.IsFalse(jitCapability.Available);
        Assert.AreEqual(LaunchIssueCode.JitUnavailableOnHost, jitCapability.ReasonCode);

        LaunchResolution hardwareDebugAndroid = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.StandaloneMachine,
            MachineFile = new MachineFileParameters(ExecutionModel: MachineExecutionModel.Hardware,
                HasTiming: true),
            Overrides = new LaunchOverrides { WorkMode = LaunchWorkMode.Debug },
        }, android);
        LaunchTestSupport.AssertError(hardwareDebugAndroid, LaunchIssueCode.HardwareDebugUnavailableOnHost);

        LaunchResolution functionalDebugAndroid = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { WorkMode = LaunchWorkMode.Debug },
        }, android);
        LaunchTestSupport.AssertNoErrors(functionalDebugAndroid);
        Assert.AreEqual(LaunchWorkMode.Debug, functionalDebugAndroid.Plan!.WorkMode);
        Assert.IsTrue(functionalDebugAndroid.Capabilities.Options
            .Single(option => option.Option == LaunchOption.DebugMode).Available);
    }

    [TestMethod]
    public void OsCapabilitiesAndKeepOsReadyPolicy()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;
        LaunchResolution hostedKeep = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            KeepOsReady = true,
        });
        LaunchTestSupport.AssertError(hostedKeep, LaunchIssueCode.KeepOsReadyRequiresOsScenario);

        foreach (LaunchScenario scenario in new[] { LaunchScenario.OsDubna, LaunchScenario.OsDispak })
        {
            LaunchResolution os = planner.Resolve(new LaunchRequest { Scenario = scenario });
            LaunchTestSupport.AssertNoErrors(os);
            Assert.IsFalse(os.Plan!.KeepOsReady);
            LaunchResolution kept = planner.Resolve(new LaunchRequest
            {
                Scenario = scenario,
                KeepOsReady = true,
                Overrides = new LaunchOverrides { NativeInstructionBudget = 2_000_000 },
            });
            LaunchTestSupport.AssertNoErrors(kept);
            Assert.IsTrue(kept.Plan!.KeepOsReady);
            Assert.AreEqual(LaunchValueOrigin.CallOverride, kept.Plan.Provenance["keepOsReady"].Origin);
            Assert.IsTrue(kept.Capabilities.Session.SupportsLiveQueue);
            Assert.IsTrue(kept.Capabilities.Session.CanAcceptJobsBeforeBoot);
            Assert.IsTrue(kept.Capabilities.Session.CanReuseAfterQueue);
            foreach (LaunchOption option in new[]
                     {
                         LaunchOption.KeepOsReady,
                         LaunchOption.LiveJobQueue,
                         LaunchOption.PreloadJobsBeforeOsBoot,
                         LaunchOption.AddJobsWhileOsBooting,
                         LaunchOption.AddJobsWhileOsBusy,
                         LaunchOption.ReuseOsAfterQueue,
                         LaunchOption.NativeInstructionBudget,
                     })
            {
                Assert.IsTrue(kept.Capabilities.Options.Single(capability => capability.Option == option).Available,
                    option.ToString());
            }
            Assert.IsFalse(kept.Capabilities.Options
                .Single(capability => capability.Option == LaunchOption.WallClockTimeout).Available);
        }

        var noLive = new LaunchContext
        {
            Host = new HostCapabilities(Platform: HostPlatform.Android, LiveOsQueueAvailable: false),
        };
        LaunchResolution blocked = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Action = LaunchAction.LoadOsAndRunQueue,
        }, noLive);
        LaunchTestSupport.AssertError(blocked, LaunchIssueCode.LiveOsQueueUnavailableOnHost);
    }

    [TestMethod]
    public void ActionsAndDispakBootConfigurationAreValidated()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;
        LaunchTestSupport.AssertError(planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Action = LaunchAction.RunProgram,
        }), LaunchIssueCode.InvalidActionForScenario);
        LaunchTestSupport.AssertError(planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Action = LaunchAction.LoadOs,
        }), LaunchIssueCode.InvalidActionForScenario);

        LaunchContext jobContext = LaunchTestSupport.JobContext();
        var jobs = new[] { LaunchTestSupport.Job() };
        LaunchResolution queue = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Resources = jobs,
        }, jobContext);
        LaunchTestSupport.AssertNoErrors(queue);
        Assert.AreEqual(LaunchAction.LoadOsAndRunQueue, queue.Plan!.Action);

        LaunchResolution loadOnly = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Action = LaunchAction.LoadOs,
            Resources = jobs,
        }, jobContext);
        LaunchTestSupport.AssertNoErrors(loadOnly);
        Assert.IsTrue(loadOnly.Issues.Any(issue => issue.Code == LaunchIssueCode.QueuedJobsNotExecuted &&
            issue.Severity == LaunchIssueSeverity.Warning));

        LaunchResolution missingBoot = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDispak,
            MachineFile = new MachineFileParameters(
                ExecutionModel: MachineExecutionModel.Functional,
                MemoryConfiguration: LaunchMemoryConfiguration.Extended512K,
                NativeOsFamily: LaunchOsFamily.Dispak,
                HasBootImage: false, HasReadyMarker: true),
        });
        LaunchTestSupport.AssertError(missingBoot, LaunchIssueCode.DispakBootConfigurationMissing);

        LaunchResolution dispakOk = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDispak,
            MachineFile = LaunchTestSupport.OsMachineFile(LaunchOsFamily.Dispak,
                model: MachineExecutionModel.Hardware),
        });
        LaunchTestSupport.AssertNoErrors(dispakOk);
        Assert.AreEqual(MachineConfigurationId.NativeOsDispakHardware, dispakOk.Plan!.Machine.Id);
        Assert.AreEqual(LaunchTimingKind.NativeOsHardwarePreset, dispakOk.Plan.Machine.Timing.Kind);
        Assert.AreEqual(HardwareClockBasis.Book110, dispakOk.Plan.Machine.Timing.HardwareClockProfile);
        Assert.AreEqual(NativeOsDeviceTimingPreset.Transcript, dispakOk.Plan.Machine.Timing.DeviceTimingProfile);
    }

    [TestMethod]
    public void PriorityOrderAndNullDoNotOverwriteEarlierLayers()
    {
        var saved = new LaunchProfileDocument
        {
            Id = "standalone-profile",
            Scenario = LaunchScenario.StandaloneMachine,
            Overrides = new LaunchOverrides
            {
                Tempo = ExecutionSpeed.Original,
                HostedInstructionLimit = 7_000_000,
                DecodeMemory = false,
                Jit = true,
            },
        };
        var planner = new LaunchPlanner(LaunchTestSupport.Catalog, [saved]);
        var machineFile = new MachineFileParameters(
            ExecutionModel: MachineExecutionModel.Functional,
            Speed: ExecutionSpeed.Virtual,
            MemoryConfiguration: LaunchMemoryConfiguration.Extended512K,
            InstructionLimit: 5_000_000,
            HasTiming: true);
        LaunchResolution resolution = planner.Resolve(new LaunchRequest
        {
            PresetId = "standalone-profile",
            PresetVersion = 1,
            MachineFile = machineFile,
            Overrides = new LaunchOverrides { Tempo = ExecutionSpeed.Max },
        });
        LaunchTestSupport.AssertNoErrors(resolution);
        ResolvedLaunchPlan plan = resolution.Plan!;
        Assert.AreEqual(ExecutionSpeed.Max, plan.Tempo);
        Assert.AreEqual(LaunchValueOrigin.CallOverride, plan.Provenance["tempo"].Origin);
        Assert.AreEqual(7_000_000, plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.AreEqual(LaunchValueOrigin.ProfileOverride, plan.Provenance["limits.hostedInstructionLimit"].Origin);
        Assert.AreEqual("standalone-profile", plan.Provenance["limits.hostedInstructionLimit"].SourceId);
        Assert.AreEqual(LaunchMemoryConfiguration.Extended512K, plan.Machine.Memory);
        Assert.AreEqual(LaunchValueOrigin.MachineFile, plan.Provenance["memory"].Origin);
        Assert.IsFalse(plan.Presentation.DecodeMemory);
        Assert.AreEqual(LaunchValueOrigin.ProfileOverride, plan.Provenance["decodeMemory"].Origin);
        Assert.IsTrue(plan.JitEnabled, "Null call override must not overwrite saved profile JIT value.");
        Assert.AreEqual(LaunchScenario.StandaloneMachine, plan.Scenario);
        Assert.AreEqual("standalone-profile", plan.PresetId);
        Assert.AreEqual(1, plan.PresetVersion);

        LaunchResolution explicitFalse = planner.Resolve(new LaunchRequest
        {
            PresetId = "standalone-profile",
            MachineFile = machineFile,
            Overrides = new LaunchOverrides { Jit = false },
        });
        LaunchTestSupport.AssertNoErrors(explicitFalse);
        Assert.IsFalse(explicitFalse.Plan!.JitEnabled);
        Assert.AreEqual(7_000_000, explicitFalse.Plan.Limits.HostedInstructionLimit.EffectiveValue);
        Assert.AreEqual(ExecutionSpeed.Original, explicitFalse.Plan.Tempo);

        LaunchResolution wrongVersion = planner.Resolve(new LaunchRequest
        {
            PresetId = "standalone-profile",
            PresetVersion = 2,
        });
        LaunchTestSupport.AssertError(wrongVersion, LaunchIssueCode.UnsupportedPresetVersion);
    }

    [TestMethod]
    public void ExplicitTimingAndDeviceOverridesFollowPathCapabilities()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;
        LaunchResolution nativeFunctionalClock = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Overrides = new LaunchOverrides { HardwareClockProfile = HardwareClockBasis.ToIi100 },
        });
        LaunchTestSupport.AssertError(nativeFunctionalClock, LaunchIssueCode.TimingOverrideUnsupportedForPath);

        LaunchResolution nativeHardware = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            MachineFile = LaunchTestSupport.OsMachineFile(LaunchOsFamily.Dubna,
                model: MachineExecutionModel.Hardware),
            Overrides = new LaunchOverrides
            {
                HardwareClockProfile = HardwareClockBasis.ToIi100,
                NativeOsDeviceProfile = NativeOsDeviceTimingPreset.Historical,
                Drum25 = true,
            },
        });
        LaunchTestSupport.AssertNoErrors(nativeHardware);
        Assert.AreEqual(HardwareClockBasis.ToIi100, nativeHardware.Plan!.Machine.Timing.HardwareClockProfile);
        Assert.AreEqual(NativeOsDeviceTimingPreset.Historical,
            nativeHardware.Plan.Machine.Timing.DeviceTimingProfile);
        Assert.IsTrue(nativeHardware.Plan.Machine.Devices.Drum25);

        LaunchResolution hostedDrum = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { Drum25 = true },
        });
        LaunchTestSupport.AssertError(hostedDrum, LaunchIssueCode.DeviceOverrideUnsupportedForPath);
    }

    [TestMethod]
    public void TempoVirtualIsPreservedSeparatelyFromAccuracyOrDate()
    {
        LaunchResolution virtualPlan = LaunchTestSupport.Planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Overrides = new LaunchOverrides { Tempo = ExecutionSpeed.Virtual, GuestClock = true },
        });
        LaunchTestSupport.AssertNoErrors(virtualPlan);
        Assert.AreEqual(ExecutionSpeed.Virtual, virtualPlan.Plan!.Tempo);
        Assert.IsTrue(virtualPlan.Plan.GuestClock);
        Assert.AreEqual(LaunchValueOrigin.CallOverride, virtualPlan.Plan.Provenance["tempo"].Origin);
    }
}
