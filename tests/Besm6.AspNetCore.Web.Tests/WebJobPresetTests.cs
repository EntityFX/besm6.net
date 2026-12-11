using System.Text;
using Besm6.AspNetCore.Web.Hosting;

namespace Besm6.AspNetCore.Web.Tests;

[TestClass]
public sealed class WebJobPresetTests
{
    [TestMethod]
    public void BundledBenchmarkPresetsResolveIdenticalDeckAndExplicitOptions()
    {
        var catalog = new ExampleCatalog();
        Assert.IsTrue(catalog.TryGetPath("dhrystone-forex.dub", out string deck));
        foreach (string name in new[] { "max", "original", "virtual", "debug", "buffered" })
        {
            Assert.IsTrue(catalog.TryGetPath($"web-jobs/dhrystone-{name}.json", out string path));
            var job = WebJobPreset.Resolve(File.ReadAllBytes(path), true, catalog);
            CollectionAssert.AreEqual(File.ReadAllBytes(deck), job.Content);
            Assert.AreEqual(name == "buffered" ? "buffered" : "dubna", job.Options.MachineModel);
            Assert.AreEqual(name is "debug" or "buffered" ? "max" : name, job.Options.Speed);
            Assert.AreEqual(name == "debug" ? "debug" : "full", job.Options.Mode);
            Assert.AreEqual(false, job.Options.AutoRefresh);
            Assert.AreEqual(false, job.Options.DecodeMemory);
        }
    }

    [TestMethod]
    [DataRow("{\"kind\":\"web-job\",\"example\":\"../secret.dub\"}")]
    [DataRow("{\"kind\":\"web-job\",\"example\":\"dhrystone-forex.dub\",\"machineModel\":\"bogus\"}")]
    [DataRow("{\"kind\":\"web-job\",\"example\":\"machines/supervisor-functional.json\"}")]
    public void PresetsRejectPathsAndIncompatibleModels(string json)
    {
        Assert.Throws<ArgumentException>(() => WebJobPreset.Resolve(Encoding.UTF8.GetBytes(json), true, new ExampleCatalog()));
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(1L)]
    public void PresetAcceptsZeroOrPositiveInstructionLimit(long limit)
    {
        string json = "{\"kind\":\"web-job\",\"example\":\"dhrystone-forex.dub\",\"instructionLimit\":" + limit + "}";
        var job = WebJobPreset.Resolve(Encoding.UTF8.GetBytes(json), true, new ExampleCatalog());
        Assert.AreEqual(limit, job.Options.InstructionLimit);
    }

    [TestMethod]
    public void PresetCanExplicitlySelectHostedSupervisorForDub()
    {
        var json = Encoding.UTF8.GetBytes("{\"kind\":\"web-job\",\"example\":\"fortran.dub\",\"machineModel\":\"supervisor-functional\"}");
        var job = WebJobPreset.Resolve(json, true, new ExampleCatalog());
        Assert.AreEqual("dub", job.Options.Format);
        Assert.AreEqual("supervisor-functional", job.Options.MachineModel);
    }

    [TestMethod]
    [DataRow("hosted")]
    [DataRow("native")]
    public void PresetAcceptsCanonicalHostedAndNativeModes(string model)
    {
        var json = Encoding.UTF8.GetBytes("{\"kind\":\"web-job\",\"example\":\"fortran.dub\",\"machineModel\":\"" + model + "\"}");
        var job = WebJobPreset.Resolve(json, true, new ExampleCatalog());
        Assert.AreEqual(model, job.Options.MachineModel);
    }

    [TestMethod]
    [DataRow("original")]
    [DataRow("max")]
    [DataRow("virtual")]
    public void PresetAcceptsEverySpeed(string speed)
    {
        var json = Encoding.UTF8.GetBytes("{\"kind\":\"web-job\",\"example\":\"fortran.dub\",\"speed\":\"" + speed + "\"}");
        var job = WebJobPreset.Resolve(json, true, new ExampleCatalog());
        Assert.AreEqual(speed, job.Options.Speed);
    }

    [TestMethod]
    [DataRow("hardware")]
    [DataRow("functional")]
    public void MachineImageSelectsItsExecutionModelAndKeepsOriginalBytes(string model)
    {
        byte[] json = Encoding.UTF8.GetBytes("\uFEFF{\"executionModel\":\"" + model + "\"}");
        var job = WebJobPreset.Resolve(json, true, new ExampleCatalog());
        CollectionAssert.AreEqual(json, job.Content);
        Assert.AreEqual("supervisor-" + model, job.Options.MachineModel);
    }

    [TestMethod]
    [DataRow("dubna")]
    [DataRow("dispak")]
    public void MachineImageWithNativeOsSelectsTheColdBootModel(string nativeOs)
    {
        byte[] json = Encoding.UTF8.GetBytes(
            "{\"executionModel\":\"functional\",\"nativeOs\":\"" + nativeOs + "\"}");
        var job = WebJobPreset.Resolve(json, true, new ExampleCatalog());
        CollectionAssert.AreEqual(json, job.Content);
        Assert.AreEqual("os-boot", job.Options.MachineModel);
    }
}
