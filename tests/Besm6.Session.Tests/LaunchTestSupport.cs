using Besm6.Runtime.Configuration;
using Besm6.Runtime.Machine;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Session.Tests;

internal static class LaunchTestSupport
{
    public static MachineProfileCatalog Catalog => MachineProfileCatalog.Load();

    public static LaunchPlanner Planner => new(Catalog);

    public static LaunchContext Context(params LaunchResourceMetadata[] resources)
    {
        var map = new Dictionary<string, LaunchResourceMetadata>(StringComparer.Ordinal);
        foreach (LaunchResourceMetadata resource in resources) map[resource.Id] = resource;
        return new LaunchContext { ResourceMetadata = map };
    }

    public static LaunchResourceReference Program(string id = "program") => new(id, LaunchResourceKind.Program);

    public static LaunchResourceReference Job(string id = "job") => new(id, LaunchResourceKind.Job);

    public static LaunchResourceMetadata Dub(string id, string kind = "Program", long size = 128,
        bool requiresToolchain = false) => new(
        id,
        kind == "Job" ? LaunchResourceKind.Job : LaunchResourceKind.Program,
        Exists: true,
        SizeBytes: size,
        Format: LaunchResourceFormat.Dub,
        RequiresHostedSupervisorToolchain: requiresToolchain);

    public static LaunchResolution ResolveProfile(string profileId, LaunchContext? context = null,
        MachineFileParameters? machineFile = null, LaunchResourceReference[]? resources = null,
        JobOptions? jobOptions = null, LaunchOverrides? callOverrides = null, LaunchAction? action = null,
        bool? keepOsReady = null)
    {
        MachineProfileCatalog catalog = Catalog;
        LaunchRequest request = LegacyLaunchAdapter.FromProfile(catalog, profileId, jobOptions, callOverrides,
            machineFile, resources, action, keepOsReady);
        return new LaunchPlanner(catalog).Resolve(request, context);
    }

    public static LaunchContext MachineFileContext(string machineResource = "machine", long size = 512) =>
        Context(new LaunchResourceMetadata(machineResource, LaunchResourceKind.MachineConfiguration, true, size,
            LaunchResourceFormat.MachineJson));

    public static LaunchContext ProgramContext(bool requiresToolchain = false, long size = 128) =>
        Context(Dub("program", "Program", size, requiresToolchain));

    public static LaunchContext JobContext(bool requiresToolchain = false, long size = 128, long? maxBytes = null,
        int count = 1)
    {
        var resources = new List<LaunchResourceMetadata>();
        for (int index = 0; index < count; index++)
            resources.Add(new LaunchResourceMetadata(JobId(index, count), LaunchResourceKind.Job, true, size,
                LaunchResourceFormat.Dub, requiresToolchain, maxBytes));
        return Context(resources.ToArray());
    }

    private static string JobId(int index, int count) => count == 1 ? "job" : "job" + index;

    public static IReadOnlyList<LaunchResourceReference> JobReferences(int count = 1)
    {
        var list = new List<LaunchResourceReference>();
        for (int index = 0; index < count; index++) list.Add(Job(JobId(index, count)));
        return list;
    }

    public static void AssertNoErrors(LaunchResolution resolution)
    {
        Assert.IsNotNull(resolution.Plan,
            string.Join("; ", resolution.Issues.Select(issue => issue.Code + "@" + issue.Field)));
        Assert.IsFalse(resolution.Issues.Any(issue => issue.Severity == LaunchIssueSeverity.Error),
            string.Join("; ", resolution.Errors.Select(issue => issue.Code + "@" + issue.Field)));
    }

    public static void AssertError(LaunchResolution resolution, LaunchIssueCode code)
    {
        Assert.IsNull(resolution.Plan);
        Assert.IsTrue(resolution.Issues.Any(issue => issue.Severity == LaunchIssueSeverity.Error && issue.Code == code),
            "Expected error " + code + " but got: " +
            string.Join("; ", resolution.Issues.Select(issue => issue.Severity + ":" + issue.Code + "@" + issue.Field)));
    }

    public static MachineFileParameters OsMachineFile(LaunchOsFamily family, MachineExecutionModel? model = null,
        LaunchMemoryConfiguration? memory = null, long? instructionLimit = null)
    {
        bool dispak = family == LaunchOsFamily.Dispak;
        return new MachineFileParameters(
            ExecutionModel: model,
            Speed: ExecutionSpeed.Max,
            MemoryConfiguration: memory ?? (dispak ? LaunchMemoryConfiguration.Extended512K
                : LaunchMemoryConfiguration.Dubna128K),
            NativeOsFamily: family,
            InstructionLimit: instructionLimit,
            Drum25: false,
            HasTiming: null,
            HasMedia: false,
            HasJobs: false,
            HasBootImage: dispak ? true : null,
            HasReadyMarker: dispak ? true : null);
    }
}
