using Besm6.Runtime.Configuration;
using Besm6.Session.Hosting;
using Besm6.Tui;

namespace Besm6.Tui.Tests;

[TestClass]
public sealed class TuiSessionClientTests
{
    private const string TinyJob = "*assem\natx 1234\nstop\n*end file\n";

    [TestMethod]
    public async Task UploadText_StagesJobInRepositorySessionAndCleansOnDispose()
    {
        var store = new TuiSessionStore();
        var client = new TuiSessionClient(new Config(), store, MachineProfileCatalog.Load());
        string directory = client.SessionDirectory;
        try
        {
            JobOptions? options = await client.UploadTextAsync(TinyJob, "dubna");
            Assert.IsNotNull(options);
            Assert.AreEqual("dub", options.Format);
            Assert.IsTrue(store.Uploaded);
            Assert.AreEqual("editor.dub", store.JobName);
            Assert.IsTrue(File.Exists(Path.Combine(directory, "job.dub")));
            StringAssert.Contains(directory, Path.Combine("artifacts", "tui-sessions"));
        }
        finally
        {
            await client.DisposeAsync();
        }
        Assert.IsFalse(Directory.Exists(directory), "TUI session directory should be removed on dispose.");
    }

    [TestMethod]
    public async Task LoadExample_ResolvesPresetOptionsFromSharedCatalog()
    {
        var store = new TuiSessionStore();
        await using var client = new TuiSessionClient(new Config(), store, MachineProfileCatalog.Load());
        JobOptions? options = await client.LoadExampleAsync("fortran.dub", "dubna");
        Assert.IsNotNull(options);
        Assert.AreEqual("fortran.dub", store.JobName);
        Assert.AreEqual("dub", options.Format);
    }

    [TestMethod]
    public async Task QueueJob_AppendsCardTaskToNativeOsConfiguration()
    {
        var store = new TuiSessionStore();
        await using var client = new TuiSessionClient(new Config(), store, MachineProfileCatalog.Load());
        string jobPath = Path.Combine(Path.GetTempPath(), "opencode-tui-queue-" + Guid.NewGuid().ToString("N") + ".dub");
        try
        {
            await File.WriteAllTextAsync(jobPath, TinyJob);
            await client.QueueJobAsync(jobPath, "os-dubna-card");
            Assert.AreEqual(1, store.Capture().Queue.Length);
            string machine = await File.ReadAllTextAsync(Path.Combine(client.SessionDirectory, "machine.json"));
            StringAssert.Contains(machine, "\"jobs\"");
            StringAssert.Contains(machine, "opencode-tui-queue-");
        }
        finally
        {
            if (File.Exists(jobPath)) File.Delete(jobPath);
        }
    }

    [TestMethod]
    public void Profiles_AreLoadedFromApplicationConfiguration()
    {
        MachineProfileCatalog catalog = MachineProfileCatalog.Load();
        Assert.IsTrue(catalog.Profiles.Count >= 9);
        Assert.AreEqual("os-boot", catalog.Get("os-dubna-card").MachineModel);
        Assert.IsTrue(catalog.Get("os-dubna-card").OsProfile);
        Assert.IsTrue(catalog.Get("os-dubna-card").LiveOs);
        Assert.IsFalse(catalog.Get("dispak").LiveOs);
        Assert.AreEqual("machines/native-dispak.json", catalog.Get("dispak").DefaultExample);
        Assert.AreEqual(1_000_000_000, catalog.Get("os-dubna").InstructionLimit);
        StringAssert.Contains(MachineProfileCatalog.DefaultPath(), "profiles.json");
    }
}
