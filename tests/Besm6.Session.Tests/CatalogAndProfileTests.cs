using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class CatalogAndProfileTests
{
    [TestMethod]
    public void BundledCatalogKeepsAllNineLegacyProfilesAndValues()
    {
        MachineProfileCatalog catalog = MachineProfileCatalog.Load();
        Assert.AreEqual(1, catalog.SchemaVersion);
        CollectionAssert.AreEquivalent(
            new[] { "hosted", "dubna", "buffered", "supervisor-functional", "supervisor-hardware",
                "native", "os-dubna", "os-dubna-card", "dispak" },
            catalog.Profiles.Select(profile => profile.Id).ToArray());
        Assert.AreEqual("hosted", catalog.Get("hosted").MachineModel);
        Assert.AreEqual(20_000_000, catalog.Get("dubna").InstructionLimit);
        Assert.AreEqual("full", catalog.Get("dubna").Mode);
        Assert.AreEqual("max", catalog.Get("dubna").Speed);
        Assert.AreEqual("os-boot", catalog.Get("os-dubna").MachineModel);
        Assert.AreEqual("machines/native-dubna-media.json", catalog.Get("os-dubna").DefaultExample);
        Assert.AreEqual("machines/native-dubna-card.json", catalog.Get("os-dubna-card").DefaultExample);
        Assert.AreEqual("machines/native-dispak.json", catalog.Get("dispak").DefaultExample);
        Assert.AreEqual(1_000_000_000, catalog.Get("os-dubna").InstructionLimit);
        Assert.AreEqual("Dubna (.dub)", catalog.Get("dubna").ShortLabel);
        Assert.IsFalse(catalog.Get("os-dubna").DecodeMemory);
        Assert.IsTrue(catalog.Get("os-dubna-card").OsProfile);
        Assert.IsTrue(catalog.Get("os-dubna-card").LiveOs);
        Assert.IsFalse(catalog.Get("dispak").LiveOs);

        Assert.AreEqual("HostedDubna", catalog.Get("hosted").Scenario);
        Assert.AreEqual("Hybrid", catalog.Get("supervisor-functional").Environment);
        Assert.AreEqual("StandaloneMachine", catalog.Get("native").Scenario);
        Assert.AreEqual("Hardware", catalog.Get("supervisor-hardware").ExecutionModel);
        Assert.AreEqual("OsDubna", catalog.Get("os-dubna").Scenario);
        Assert.AreEqual("Dispak", catalog.Get("dispak").OsFamily);
        Assert.IsFalse(catalog.Get("hosted").KeepOsReady ?? true);
        Assert.IsNotNull(catalog.Get("hosted").Aliases);
        Assert.IsNotNull(catalog.Get("hosted").ConfigurableFields);

        Assert.AreEqual("hosted", catalog.Get("hosted-dubna").Id);
        Assert.AreEqual("buffered", catalog.Get("dubna-buffered").Id);
        Assert.AreEqual("dispak", catalog.Get("os-dispak").Id);
        Assert.AreEqual("supervisor-functional", catalog.Get("supervisor-hosted").Id);
        Assert.IsFalse(catalog.Get("dubna-buffered").Id == catalog.Get("dubna").Id);
    }

    [TestMethod]
    public void OldProfilesJsonWithoutSchemaVersionIsAcceptedAsLegacyV0()
    {
        const string legacy = """
        {"profiles":[
          {"id":"dubna","label":"Dubna","group":"Modes","machineModel":"dubna","speed":"max","mode":"full",
           "instructionLimit":100,"wallClockLimitMs":0,"guestClock":false,"statistics":false,
           "autoRefresh":false,"decodeMemory":true,"jit":false,"osProfile":false,"liveOs":false}
        ]}
        """;
        MachineProfileCatalog catalog = MachineProfileCatalog.Parse(legacy);
        Assert.AreEqual(0, catalog.SchemaVersion);
        Assert.AreEqual("dubna", catalog.Get("dubna").Id);
        Assert.IsNull(catalog.Get("dubna").Scenario);
        Assert.IsNull(catalog.Get("dubna").Aliases);
        LaunchResolution resolution = new LaunchPlanner(catalog).Resolve(new LaunchRequest { PresetId = "dubna" });
        LaunchTestSupport.AssertNoErrors(resolution);
        Assert.AreEqual(MachineConfigurationId.HostedDubnaFunctional, resolution.Plan!.Machine.Id);
        Assert.AreEqual(0, resolution.Plan.PresetVersion);
    }

    [TestMethod]
    public void NewProfilesJsonParsesMetadataAndRejectsUnsupportedVersions()
    {
        const string json = """
        {"schemaVersion":1,"profiles":[
          {"id":"os-dubna","label":"OS Dubna","shortLabel":"OS","group":"OS profiles",
           "machineModel":"os-boot","defaultExample":"machines/native-dubna-media.json",
           "speed":"max","mode":"full","instructionLimit":1000,"wallClockLimitMs":0,
           "guestClock":false,"statistics":false,"autoRefresh":false,"decodeMemory":false,
           "jit":false,"osProfile":true,"liveOs":true,
           "scenario":"OsDubna","environment":"NativeOsSession","osFamily":"Dubna",
           "executionModel":"Functional","keepOsReady":false,
           "aliases":["os-dubna-live"],"configurableFields":["speed","instructionLimit"]}
        ]}
        """;
        MachineProfileCatalog catalog = MachineProfileCatalog.Parse(json);
        Assert.AreEqual(1, catalog.SchemaVersion);
        MachineProfile profile = catalog.Get("os-dubna-live");
        Assert.AreEqual("os-dubna", profile.Id);
        Assert.AreEqual("OsDubna", profile.Scenario);
        Assert.AreEqual("NativeOsSession", profile.Environment);
        Assert.AreEqual("Dubna", profile.OsFamily);
        Assert.AreEqual("Functional", profile.ExecutionModel);
        Assert.IsFalse(profile.KeepOsReady);
        CollectionAssert.AreEqual(new[] { "speed", "instructionLimit" }, profile.ConfigurableFields);

        const string unsupported = """
        {"schemaVersion":2,"profiles":[
          {"id":"dubna","label":"Dubna","group":"Modes","machineModel":"dubna","speed":"max",
           "mode":"full","instructionLimit":10,"wallClockLimitMs":0}
        ]}
        """;
        ArgumentException error = Assert.ThrowsExactly<ArgumentException>(
            () => MachineProfileCatalog.Parse(unsupported));
        StringAssert.Contains(error.Message, "schemaVersion");

        const string badMetadata = """
        {"schemaVersion":1,"profiles":[
          {"id":"dubna","label":"Dubna","group":"Modes","machineModel":"dubna","speed":"max",
           "mode":"full","instructionLimit":10,"wallClockLimitMs":0,"scenario":"UnknownScenario"}
        ]}
        """;
        Assert.ThrowsExactly<ArgumentException>(() => MachineProfileCatalog.Parse(badMetadata));

        const string duplicateAlias = """
        {"schemaVersion":1,"profiles":[
          {"id":"a","label":"A","group":"Modes","machineModel":"dubna","speed":"max","mode":"full",
           "instructionLimit":10,"wallClockLimitMs":0,"aliases":["shared"]},
          {"id":"b","label":"B","group":"Modes","machineModel":"dubna","speed":"max","mode":"full",
           "instructionLimit":10,"wallClockLimitMs":0,"aliases":["shared"]}
        ]}
        """;
        Assert.ThrowsExactly<ArgumentException>(() => MachineProfileCatalog.Parse(duplicateAlias));
    }

    [TestMethod]
    public void ProfileExportImportIsVersionedAndContainsNoHostPathsOrSecrets()
    {
        var document = new LaunchProfileDocument
        {
            SchemaVersion = 1,
            Id = "my-os-profile",
            Label = "My OS Dubna profile",
            Scenario = LaunchScenario.OsDubna,
            BasePresetId = "os-dubna",
            Aliases = ["my-os"],
            Overrides = new LaunchOverrides
            {
                Tempo = Besm6.Runtime.Configuration.ExecutionSpeed.Virtual,
                NativeInstructionBudget = 5_000_000,
                KeepOsReady = true,
                Jit = false,
            },
        };
        string json = LaunchProfileSerializer.Export(document);
        StringAssert.Contains(json, "\"schemaVersion\": 1");
        StringAssert.Contains(json, "\"my-os-profile\"");
        Assert.IsFalse(json.Contains(":\\", StringComparison.Ordinal), json);
        Assert.IsFalse(json.Contains("machines/", StringComparison.OrdinalIgnoreCase), json);
        Assert.IsFalse(json.Contains("password", StringComparison.OrdinalIgnoreCase), json);

        Assert.IsTrue(LaunchProfileSerializer.TryImport(json, out LaunchProfileDocument? imported,
            out IReadOnlyList<LaunchIssue> issues));
        Assert.AreEqual(0, issues.Count);
        Assert.IsNotNull(imported);
        Assert.AreEqual(document.Id, imported.Id);
        Assert.AreEqual(document.Scenario, imported.Scenario);
        Assert.AreEqual(document.BasePresetId, imported.BasePresetId);
        CollectionAssert.AreEqual(document.Aliases, imported.Aliases);
        Assert.AreEqual(document.Overrides, imported.Overrides);

        string unsupported = json.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2");
        Assert.IsFalse(LaunchProfileSerializer.TryImport(unsupported, out _,
            out IReadOnlyList<LaunchIssue> unsupportedIssues));
        Assert.IsTrue(unsupportedIssues.Any(issue =>
            issue.Code == LaunchIssueCode.UnsupportedProfileSchemaVersion));

        string missingVersion = json.Replace("\"schemaVersion\": 1,", "");
        Assert.IsFalse(LaunchProfileSerializer.TryImport(missingVersion, out _,
            out IReadOnlyList<LaunchIssue> missingIssues));
        Assert.IsTrue(missingIssues.Any(issue => issue.Code == LaunchIssueCode.UnsupportedProfileSchemaVersion));

        string withUnknownField = json.Replace("\"id\": \"my-os-profile\",",
            "\"id\": \"my-os-profile\", \"resourcePath\": \"/etc/passwd\",");
        Assert.IsFalse(LaunchProfileSerializer.TryImport(withUnknownField, out _,
            out IReadOnlyList<LaunchIssue> unknownIssues));
        Assert.IsTrue(unknownIssues.Any(issue => issue.Code == LaunchIssueCode.ProfileFieldInvalid));

        string badId = json.Replace("my-os-profile", "Bad Id!");
        Assert.IsFalse(LaunchProfileSerializer.TryImport(badId, out _,
            out IReadOnlyList<LaunchIssue> idIssues));
        Assert.IsTrue(idIssues.Any(issue => issue.Code == LaunchIssueCode.ProfileFieldInvalid));

        var invalidLimit = document with
        {
            Id = "bad-limit",
            Overrides = new LaunchOverrides { HostedInstructionLimit = 1_000_000_001 },
        };
        Assert.IsFalse(LaunchProfileSerializer.TryImport(LaunchProfileSerializer.Export(document with
        {
            Id = "placeholder",
            Overrides = new LaunchOverrides(),
        }).Replace("placeholder", "bad-limit").Replace("\"overrides\": {}",
            "\"overrides\": {\"hostedInstructionLimit\": 1000000001}"), out _,
            out IReadOnlyList<LaunchIssue> limitIssues));
        Assert.IsTrue(limitIssues.Any(issue => issue.Code == LaunchIssueCode.ProfileFieldInvalid));
        Assert.IsNotNull(invalidLimit);
    }

    [TestMethod]
    public void SavedProfileIsUsableThroughPlannerAndInvalidSchemaIsRejected()
    {
        var saved = new LaunchProfileDocument
        {
            Id = "saved-os",
            Scenario = LaunchScenario.OsDispak,
            Overrides = new LaunchOverrides
            {
                NativeInstructionBudget = 123_000,
                KeepOsReady = true,
                WorkMode = LaunchWorkMode.Full,
            },
            Aliases = ["saved-os-alias"],
        };
        var planner = new LaunchPlanner(LaunchTestSupport.Catalog, [saved]);
        LaunchResolution resolution = planner.Resolve(new LaunchRequest { PresetId = "saved-os-alias" });
        LaunchTestSupport.AssertNoErrors(resolution);
        Assert.AreEqual("saved-os", resolution.Plan!.PresetId);
        Assert.AreEqual(LaunchScenario.OsDispak, resolution.Plan.Scenario);
        Assert.AreEqual(123_000, resolution.Plan.Limits.NativeInstructionBudget.EffectiveValue);
        Assert.IsTrue(resolution.Plan.KeepOsReady);
        Assert.AreEqual(LaunchValueOrigin.ProfileOverride, resolution.Plan.Provenance["keepOsReady"].Origin);

        var invalid = saved with { Id = "bad-schema", SchemaVersion = 2 };
        LaunchResolution invalidResolution = new LaunchPlanner(LaunchTestSupport.Catalog, [invalid])
            .Resolve(new LaunchRequest { PresetId = "bad-schema" });
        LaunchTestSupport.AssertError(invalidResolution, LaunchIssueCode.UnsupportedProfileSchemaVersion);
    }
}
