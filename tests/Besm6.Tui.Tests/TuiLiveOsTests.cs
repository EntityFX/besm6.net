using System.Diagnostics;
using System.Text.RegularExpressions;
using Besm6.Runtime.Configuration;
using Besm6.Session.Hosting;
using Besm6.Session.Jobs;
using Besm6.Session.Protocol;
using Besm6.Tui;

namespace Besm6.Tui.Tests;

[TestClass]
public sealed class TuiLiveOsTests
{
    [TestMethod]
    public async Task LiveOs_AcceptsMultipleDubJobsWithoutReboot()
    {
        MachineProfileCatalog profiles = MachineProfileCatalog.Load();
        MachineProfile profile = profiles.Get("os-dubna");
        Assert.IsTrue(profile.LiveOs);
        Assert.IsFalse(string.IsNullOrWhiteSpace(profile.DefaultExample));
        var examples = new ExampleCatalog();
        Assert.IsTrue(examples.TryGetPath("decks/hello.dub", out string deckPath));

        var store = new TuiSessionStore();
        await using var client = new TuiSessionClient(new Config(), store, profiles, examples);
        Assert.IsNotNull(await client.LoadExampleAsync(profile.DefaultExample!, "os-dubna"));
        await client.StartAsync("os-dubna", "full", "max", 100_000_000, 0, false, false, false, true);
        await WaitUntilAsync(
            () => store.State == "Completed" && client.LiveOsProfileId == "os-dubna",
            TimeSpan.FromSeconds(120),
            () => $"OS Dubna did not reach planner: state={store.State}, error={store.Error}");

        string Output() => string.Join("\n", store.Capture().Outputs.Values);
        Assert.AreEqual(1, Regex.Matches(Output(), "ПЛАНИРОВЩИК").Count);
        Assert.AreEqual(1, Regex.Matches(Output(), "W23").Count);
        Assert.AreEqual(0, store.Capture().NativeJobs.Length);

        const string questionJob = "*NAME QUESTION\n*FORTRAN\n      PROGRAM QUESTION\n" +
            "      PRINT 1000\n      STOP\n 1000 FORMAT(' QUESTION?')\n      END\n*EXECUTE\n*END FILE\n";
        string questionPath = Path.Combine(client.SessionDirectory, "question.dub");
        await File.WriteAllTextAsync(questionPath, questionJob);
        string badPath = Path.Combine(client.SessionDirectory, "bad.dub");
        await File.WriteAllTextAsync(badPath,
            "*NAME BAD\n*FORTRAN\n      PRINT 1000\n 1000 FORMAT(' 🙂')\n      END\n*END FILE\n");
        bool rejected = false;
        try { await client.SubmitLiveJobFileAsync(badPath); }
        catch (ArgumentException) { rejected = true; }
        Assert.IsTrue(rejected, "A deck with an unsupported character must be rejected.");
        Assert.AreEqual("os-dubna", client.LiveOsProfileId);
        Assert.AreEqual(0, store.Capture().NativeJobs.Length);

        // Queue two live jobs back-to-back: the second is queued while the first is running.
        await client.SubmitLiveJobAsync("decks/hello.dub");
        await client.SubmitLiveJobFileAsync(questionPath);
        await WaitUntilAsync(
            () => store.Capture().NativeJobs.Count(job => job.Completed) >= 2,
            TimeSpan.FromSeconds(120),
            () => $"Two live jobs did not complete: {store.Error}");
        Assert.AreEqual(1, Regex.Matches(Output(), "W23").Count, "live job rebooted the guest OS");
        Assert.AreEqual(1, Regex.Matches(Output(), "ПЛАНИРОВЩИК").Count, "live job rebooted the guest OS");
        Assert.IsTrue(Regex.Matches(Output(), "HELLO FROM OS DUBNA").Count >= 2, Output());
        Assert.IsTrue(Regex.Matches(Output(), "QUESTION!").Count >= 1, Output());

        // Submit another job after the previous one completed: the OS stays alive.
        await client.SubmitLiveJobFileAsync(deckPath);
        await WaitUntilAsync(
            () => store.Capture().NativeJobs.Count(job => job.Completed) >= 3,
            TimeSpan.FromSeconds(120),
            () => $"Third live job did not complete: {store.Error}");
        Assert.AreEqual(1, Regex.Matches(Output(), "W23").Count, "third live job rebooted the guest OS");
        Assert.IsTrue(Regex.Matches(Output(), "HELLO FROM OS DUBNA").Count >= 4, Output());
        Assert.AreEqual(0, store.Capture().NativeJobs.Count(job => job.Failed));
    }

    [TestMethod]
    public async Task LiveOs_PreStartQueueIsDispatchedAfterNativeOsStart()
    {
        MachineProfileCatalog profiles = MachineProfileCatalog.Load();
        MachineProfile profile = profiles.Get("os-dubna");
        var examples = new ExampleCatalog();
        Assert.IsTrue(examples.TryGetPath("decks/hello.dub", out string deckPath));
        var store = new TuiSessionStore();
        await using var client = new TuiSessionClient(new Config(), store, profiles, examples);
        Assert.IsNotNull(await client.LoadExampleAsync(profile.DefaultExample!, "os-dubna"));
        string stagedDeck = Path.Combine(client.SessionDirectory, "prestart.dub");
        await File.WriteAllTextAsync(stagedDeck, await File.ReadAllTextAsync(deckPath));
        QueueReceiptData receipt = await client.EnqueueLiveJobAsync(stagedDeck);
        Assert.AreEqual(EnqueueJobsStatus.Accepted, receipt.Status);
        Assert.IsNotNull(receipt.Receipt);
        Assert.AreEqual(JobStatus.Pending, receipt.Receipt.Jobs.Single().Status);
        await client.StartAsync("os-dubna", "full", "max", 100_000_000, 0, false, false, false, true);
        await WaitUntilAsync(
            () => store.State == "Completed" && store.Capture().NativeJobs.Count(job => job.Completed) >= 1,
            TimeSpan.FromSeconds(120),
            () => $"Pre-start job did not run after start: state={store.State}, error={store.Error}");
        string output = string.Join("\n", store.Capture().Outputs.Values);
        Assert.IsTrue(Regex.Matches(output, "HELLO FROM OS DUBNA").Count >= 1, output);
        Assert.AreEqual(1, Regex.Matches(output, "ПЛАНИРОВЩИК").Count, output);
        Assert.AreEqual(0, store.Capture().NativeJobs.Count(job => job.Failed));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> failure)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed >= timeout) Assert.Fail(failure());
            await Task.Delay(50);
        }
    }
}
