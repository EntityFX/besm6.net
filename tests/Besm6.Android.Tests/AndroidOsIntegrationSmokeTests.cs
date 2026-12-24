using System.Text;
using Besm6.Android.Services;
using Besm6.Runtime.Configuration;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;

namespace Besm6.Android.Tests;

/// <summary>
/// Real-runtime smoke for both OS families through the Android local session (real factory, real
/// media, real NativeOsBootSession). Without pristine media the test is Inconclusive and is not an
/// acceptance of the OS path. Gated by BESM6_ANDROID_OS_SMOKE=1 to avoid loading heavy guest OS
/// sessions into the regular deterministic test run (known testhost instability on heavy OS tests).
/// </summary>
[TestClass]
[TestCategory("Integration")]
[DoNotParallelize]
public sealed class AndroidOsIntegrationSmokeTests
{
    private const string GateVariable = "BESM6_ANDROID_OS_SMOKE";

    [TestMethod]
    public Task DubnaRealOsSmoke() => RunSmokeAsync(LaunchScenario.OsDubna);

    [TestMethod]
    public Task DispakRealOsSmoke() => RunSmokeAsync(LaunchScenario.OsDispak);

    private static async Task RunSmokeAsync(LaunchScenario scenario)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal))
            Assert.Inconclusive($"Set {GateVariable}=1 to run the heavy real OS smoke in an isolated process.");
        string? repositoryRoot = RepositoryPaths.TryRoot;
        if (repositoryRoot is null)
            Assert.Inconclusive("Repository media directory was not found.");
        string work = TestWorkspace.NewDirectory("android-os-smoke");
        try
        {
            string images = Directory.CreateDirectory(Path.Combine(work, "images")).FullName;
            foreach (string name in AndroidOsResources.BuiltInRequiredFiles(scenario))
            {
                string source = Path.Combine(repositoryRoot, "media",
                    scenario == LaunchScenario.OsDubna ? "os-dubna" : "dispak", name);
                if (!File.Exists(source) && name == "boot_dispak.b6")
                    source = Path.Combine(repositoryRoot, "examples", "boot", name);
                if (!File.Exists(source))
                    Assert.Inconclusive($"Pristine OS image is not available: {name}");
                File.Copy(source, Path.Combine(images, name), overwrite: true);
            }

            string deckPath = Path.Combine(repositoryRoot, "examples", "decks", "hello.dub");
            if (!File.Exists(deckPath))
                Assert.Inconclusive("hello.dub deck is not available.");
            string hello = Path.Combine(work, "hello.dub");
            await File.WriteAllTextAsync(hello, await File.ReadAllTextAsync(deckPath), new UTF8Encoding(false));
            string hello2 = Path.Combine(work, "hello-2.dub");
            await File.WriteAllTextAsync(hello2, await File.ReadAllTextAsync(deckPath), new UTF8Encoding(false));

            var printer = new List<string>();
            await using var session = new AndroidOsSession(new AndroidOsSessionOptions
            {
                Scenario = scenario,
                SessionDirectory = Path.Combine(work, "session"),
                ImageDirectory = images,
                KeepOsReady = true,
                OperatorInstructionBudget = 500_000_000,
                ChunkInstructions = 100_000,
            });
            session.OutputAppended += (channel, text) =>
            {
                if (channel == DeviceChannels.Printer)
                    lock (printer) printer.Add(text);
            };
            EnqueueJobsResult added = await session.AddJobsAsync([hello, hello2]);
            Assert.AreEqual(EnqueueJobsStatus.Accepted, added.Status);
            Task run = session.RunAsync();
            AndroidOsStatus ready = await WaitForAsync(session, status =>
                status.State == AndroidOsSessionState.Ready && status.Queue.SucceededCount == 2);
            Assert.AreEqual(2, ready.Queue.SucceededCount, ready.Error);
            Assert.AreEqual(1, ready.Queue.Jobs.Select(job => job.Status).Distinct().Count());
            Assert.AreEqual(JobStatus.Succeeded, ready.Queue.Jobs[0].Status);
            Assert.IsTrue(ready.Queue.Jobs.All(job => job.Status == JobStatus.Succeeded));

            string third = Path.Combine(work, "hello-3.dub");
            await File.WriteAllTextAsync(third, await File.ReadAllTextAsync(deckPath), new UTF8Encoding(false));
            Assert.AreEqual(EnqueueJobsStatus.Accepted, (await session.AddJobsAsync([third])).Status);
            AndroidOsStatus refilled = await WaitForAsync(session, status =>
                status.State == AndroidOsSessionState.Ready && status.Queue.SucceededCount == 3);
            Assert.AreEqual(3, refilled.Queue.SucceededCount, refilled.Error);
            await session.StopAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.IsTrue(session.GetStatus().Queue.IsClosed);

            lock (printer)
            {
                string text = string.Concat(printer);
                StringAssert.Contains(text.ToUpperInvariant(), "HELLO FROM OS DUBNA");
                Assert.IsTrue(text.Split("HELLO FROM OS DUBNA", StringSplitOptions.None).Length - 1 >= 3,
                    "Expected three guest listings on the printer.");
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<AndroidOsStatus> WaitForAsync(AndroidOsSession session,
        Func<AndroidOsStatus, bool> predicate, int timeoutSeconds = 180)
    {
        var tcs = new TaskCompletionSource<AndroidOsStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(AndroidOsStatus status)
        {
            if (status.State == AndroidOsSessionState.Failed) tcs.TrySetResult(status);
            else if (predicate(status)) tcs.TrySetResult(status);
        }
        session.StatusChanged += Handler;
        try
        {
            AndroidOsStatus current = session.GetStatus();
            if (predicate(current)) return current;
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
        }
        finally
        {
            session.StatusChanged -= Handler;
        }
    }
}
