using System.Text;
using Besm6.AspNetCore.Web.Hosting;
using Besm6.AspNetCore.Web.Launch;
using Besm6.AspNetCore.Web.Sessions;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;
using Besm6.Session.Protocol;

namespace Besm6.AspNetCore.Web.Tests;

[TestClass]
public sealed class WebLaunchExplainTests
{
    private static readonly byte[] Deck = Encoding.UTF8.GetBytes("*assem\natx 1234\nstop\n*end file\n");

    private static WebLaunchService CreateService() =>
        new(MachineProfileCatalog.Load(), new ExampleCatalog());

    private static WebLaunchOptionCapability Capability(WebLaunchExplanation explanation, string option) =>
        explanation.Capabilities.Single(value => value.Option == option);

    private sealed class NullWorker : IWorkerChannel
    {
        public Task SendAsync(WorkerCommand command) => Task.CompletedTask;
    }

    [TestMethod]
    public void ScenariosExposeDefaultHostedOsDubnaOsDispakAndStandaloneProfiles()
    {
        WebLaunchService service = CreateService();
        WebScenarioDescriptor[] scenarios = service.GetScenarios().ToArray();
        CollectionAssert.AreEqual(new[] { "hosted", "os-dubna", "os-dispak", "standalone" },
            scenarios.Select(scenario => scenario.Id).ToArray());
        Assert.AreEqual("hosted", scenarios[0].ProfileId);
        Assert.AreEqual("os-dubna", scenarios[1].ProfileId);
        Assert.AreEqual("dispak", scenarios[2].ProfileId);
        Assert.AreEqual("supervisor-hardware", scenarios[3].ProfileId);
    }

    [TestMethod]
    public void DefaultExplainUsesHostedDubnaWithCapabilitiesAndNoExecution()
    {
        WebLaunchExplanation explanation = CreateService().Explain(new WebLaunchRequest());

        Assert.IsTrue(explanation.Succeeded, explanation.Text);
        Assert.IsNotNull(explanation.Plan);
        Assert.AreEqual("HostedDubna", explanation.Plan!.Scenario);
        Assert.AreEqual("HostedSession", explanation.Plan.Environment);
        Assert.AreEqual("HostedRunSession", explanation.Plan.ExecutionPath);
        Assert.AreEqual("RunProgram", explanation.Plan.Action);
        Assert.IsFalse(explanation.Plan.KeepOsReady);
        Assert.AreEqual(100, explanation.Plan.MaxPendingJobs);
        Assert.AreEqual(10_000_000, explanation.Plan.MaxJobBytes);
        Assert.AreEqual(100_000_000, explanation.Plan.MaxStagedInputBytes);
        Assert.IsTrue(Capability(explanation, "Jit").Available);
        Assert.IsTrue(Capability(explanation, "DebugMode").Available);
        var keep = Capability(explanation, "KeepOsReady");
        Assert.IsFalse(keep.Available);
        Assert.AreEqual("OsScenarioRequired", keep.ReasonCode);
        Assert.IsFalse(explanation.Session.SupportsLiveQueue);
        StringAssert.Contains(explanation.Text, "Scenario: HostedDubna");
    }

    [TestMethod]
    [DataRow("os-dubna", "OsDubna", "Dubna", "Dubna128K")]
    [DataRow("os-dispak", "OsDispak", "Dispak", "Extended512K")]
    public void OsScenariosResolveNativePlanAndExplainUnavailableDebugMode(string profileId, string scenario,
        string osFamily, string memory)
    {
        WebLaunchService service = CreateService();
        WebLaunchExplanation explanation = service.Explain(new WebLaunchRequest
        {
            ProfileId = profileId,
            KeepOsReady = true,
        });

        Assert.IsTrue(explanation.Succeeded, explanation.Text);
        Assert.IsNotNull(explanation.Plan);
        Assert.AreEqual(scenario, explanation.Plan!.Scenario);
        Assert.AreEqual("NativeOsSession", explanation.Plan.Environment);
        Assert.AreEqual("NativeOsBoot", explanation.Plan.ExecutionPath);
        Assert.AreEqual(osFamily, explanation.Plan.OsFamily);
        Assert.AreEqual(memory, explanation.Plan.Memory);
        Assert.AreEqual("LoadOs", explanation.Plan.Action);
        Assert.IsTrue(explanation.Plan.KeepOsReady);
        var debug = Capability(explanation, "DebugMode");
        Assert.IsFalse(debug.Available);
        Assert.AreEqual("DebugUnsupportedForNativeOs", debug.ReasonCode);
        var keep = Capability(explanation, "KeepOsReady");
        Assert.IsTrue(keep.Available);
        Assert.IsTrue(Capability(explanation, "LiveJobQueue").Available);
        Assert.IsTrue(Capability(explanation, "PreloadJobsBeforeOsBoot").Available);
        Assert.IsTrue(Capability(explanation, "ReuseOsAfterQueue").Available);
        if (profileId == "os-dispak")
        {
            Assert.IsTrue(explanation.Plan.HasBootImage);
            Assert.IsTrue(explanation.Plan.HasReadyMarker);
            Assert.IsTrue(explanation.Plan.IncludesPaperTapeReader);
        }
        else
        {
            Assert.IsTrue(explanation.Plan.IncludesCardReader);
        }
    }

    [TestMethod]
    public void StandaloneScenarioResolvesHardwareSupervisorPlan()
    {
        WebLaunchExplanation explanation = CreateService().Explain(new WebLaunchRequest { Scenario = "standalone" });

        Assert.IsTrue(explanation.Succeeded, explanation.Text);
        Assert.IsNotNull(explanation.Plan);
        Assert.AreEqual("StandaloneMachine", explanation.Plan!.Scenario);
        Assert.AreEqual("Hardware", explanation.Plan.ExecutionModel);
        Assert.AreEqual("StandaloneMachine", explanation.Plan.Environment);
        Assert.IsTrue(Capability(explanation, "Jit").Available);
        Assert.IsFalse(Capability(explanation, "KeepOsReady").Available);
    }

    [TestMethod]
    public void ExplainRejectsDebugForNativeOsAndJitDebugWithoutHidingOptions()
    {
        WebLaunchService service = CreateService();
        WebLaunchExplanation nativeDebug = service.Explain(new WebLaunchRequest
        {
            ProfileId = "os-dubna",
            Mode = "debug",
        });
        Assert.IsFalse(nativeDebug.Succeeded);
        Assert.AreEqual("Error", nativeDebug.Errors.Single().Severity);
        Assert.AreEqual("DebugUnsupportedForNativeOs", nativeDebug.Errors.Single().Code);
        Assert.AreEqual("workMode", nativeDebug.Errors.Single().Field);
        Assert.IsNull(nativeDebug.Plan);

        WebLaunchExplanation jitDebug = service.Explain(new WebLaunchRequest
        {
            ProfileId = "hosted",
            Mode = "debug",
            Jit = true,
        });
        Assert.IsFalse(jitDebug.Succeeded);
        Assert.IsTrue(jitDebug.Errors.Any(issue => issue.Code == "JitRequiresFullMode" && issue.Field == "jit"));
        var jit = Capability(jitDebug, "Jit");
        Assert.IsFalse(jit.Available);
        Assert.AreEqual("JitRequiresFullMode", jit.ReasonCode);

        WebLaunchExplanation keepHosted = service.Explain(new WebLaunchRequest
        {
            ProfileId = "hosted",
            KeepOsReady = true,
        });
        Assert.IsFalse(keepHosted.Succeeded);
        Assert.IsTrue(keepHosted.Errors.Any(issue => issue.Code == "KeepOsReadyRequiresOsScenario"));
    }

    [TestMethod]
    public void LegacyProfilesResolveThroughAdapterWithExpectedScenarios()
    {
        WebLaunchService service = CreateService();
        var expected = new Dictionary<string, string>
        {
            ["hosted"] = "HostedDubna",
            ["dubna"] = "HostedDubna",
            ["buffered"] = "HostedDubna",
            ["supervisor-functional"] = "HostedDubna",
            ["supervisor-hardware"] = "StandaloneMachine",
            ["native"] = "StandaloneMachine",
            ["os-dubna"] = "OsDubna",
            ["os-dubna-card"] = "OsDubna",
            ["dispak"] = "OsDispak",
        };
        foreach ((string profileId, string scenario) in expected)
        {
            WebLaunchExplanation explanation = service.Explain(new WebLaunchRequest
            {
                ProfileId = profileId,
                Mode = "full",
                Speed = "original",
            });
            Assert.IsTrue(explanation.Succeeded, $"{profileId}: {explanation.Text}");
            Assert.AreEqual(scenario, explanation.Plan!.Scenario, profileId);
            Assert.AreEqual("Original", explanation.Plan.Tempo, profileId);
        }
    }

    [TestMethod]
    public void ExplainRejectsMismatchedNativeMachineExampleAndUnknownProfile()
    {
        WebLaunchService service = CreateService();
        WebLaunchExplanation mismatch = service.Explain(new WebLaunchRequest
        {
            ProfileId = "os-dubna",
            ExampleId = "machines/native-dispak.json",
        });
        Assert.IsFalse(mismatch.Succeeded);
        Assert.IsTrue(mismatch.Errors.Any(issue => issue.Code == "OsFamilyMismatch"));

        WebLaunchExplanation unknown = service.Explain(new WebLaunchRequest { ProfileId = "does-not-exist" });
        Assert.IsFalse(unknown.Succeeded);
        Assert.IsTrue(unknown.Errors.Any(issue => issue.Code == "UnknownPreset"));
    }

    [TestMethod]
    public async Task ExplainUsesSessionQuotasStagedConfigAndLiveCapabilities()
    {
        WebLaunchService service = CreateService();
        string directory = TestWorkspace.NewPath("explain-session");
        var session = new SessionState("web-session", directory, new NullWorker(),
            new HostQuotaPolicy(MaxPendingJobs: 2));
        try
        {
            WebQueueSubmission queued = await session.QueueJobsAsync(
            [
                new WebJobUpload("one.dub", Deck, "one"),
                new WebJobUpload("two.dub", Deck, "two"),
            ]);
            Assert.IsTrue(queued.Succeeded);

            WebLaunchExplanation plan = service.Explain(new WebLaunchRequest
            {
                ProfileId = "os-dubna",
                KeepOsReady = true,
            }, session);
            Assert.IsTrue(plan.Succeeded, plan.Text);
            Assert.AreEqual(2, plan.Plan!.MaxPendingJobs);
            Assert.AreEqual("LoadOsAndRunQueue", plan.Plan.Action);
            Assert.IsTrue(plan.Plan.ResourceIds.Contains("queue:job-1"));
            Assert.IsTrue(plan.Plan.ResourceIds.Contains("queue:job-2"));
            Assert.IsFalse(plan.Session.IsLive);

            WebLaunchExplanation overQuota = service.Explain(new WebLaunchRequest
            {
                ProfileId = "os-dubna",
                ExampleId = "decks/hello.dub",
            }, session);
            Assert.IsFalse(overQuota.Succeeded);
            Assert.IsTrue(overQuota.Errors.Any(issue => issue.Code == "PendingJobsQuotaExceeded"));
            Assert.IsTrue(overQuota.Errors.Any(issue => issue.Code == "PendingJobsQuotaExceeded" &&
                issue.Parameters?["limit"] == "2"));

            await session.StartAsync(new WorkerCommand("start"), isNativeOs: true, new WebActiveLaunch(
                "OsDubna", "os-dubna", "NativeOsSession", "NativeOsBoot", "Dubna", true, true, "Full", "Max",
                false, "NativeOsDubnaFunctional", "Functional", "Dubna128K", false, false));
            WebLaunchExplanation live = service.Explain(new WebLaunchRequest
            {
                ProfileId = "os-dubna",
                KeepOsReady = true,
            }, session);
            Assert.IsTrue(live.Session.IsLive);
            Assert.AreEqual(session.QueueRevision, live.Session.Revision);
        }
        finally
        {
            for (int attempt = 0; attempt < 10 && Directory.Exists(directory); attempt++)
            {
                try { Directory.Delete(directory, recursive: true); }
                catch (IOException) when (attempt < 9) { await Task.Delay(25); }
            }
        }
    }

    [TestMethod]
    public void LegacyStartCommandMapsToTrustedLaunchRequest()
    {
        WebLaunchService service = CreateService();
        var command = new WorkerCommand("start", Mode: "full", Speed: "original", InstructionLimit: 1234,
            WallClockLimitMs: 500, GuestClock: true, Statistics: true, DecodeMemory: false, Jit: false,
            KeepOsReady: true, MachineModel: "os-boot");
        WebLaunchRequest request = service.FromLegacyStartCommand(command, "os-dubna");
        Assert.AreEqual("os-dubna", request.ProfileId);
        Assert.AreEqual("original", request.Speed);
        Assert.AreEqual(1234, request.InstructionLimit);
        Assert.IsNull(request.WallClockLimitMs,
            "Legacy native-OS runs ignored the host wall-clock timeout.");
        Assert.IsTrue(request.GuestClock);
        Assert.IsTrue(request.Statistics);
        Assert.IsFalse(request.DecodeMemory);
        Assert.IsTrue(request.KeepOsReady);

        WebLaunchExplanation explanation = service.Explain(request);
        Assert.IsTrue(explanation.Succeeded, explanation.Text);
        Assert.AreEqual("OsDubna", explanation.Plan!.Scenario);
        Assert.AreEqual("NativeOsSession", explanation.Plan.Environment);
        Assert.AreEqual(1234, explanation.Plan.InstructionLimit);
        Assert.IsTrue(explanation.Plan.KeepOsReady);

        var hostedCommand = command with { MachineModel = "dubna", KeepOsReady = false };
        WebLaunchRequest hostedRequest = service.FromLegacyStartCommand(hostedCommand, "dubna");
        Assert.AreEqual(500, hostedRequest.WallClockLimitMs);
        WebLaunchExplanation hosted = service.Explain(hostedRequest);
        Assert.IsTrue(hosted.Succeeded, hosted.Text);
        Assert.AreEqual("HostedDubna", hosted.Plan!.Scenario);
        Assert.AreEqual(500, hosted.Plan.WallClockTimeoutMs);
    }

    [TestMethod]
    public async Task MediaUploadStagesThroughWorkspaceWithQuota()
    {
        var worker = new NullWorker();
        string directory = TestWorkspace.NewPath("web-media-staging");
        Directory.CreateDirectory(directory);
        try
        {
            var state = new SessionState(Guid.NewGuid().ToString("N"), directory, worker);
            byte[] image = new byte[12];
            string staged = await state.StageMediaAsync(image, "dense.bin", maxBytes: 12);
            Assert.IsTrue(staged.StartsWith("media-", StringComparison.Ordinal), staged);
            Assert.IsTrue(staged.EndsWith(".bin", StringComparison.Ordinal), staged);
            Assert.AreEqual(12, new FileInfo(Path.Combine(directory, staged)).Length);
        }
        finally
        {
            for (int attempt = 0; attempt < 10 && Directory.Exists(directory); attempt++)
            {
                try { Directory.Delete(directory, recursive: true); }
                catch (IOException) when (attempt < 9) { await Task.Delay(25); }
            }
        }
    }
}
