using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Besm6.Tests;

[TestClass]
[DoNotParallelize]
public sealed class ExecutionModeCliTests
{
    [TestMethod]
    public void RunHelpDeclaresCanonicalModesAndSpeed()
    {
        var output = new StringWriter();
        int code = Besm6.Cli.CliApplication.Run(["run", "--help"], output);
        Assert.AreEqual(0, code);
        string text = output.ToString();
        StringAssert.Contains(text, "--supervisor-functional");
        StringAssert.Contains(text, "--supervisor-hardware");
        StringAssert.Contains(text, "--execution functional|hardware");
        StringAssert.Contains(text, "--speed original|max|virtual");
    }

    [TestMethod]
    public void MachineHelpDeclaresExecutionAndSpeed()
    {
        var output = new StringWriter();
        int code = Besm6.Cli.CliApplication.Run(["machine", "--help"], output);
        Assert.AreEqual(0, code);
        string text = output.ToString();
        StringAssert.Contains(text, "--execution functional|hardware");
        StringAssert.Contains(text, "--speed original|max|virtual");
    }

    [TestMethod]
    public void InvalidExecutionAliasIsRejected()
    {
        var error = new StringWriter();
        int code = Besm6.Cli.CliApplication.Run(["run", "missing.dub", "--execution", "bogus"], error: error);
        Assert.AreEqual(1, code);
        StringAssert.Contains(error.ToString(), "--execution requires 'functional' or 'hardware'");
    }

    [TestMethod]
    public void InvalidSpeedIsRejected()
    {
        var error = new StringWriter();
        int code = Besm6.Cli.CliApplication.Run(["run", "missing.dub", "--speed", "fast"], error: error);
        Assert.AreEqual(1, code);
        StringAssert.Contains(error.ToString(), "--speed requires");
    }
}
