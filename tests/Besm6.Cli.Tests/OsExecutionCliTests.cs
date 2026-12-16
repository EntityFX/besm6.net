using System.Text.Json;
using Besm6.Cli;

namespace Besm6.Tests;

[TestClass]
[DoNotParallelize]
public sealed class OsExecutionCliTests
{
    private const string MinimalNativeJob = """
        {
          "executionModel": "functional",
          "nativeOs": "dubna",
          "drum25": false,
          "memoryConfiguration": "dubna128k",
          "entryAddress": 512,
          "controlFlags": 1027,
          "instructionLimit": 0,
          "memoryWords": [],
          "devices": { "media": [] }
        }
        """;

    [TestMethod]
    public void OsUsageDocumentsExecutionModelOptions()
    {
        var output = new StringWriter();
        Assert.AreEqual(0, CliApplication.Run(new[] { "os", "--help" }, output, new StringWriter()));
        StringAssert.Contains(output.ToString(), "--execution functional|hardware");
        StringAssert.Contains(output.ToString(), "--hardware");
        StringAssert.Contains(output.ToString(), "--clock-profile book110|toii100");
        StringAssert.Contains(output.ToString(), "--device-profile transcript|historical");
    }

    [TestMethod]
    public void OsRejectsInvalidExecutionModel()
    {
        var error = new StringWriter();
        Assert.AreEqual(1, CliApplication.Run(new[] { "os", "unused.json", "--execution", "fast" },
            new StringWriter(), error));
        StringAssert.Contains(error.ToString(), "execution model must be 'functional' or 'hardware'");
    }

    [TestMethod]
    public void OsHardwareProfileFlagsReportSelectedProfilesInJson()
    {
        string directory = Path.Combine(Path.GetTempPath(), "besm6-os-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string config = Path.Combine(directory, "machine.json");
            File.WriteAllText(config, MinimalNativeJob);
            var output = new StringWriter();
            var error = new StringWriter();
            int code = CliApplication.Run(new[]
            {
                "os", config, "--hardware", "--clock-profile", "toii100", "--device-profile", "historical",
                "--no-card", "--limit", "1", "--json", "--quiet"
            }, output, error);
            Assert.AreNotEqual(1, code, error.ToString());
            string text = output.ToString();
            int start = text.IndexOf('{');
            Assert.IsTrue(start >= 0, text);
            using var document = JsonDocument.Parse(text[start..]);
            Assert.AreEqual("ToIi100", document.RootElement.GetProperty("clockProfile").GetString());
            Assert.AreEqual("Historical", document.RootElement.GetProperty("deviceProfile").GetString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void OsRejectsInvalidHardwareProfile()
    {
        var error = new StringWriter();
        Assert.AreEqual(1, CliApplication.Run(new[] { "os", "unused.json", "--hardware", "--clock-profile", "fast" },
            new StringWriter(), error));
        StringAssert.Contains(error.ToString(), "hardwareClockProfile must be 'book110' or 'toii100'");
    }

    [TestMethod]
    public void OsHardwareFlagReportsHardwareExecutionInJson()
    {
        string directory = Path.Combine(Path.GetTempPath(), "besm6-os-hardware-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string config = Path.Combine(directory, "machine.json");
            File.WriteAllText(config, MinimalNativeJob);
            var output = new StringWriter();
            var error = new StringWriter();
            int code = CliApplication.Run(new[]
            {
                "os", config, "--hardware", "--no-card", "--limit", "1", "--json", "--quiet"
            }, output, error);
            Assert.AreNotEqual(1, code, error.ToString());
            string text = output.ToString();
            int start = text.IndexOf('{');
            Assert.IsTrue(start >= 0, text);
            using var document = JsonDocument.Parse(text[start..]);
            Assert.AreEqual("Hardware", document.RootElement.GetProperty("executionModel").GetString());
            Assert.AreEqual("Max", document.RootElement.GetProperty("speed").GetString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
