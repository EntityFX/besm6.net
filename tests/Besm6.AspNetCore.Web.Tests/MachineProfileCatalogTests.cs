using Besm6.Session.Hosting;

namespace Besm6.AspNetCore.Web.Tests;

[TestClass]
public sealed class MachineProfileCatalogTests
{
    [TestMethod]
    public void BundledConfigurationDefinesModesAndOsProfiles()
    {
        MachineProfileCatalog catalog = MachineProfileCatalog.Load();
        CollectionAssert.AreEquivalent(
            new[] { "hosted", "dubna", "buffered", "supervisor-functional", "supervisor-hardware", "native", "os-dubna", "os-dubna-card", "dispak" },
            catalog.Profiles.Select(profile => profile.Id).ToArray());
        Assert.AreEqual("hosted", catalog.Get("hosted").MachineModel);
        Assert.AreEqual("max", catalog.Get("dubna").Speed);
        Assert.AreEqual("full", catalog.Get("dubna").Mode);
        Assert.AreEqual("os-boot", catalog.Get("os-dubna").MachineModel);
        Assert.AreEqual("machines/native-dubna-media.json", catalog.Get("os-dubna").DefaultExample);
        Assert.AreEqual("machines/native-dubna-card.json", catalog.Get("os-dubna-card").DefaultExample);
        Assert.AreEqual("machines/native-dispak.json", catalog.Get("dispak").DefaultExample);
        Assert.AreEqual("Dubna (.dub)", catalog.Get("dubna").ShortLabel);
        Assert.IsFalse(string.IsNullOrWhiteSpace(catalog.Get("os-dubna-card").ShortLabel));
        Assert.IsFalse(catalog.Get("os-dubna").DecodeMemory);
        Assert.IsFalse(catalog.Get("os-dubna").Jit);
        Assert.IsTrue(catalog.Get("os-dubna-card").OsProfile);
        Assert.IsTrue(catalog.Get("os-dubna-card").LiveOs);
        Assert.IsFalse(catalog.Get("dispak").LiveOs);
    }

    [TestMethod]
    public void OsProfilesReferenceBundledExamples()
    {
        MachineProfileCatalog catalog = MachineProfileCatalog.Load();
        var examples = new ExampleCatalog();
        foreach (MachineProfile profile in catalog.Profiles.Where(profile => profile.OsProfile))
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(profile.DefaultExample), profile.Id);
            Assert.IsTrue(examples.TryGetPath(profile.DefaultExample!, out _),
                $"OS profile '{profile.Id}' example '{profile.DefaultExample}' is missing.");
        }
    }

    [TestMethod]
    public void ProfileConfigurationIsValidated()
    {
        const string duplicate = """
        {"profiles":[
          {"id":"a","label":"A","group":"Modes","machineModel":"dubna","speed":"max","mode":"full","instructionLimit":10,"wallClockLimitMs":0},
          {"id":"a","label":"B","group":"Modes","machineModel":"dubna","speed":"max","mode":"full","instructionLimit":10,"wallClockLimitMs":0}
        ]}
        """;
        Assert.ThrowsExactly<ArgumentException>(() => MachineProfileCatalog.Parse(duplicate));
        Assert.ThrowsExactly<ArgumentException>(() => MachineProfileCatalog.Parse("{\"profiles\":[]}"));
        const string badSpeed = """
        {"profiles":[{"id":"a","label":"A","group":"Modes","machineModel":"dubna","speed":"fast","mode":"full","instructionLimit":10}]}
        """;
        Assert.ThrowsExactly<ArgumentException>(() => MachineProfileCatalog.Parse(badSpeed));
        const string missingExample = """
        {"profiles":[{"id":"os","label":"OS","group":"OS profiles","machineModel":"os-boot","speed":"max","mode":"full","instructionLimit":10,"osProfile":true}]}
        """;
        Assert.ThrowsExactly<ArgumentException>(() => MachineProfileCatalog.Parse(missingExample));
    }

    [TestMethod]
    public void ProfilesFileExistsInWebOutputOrRepository()
    {
        string path = MachineProfileCatalog.DefaultPath();
        Assert.IsTrue(File.Exists(path), path);
        StringAssert.EndsWith(path.Replace('\\', '/'), "profiles.json");
    }
}
