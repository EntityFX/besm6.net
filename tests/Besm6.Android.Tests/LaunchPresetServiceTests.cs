using Besm6.Android.Services;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Android.Tests;

[TestClass]
public sealed class LaunchPresetServiceTests
{
    private static MachineProfileCatalog Catalog => MachineProfileCatalog.Load();

    [TestMethod]
    public void AndroidAllowsOsDubnaAndDispakQueueWithKeepOsReady()
    {
        LaunchResolution dubna = LaunchPresetService.Resolve(Catalog, "os-dubna", keepOsReady: true);
        Assert.IsTrue(dubna.Succeeded, string.Join(", ", dubna.Errors.Select(issue => issue.Code)));
        Assert.AreEqual(LaunchScenario.OsDubna, dubna.Plan!.Scenario);
        Assert.AreEqual(LaunchEnvironment.NativeOsSession, dubna.Plan.Environment);
        Assert.IsTrue(dubna.Plan.KeepOsReady);
        Assert.IsTrue(dubna.Capabilities.Session.SupportsLiveQueue);

        LaunchResolution dispak = LaunchPresetService.Resolve(Catalog, "dispak", instructionLimit: 1234,
            keepOsReady: true);
        Assert.IsTrue(dispak.Succeeded, string.Join(", ", dispak.Errors.Select(issue => issue.Code)));
        Assert.AreEqual(LaunchScenario.OsDispak, dispak.Plan!.Scenario);
        Assert.AreEqual(LaunchEnvironment.NativeOsSession, dispak.Plan.Environment);
        Assert.AreEqual(1234, dispak.Plan.Limits.NativeInstructionBudget.EffectiveValue);
        Assert.IsTrue(dispak.Capabilities.Session.SupportsLiveQueue);
    }

    [TestMethod]
    public void AndroidPlanConvertsToRunSettingsAndRejectsUnknownPreset()
    {
        LaunchResolution hosted = LaunchPresetService.Resolve(Catalog, "dubna", instructionLimit: 500);
        RunSettings settings = LaunchPresetService.ToRunSettings(hosted);
        Assert.AreEqual(500, settings.InstructionLimit);
        Assert.IsTrue(settings.TryValidate(out string? error), error);

        LaunchResolution unknown = LaunchPresetService.Resolve(Catalog, "does-not-exist");
        Assert.IsFalse(unknown.Succeeded);
        Assert.IsNull(unknown.Plan);
        Assert.IsTrue(unknown.Errors.Any(issue => issue.Code == LaunchIssueCode.UnknownPreset));
        Assert.ThrowsExactly<ArgumentException>(() => LaunchPresetService.ToRunSettings(unknown));
    }
}
