using Besm6.Android.Services;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Android.Tests;

[TestClass]
public sealed class AndroidLaunchScenarioTests
{
    private static MachineProfileCatalog Catalog => MachineProfileCatalog.Load();

    [TestMethod]
    public void FirstLevelHasFourScenariosWithHostedDubnaDefault()
    {
        Assert.AreEqual(4, AndroidLaunchPresets.FirstLevel.Count);
        AndroidLaunchScenarioOption hosted = AndroidLaunchPresets.Default;
        Assert.AreEqual("hosted", hosted.PresetId);
        Assert.IsTrue(hosted.IsDefault);
        Assert.AreEqual(LaunchScenario.HostedDubna, hosted.Scenario);
        CollectionAssert.AreEqual(
            new[]
            {
                LaunchScenario.HostedDubna, LaunchScenario.OsDubna,
                LaunchScenario.OsDispak, LaunchScenario.StandaloneMachine,
            },
            AndroidLaunchPresets.FirstLevel.Select(option => option.Scenario).ToArray());
        Assert.AreEqual("hosted", AndroidLaunchPresets.FindOption(null).PresetId);
        Assert.AreEqual("hosted", AndroidLaunchPresets.FindOption("unknown").PresetId);
    }

    [TestMethod]
    public void AllFirstLevelAndExtendedPresetsResolveOnAndroidWithoutJit()
    {
        foreach (AndroidLaunchScenarioOption option in AndroidLaunchPresets.FirstLevel
                     .Concat(AndroidLaunchPresets.Extended))
        {
            LaunchResolution resolution = AndroidLaunchPresets.Resolve(Catalog, option.PresetId,
                keepOsReady: option.Scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak);
            Assert.IsTrue(resolution.Succeeded,
                $"{option.PresetId}: {string.Join(", ", resolution.Errors.Select(issue => issue.Code))}");
            Assert.IsFalse(resolution.Plan!.JitEnabled, option.PresetId);
            LaunchOptionCapability jit = resolution.Capabilities.Options
                .Single(capability => capability.Option == LaunchOption.Jit);
            Assert.IsFalse(jit.Available, option.PresetId);
            Assert.AreEqual(LaunchIssueCode.JitUnavailableOnHost, jit.ReasonCode, option.PresetId);
        }
    }

    [TestMethod]
    public void AndroidPlanExplainsHostedOsAndUnavailableOptions()
    {
        LaunchResolution hosted = AndroidLaunchPresets.Resolve(Catalog, "hosted");
        string hostedText = AndroidLaunchPresets.FormatPlan(hosted);
        StringAssert.Contains(hostedText, "hosted");
        StringAssert.Contains(hostedText, "JIT: недоступен на Android");
        StringAssert.Contains(hostedText, "аппаратной модели");

        LaunchResolution osDubna = AndroidLaunchPresets.Resolve(Catalog, "os-dubna", keepOsReady: true);
        string osText = AndroidLaunchPresets.FormatPlan(osDubna);
        StringAssert.Contains(osText, "настоящая гостевая ОС Дубна");
        StringAssert.Contains(osText, "оставить ОС загруженной");
        StringAssert.Contains(osText, "отладка — недоступна для настоящей ОС");

        LaunchResolution dispak = AndroidLaunchPresets.Resolve(Catalog, "dispak");
        String planText = AndroidLaunchPresets.FormatPlan(dispak);
        StringAssert.Contains(planText, "настоящая гостевая ОС Диспак");
    }

    [TestMethod]
    public void AndroidPlannerShowsOsQueueCapabilitiesForBothOsScenarios()
    {
        foreach (string preset in new[] { "os-dubna", "dispak" })
        {
            LaunchResolution resolution = AndroidLaunchPresets.Resolve(Catalog, preset, keepOsReady: true,
                instructionLimit: 5000);
            Assert.IsTrue(resolution.Succeeded, preset);
            LaunchSessionCapabilities session = resolution.Capabilities.Session;
            Assert.IsTrue(session.SupportsLiveQueue, preset);
            Assert.IsTrue(session.CanAcceptJobsBeforeBoot, preset);
            Assert.IsTrue(session.CanAcceptJobsWhileBooting, preset);
            Assert.IsTrue(session.CanAcceptJobsWhileBusy, preset);
            Assert.IsTrue(session.CanReuseAfterQueue, preset);
            Assert.AreEqual(5000, resolution.Plan!.Limits.NativeInstructionBudget.EffectiveValue, preset);
            Assert.IsTrue(resolution.Plan.KeepOsReady, preset);
        }
        Assert.IsTrue(AndroidLaunchPresets.IsOsPreset("os-dubna"));
        Assert.IsTrue(AndroidLaunchPresets.IsOsPreset("dispak"));
        Assert.IsFalse(AndroidLaunchPresets.IsOsPreset("hosted"));
        Assert.IsFalse(AndroidLaunchPresets.IsOsPreset(null));
    }

    [TestMethod]
    public void KeepOsReadyOnHostedScenarioIsExplainedAsUnavailableIssue()
    {
        LaunchResolution resolution = AndroidLaunchPresets.Resolve(Catalog, "hosted", keepOsReady: true);
        Assert.IsFalse(resolution.Succeeded);
        Assert.IsTrue(resolution.Errors.Any(issue =>
            issue.Code == LaunchIssueCode.KeepOsReadyRequiresOsScenario));
        string text = AndroidLaunchPresets.FormatPlan(resolution);
        StringAssert.Contains(text, "План запуска не сформирован");
        StringAssert.Contains(text, "требует сценария ОС");
    }
}
