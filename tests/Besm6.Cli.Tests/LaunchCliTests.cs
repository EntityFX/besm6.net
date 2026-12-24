using Besm6.Cli;
using Besm6.Runtime.Configuration;

namespace Besm6.Tests;

[TestClass]
[DoNotParallelize]
public sealed class LaunchCliTests
{
    [TestMethod]
    public void PresetsList_ContainsAllLegacyIdsAndSchemaVersion()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int code = CliApplication.Run(["presets", "list"], output, error);
        Assert.AreEqual(0, code, error.ToString());
        string text = output.ToString();
        StringAssert.Contains(text, "schema 1");
        foreach (string id in new[]
                 {
                     "hosted", "dubna", "buffered", "supervisor-functional", "supervisor-hardware",
                     "native", "os-dubna", "os-dubna-card", "dispak",
                 })
            StringAssert.Contains(text, id);
    }

    [TestMethod]
    public void PresetsExplain_Dispak_ReportsNativeOsPlanWithoutRunning()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int code = CliApplication.Run(["presets", "explain", "dispak"], output, error);
        Assert.AreEqual(0, code, error.ToString());
        string text = output.ToString();
        StringAssert.Contains(text, "Scenario: OsDispak");
        StringAssert.Contains(text, "Environment: NativeOsSession");
        StringAssert.Contains(text, "KeepOsReady: False");
    }

    [TestMethod]
    public void RunWithPresetExplain_UsesSharedPlanner()
    {
        string job = Path.Combine(RepositoryPaths.Root, "examples", "decks", "hello.dub");
        if (!File.Exists(job)) Assert.Inconclusive("examples/decks/hello.dub is unavailable.");
        var output = new StringWriter();
        var error = new StringWriter();
        int code = CliApplication.Run(["run", job, "--preset", "os-dubna", "--explain"], output, error);
        Assert.AreEqual(0, code, error.ToString());
        StringAssert.Contains(output.ToString(), "Scenario: OsDubna");
        StringAssert.Contains(output.ToString(), "Environment: NativeOsSession");
    }

    [TestMethod]
    public void LaunchExplain_WithKeepOsReady_DoesNotStartGuest()
    {
        string job = Path.Combine(RepositoryPaths.Root, "examples", "decks", "hello.dub");
        if (!File.Exists(job)) Assert.Inconclusive("examples/decks/hello.dub is unavailable.");
        var output = new StringWriter();
        var error = new StringWriter();
        int code = CliApplication.Run(["launch", "--preset", "os-dubna", "--job", job, "--keep-os", "--explain"],
            output, error);
        Assert.AreEqual(0, code, error.ToString());
        StringAssert.Contains(output.ToString(), "Scenario: OsDubna");
        StringAssert.Contains(output.ToString(), "KeepOsReady: True");
        StringAssert.Contains(output.ToString(), "Action: LoadOsAndRunQueue");
    }

    [TestMethod]
    public void LaunchExplain_WithJit_ReportsCallOverride()
    {
        string job = Path.Combine(RepositoryPaths.Root, "examples", "decks", "hello.dub");
        if (!File.Exists(job)) Assert.Inconclusive("examples/decks/hello.dub is unavailable.");
        var output = new StringWriter();
        var error = new StringWriter();
        int code = CliApplication.Run(
            ["launch", "--preset", "os-dubna", "--job", job, "--jit", "--explain"], output, error);
        Assert.AreEqual(0, code, error.ToString());
        StringAssert.Contains(output.ToString(), "JIT: True");
        StringAssert.Contains(output.ToString(), "jit=CallOverride");
    }

    [TestMethod]
    public void LaunchUnknownPreset_IsStructuredError()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int code = CliApplication.Run(["launch", "--preset", "does-not-exist", "--explain"], output, error);
        Assert.AreEqual(1, code);
        StringAssert.Contains(error.ToString(), "UnknownPreset");
    }

    [TestMethod]
    public void LaunchHosted_DelegatesToRunAndExecutesJob()
    {
        string directory = TestWorkspace.NewDirectory("besm6-launch-hosted");
        try
        {
            ulong word = Assembler.Legacy.Assembler.Asm("vtm 1(1), stop");
            string job = Path.Combine(directory, "job.dub");
            File.WriteAllLines(job, new[] { "*trans-main:1000", "`" + Convert.ToString((long)word, 8).PadLeft(16, '0') });
            var output = new StringWriter();
            var error = new StringWriter();
            int code = CliApplication.Run(["launch", "--preset", "hosted", "--job", job, "--limit", "1000", "--quiet"],
                output, error);
            Assert.AreEqual(0, code, error.ToString() + output);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
