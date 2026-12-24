using Besm6.Session.Launch;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class LaunchQuotaAndExplainTests
{
    [TestMethod]
    public void HostPolicyTightensButCannotRelaxDefaultQuotas()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;
        var tightHost = new HostCapabilities();
        var quotas = new HostQuotaPolicy(MaxPendingJobs: 2, MaxJobBytes: 100,
            MaxStagedInputBytesPerSession: 150);
        LaunchResolution pending = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Resources = LaunchTestSupport.JobReferences(3),
        }, new LaunchContext
        {
            Host = tightHost,
            Quotas = quotas,
            ResourceMetadata = new Dictionary<string, LaunchResourceMetadata>
            {
                ["job0"] = new("job0", LaunchResourceKind.Job, true, 10, LaunchResourceFormat.Dub),
                ["job1"] = new("job1", LaunchResourceKind.Job, true, 10, LaunchResourceFormat.Dub),
                ["job2"] = new("job2", LaunchResourceKind.Job, true, 10, LaunchResourceFormat.Dub),
            },
        });
        LaunchTestSupport.AssertError(pending, LaunchIssueCode.PendingJobsQuotaExceeded);

        LaunchResolution jobSize = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Resources = [LaunchTestSupport.Program()],
        }, new LaunchContext
        {
            Quotas = quotas,
            ResourceMetadata = new Dictionary<string, LaunchResourceMetadata>
            {
                ["program"] = new("program", LaunchResourceKind.Program, true, 101, LaunchResourceFormat.Dub),
            },
        });
        LaunchTestSupport.AssertError(jobSize, LaunchIssueCode.JobSizeQuotaExceeded);
        Assert.AreEqual("100", jobSize.Errors.First(issue => issue.Code == LaunchIssueCode.JobSizeQuotaExceeded)
            .Parameters!["limit"]);

        LaunchResolution staged = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Resources = [LaunchTestSupport.Job("job0"), LaunchTestSupport.Job("job1")],
        }, new LaunchContext
        {
            Quotas = quotas,
            ResourceMetadata = new Dictionary<string, LaunchResourceMetadata>
            {
                ["job0"] = new("job0", LaunchResourceKind.Job, true, 80, LaunchResourceFormat.Dub),
                ["job1"] = new("job1", LaunchResourceKind.Job, true, 80, LaunchResourceFormat.Dub),
            },
        });
        LaunchTestSupport.AssertError(staged, LaunchIssueCode.StagedInputQuotaExceeded);

        LaunchResolution loose = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Resources = [LaunchTestSupport.Job("job0")],
        }, new LaunchContext
        {
            Quotas = new HostQuotaPolicy(MaxPendingJobs: 1000, MaxJobBytes: 999_999_999,
                MaxStagedInputBytesPerSession: 9_999_999_999),
            ResourceMetadata = new Dictionary<string, LaunchResourceMetadata>
            {
                ["job0"] = new("job0", LaunchResourceKind.Job, true, 128, LaunchResourceFormat.Dub),
            },
        });
        LaunchTestSupport.AssertNoErrors(loose);
        Assert.AreEqual(LaunchQuotas.DefaultMaxPendingJobs, loose.Plan!.Quotas.MaxPendingJobs);
        Assert.AreEqual(LaunchQuotas.DefaultMaxJobBytes, loose.Plan.Quotas.MaxJobBytes);
        Assert.AreEqual(LaunchQuotas.DefaultMaxStagedInputBytesPerSession,
            loose.Plan.Quotas.MaxStagedInputBytesPerSession);
        Assert.AreEqual(LaunchValueOrigin.HostPolicy, loose.Plan.Provenance["quotas"].Origin);
        Assert.IsTrue(loose.Plan.Provenance["quotas"].ConstrainedByHostPolicy);

        LaunchResolution perInput = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Resources = [LaunchTestSupport.Job("job0")],
        }, new LaunchContext
        {
            ResourceMetadata = new Dictionary<string, LaunchResourceMetadata>
            {
                ["job0"] = new("job0", LaunchResourceKind.Job, true, 50, LaunchResourceFormat.Dub,
                    MaxBytes: 40),
            },
        });
        LaunchTestSupport.AssertError(perInput, LaunchIssueCode.JobSizeQuotaExceeded);
        Assert.AreEqual("40", perInput.Errors.First(issue => issue.Code == LaunchIssueCode.JobSizeQuotaExceeded)
            .Parameters!["limit"]);

        LaunchResolution invalidPolicy = planner.Resolve(new LaunchRequest { Scenario = LaunchScenario.HostedDubna },
            new LaunchContext { Quotas = new HostQuotaPolicy(MaxPendingJobs: 0) });
        LaunchTestSupport.AssertError(invalidPolicy, LaunchIssueCode.InvalidHostPolicy);
    }

    [TestMethod]
    public void ResourceMetadataValidationCoversExistenceFormatKindAndDuplicates()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;

        LaunchResolution missingMetadata = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Resources = [LaunchTestSupport.Program()],
        });
        LaunchTestSupport.AssertError(missingMetadata, LaunchIssueCode.ResourceMetadataMissing);

        LaunchResolution wrongFormat = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Resources = [LaunchTestSupport.Program()],
        }, LaunchTestSupport.Context(new LaunchResourceMetadata("program", LaunchResourceKind.Program, true,
            10, LaunchResourceFormat.MachineJson)));
        LaunchTestSupport.AssertError(wrongFormat, LaunchIssueCode.ResourceFormatMismatch);

        LaunchResolution wrongKind = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Resources = [LaunchTestSupport.Program()],
        }, LaunchTestSupport.Context(new LaunchResourceMetadata("program", LaunchResourceKind.Job, true,
            10, LaunchResourceFormat.Dub)));
        LaunchTestSupport.AssertError(wrongKind, LaunchIssueCode.ResourceKindMismatch);

        LaunchResolution duplicate = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Resources = [LaunchTestSupport.Program(), LaunchTestSupport.Program()],
        }, LaunchTestSupport.ProgramContext());
        LaunchTestSupport.AssertError(duplicate, LaunchIssueCode.DuplicateResourceId);

        LaunchResolution missingMedia = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            Resources = [new LaunchResourceReference("disk0", LaunchResourceKind.Media)],
        }, LaunchTestSupport.Context(new LaunchResourceMetadata("disk0", LaunchResourceKind.Media, false,
            0, LaunchResourceFormat.Binary)));
        LaunchTestSupport.AssertError(missingMedia, LaunchIssueCode.NativeOsMediaUnavailable);

        LaunchResolution notFound = planner.Resolve(new LaunchRequest
        {
            Scenario = LaunchScenario.HostedDubna,
            Resources = [LaunchTestSupport.Program()],
        }, LaunchTestSupport.Context(new LaunchResourceMetadata("program", LaunchResourceKind.Program, false,
            0, LaunchResourceFormat.Dub)));
        LaunchTestSupport.AssertError(notFound, LaunchIssueCode.ResourceNotFound);
    }

    [TestMethod]
    public void PlannerIsDeterministicAndExplainDoesNotTouchFiles()
    {
        LaunchPlanner planner = LaunchTestSupport.Planner;
        var request = new LaunchRequest
        {
            Scenario = LaunchScenario.OsDubna,
            KeepOsReady = true,
            Resources = [LaunchTestSupport.Job("job")],
            Overrides = new LaunchOverrides
            {
                NativeInstructionBudget = 5_000_000,
                Tempo = Besm6.Runtime.Configuration.ExecutionSpeed.Original,
                Jit = true,
            },
        };
        LaunchContext context = LaunchTestSupport.JobContext();
        string before = Directory.GetCurrentDirectory();
        string[] filesBefore = Directory.GetFiles(before);
        LaunchResolution first = planner.Explain(request, context);
        LaunchResolution second = planner.Resolve(request, context);
        LaunchTestSupport.AssertNoErrors(first);
        LaunchTestSupport.AssertNoErrors(second);
        Assert.AreEqual(planner.ExplainJson(request, context), planner.ExplainJson(request, context));
        Assert.AreEqual(planner.ExplainText(request, context), planner.ExplainText(request, context));
        Assert.AreEqual(planner.ExplainJson(request, context), planner.ExplainJson(request, context));
        string explanation = planner.ExplainText(request, context);
        StringAssert.Contains(explanation, "Scenario: OsDubna");
        StringAssert.Contains(explanation, "Environment: NativeOsSession");
        StringAssert.Contains(explanation, "KeepOsReady: True");
        StringAssert.Contains(explanation, "limits.nativeInstructionBudget=CallOverride");
        CollectionAssert.AreEqual(filesBefore, Directory.GetFiles(before));
        Assert.AreEqual(before, Directory.GetCurrentDirectory());
        Assert.IsTrue(first.Succeeded);
        Assert.AreEqual(first.Plan!.Scenario, second.Plan!.Scenario);
        Assert.AreEqual(first.Plan.Machine, second.Plan.Machine);
        Assert.AreEqual(first.Plan.Limits.NativeInstructionBudget.EffectiveValue,
            second.Plan.Limits.NativeInstructionBudget.EffectiveValue);
        Assert.AreEqual(LaunchValueOrigin.CallOverride, first.Plan.Provenance["keepOsReady"].Origin);
    }
}
