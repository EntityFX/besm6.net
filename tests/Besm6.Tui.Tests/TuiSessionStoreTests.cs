using Besm6.Session.Hosting;
using Besm6.Session.Protocol;
using Besm6.Tui;

namespace Besm6.Tui.Tests;

[TestClass]
public sealed class TuiSessionStoreTests
{
    [TestMethod]
    public void Apply_TracksStateOutputRegistersAndInputRequest()
    {
        var store = new TuiSessionStore();
        store.Apply(new WorkerEvent("state", new StateData("Running")));
        store.Apply(new WorkerEvent("output", new OutputData("terminal", "HELLO")));
        store.Apply(new WorkerEvent("registers", new RegisterData(
            "100", false, "1", "2", "0", "100", ["0", "1", "2", "3", "4", "5", "6", "7", "10", "11", "12", "13", "14", "15", "16", "17"],
            7, "STOP")));
        store.Apply(new WorkerEvent("inputRequest", new InputRequestData("GIVE TEXT")));
        TuiSnapshot snapshot = store.Capture();

        Assert.AreEqual("Running", snapshot.State);
        Assert.AreEqual("HELLO", snapshot.Outputs["terminal"]);
        Assert.AreEqual("100", snapshot.Registers!.K);
        Assert.AreEqual("GIVE TEXT", snapshot.InputPrompt);
        Assert.AreEqual(7, snapshot.Registers.Instructions);
    }

    [TestMethod]
    public void Apply_CompletedAndErrorUpdateCompletionState()
    {
        var store = new TuiSessionStore();
        store.Apply(new WorkerEvent("error", new ErrorData("boom", null)));
        Assert.AreEqual("boom", store.Error);
        store.Apply(new WorkerEvent("completed", new CompletionData(true, true, false, 512, 99, null)));
        CompletionData? completion = store.Capture().Completion;
        Assert.IsNotNull(completion);
        Assert.AreEqual(99, completion.Instructions);
        Assert.IsTrue(completion.Success);
    }

    [TestMethod]
    public void SetJob_MarksUploadedAndStoresOptions()
    {
        var store = new TuiSessionStore();
        var options = new JobOptions("dub", "dubna", "max", "full", 1000);
        store.SetJob("fortran.dub", options);
        Assert.IsTrue(store.Uploaded);
        Assert.AreEqual("fortran.dub", store.JobName);
        Assert.AreEqual("dub", store.JobOptions!.Format);
    }

    [TestMethod]
    public void Reset_ClearsUploadedQueueAndMedia()
    {
        var store = new TuiSessionStore();
        store.SetJob("job.dub", new JobOptions("dub"));
        store.AddQueue("second.dub");
        store.AddUploadedMedia(new MediaEntry("upload:x", "disk.bin", "0", 10));
        store.Apply(new WorkerEvent("reset", null));
        Assert.AreEqual(1, store.Capture().Queue.Length);
        store.ResetSession();
        Assert.IsFalse(store.Uploaded);
        Assert.AreEqual(0, store.Capture().Queue.Length);
        Assert.AreEqual(0, store.Capture().UploadedMedia.Length);
    }

    [TestMethod]
    public void StoreOutput_KeepsTailWithinLimit()
    {
        var store = new TuiSessionStore();
        store.Apply(new WorkerEvent("output", new OutputData("print", new string('x', 400_000))));
        store.Apply(new WorkerEvent("output", new OutputData("print", "TAIL")));
        string text = store.Capture().Outputs["print"];
        Assert.IsTrue(text.Length <= 300_000);
        StringAssert.EndsWith(text, "TAIL");
    }
}
