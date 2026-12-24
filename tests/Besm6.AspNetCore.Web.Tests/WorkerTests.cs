using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Besm6.AspNetCore.Web.Hosting;
using Besm6.Session.Hosting;
using Besm6.Session.Protocol;

namespace Besm6.AspNetCore.Web.Tests;

[TestClass]
public sealed class WorkerTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ConcurrentQueue<WorkerEvent> _events = new();
        private readonly ConcurrentQueue<string> _history = new();
        private readonly SemaphoreSlim _arrived = new(0);
        public string DirectoryPath { get; } = TestWorkspace.NewPath("worker");
        public WorkerProcessHost Host { get; }
        public ConcurrentDictionary<string, int> EventCounts { get; } = new();
        public StringBuilder Output { get; } = new();

        public Fixture()
        {
            Host = new WorkerProcessHost(new WorkerOptions(DirectoryPath, "besm6-test-" + Guid.NewGuid().ToString("N")), e =>
            {
                if (e.Type == "output")
                    Output.Append(Data(e).GetProperty("text").GetString());
                _events.Enqueue(e);
                EventCounts.AddOrUpdate(e.Type, 1, (_, count) => count + 1);
                _history.Enqueue(e.Type == "state" ? "state:" + Data(e).GetProperty("status").GetString() : e.Type);
                _arrived.Release();
                return Task.CompletedTask;
            });
        }

        public async Task StartAsync(string job)
        {
            System.IO.Directory.CreateDirectory(DirectoryPath);
            await File.WriteAllTextAsync(Path.Combine(DirectoryPath, "job.dub"), job);
            await Host.StartAsync();
            await UntilAsync("state", e => Data(e).GetProperty("status").GetString() == "Idle");
        }

        public Task SendAsync(string type, string mode = "debug", long limit = 1000, bool guestClock = false) => Host.SendAsync(new WorkerCommand(type,
            Path.Combine(DirectoryPath, "job.dub"), mode, "max", limit, GuestClock: guestClock));

        public async Task<WorkerEvent> UntilAsync(string type, Func<WorkerEvent, bool>? match = null, bool allowError = false)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                try { await _arrived.WaitAsync(timeout.Token); }
                catch (OperationCanceledException)
                {
                    Assert.Fail("Timed out waiting for " + type + "; events: " + string.Join(", ", _history.TakeLast(20)));
                    throw;
                }
                Assert.IsTrue(_events.TryDequeue(out var value));
                if (value!.Type == "error" && !allowError) Assert.Fail(Data(value).GetProperty("message").GetString() ?? "Worker error");
                if (value.Type == type && (match is null || match(value))) return value;
            }
        }

        public static JsonElement Data(WorkerEvent e) => (JsonElement)e.Data!;

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            for (int attempt = 0; attempt < 10 && System.IO.Directory.Exists(DirectoryPath); attempt++)
            {
                try { System.IO.Directory.Delete(DirectoryPath, recursive: true); }
                catch (IOException) when (attempt < 9) { await Task.Delay(100); }
            }
        }
    }

    private const string TwoInstructions = "*assem\natx 1234\nstop\n*end file\n";

    [TestMethod]
    [DataRow("native", "functional")]
    [DataRow("supervisor-hardware", "functional")]
    [DataRow("os-boot", "hardware")]
    public async Task NativeOsWorkerSelectsHardwareExecutionOwner(string model, string configModel)
    {
        string job = "{\"executionModel\":\"" + configModel + "\",\"nativeOs\":\"dubna\"," +
            "\"drum25\":false,\"memoryConfiguration\":\"dubna128k\",\"entryAddress\":512," +
            "\"controlFlags\":1027,\"instructionLimit\":0,\"memoryWords\":[],\"devices\":{\"media\":[]}}";
        await using var f = new Fixture(); await f.StartAsync(job);
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"),
            "full", MachineModel: model, InstructionLimit: 1));
        await f.UntilAsync("completed");
        await f.Host.SendAsync(new WorkerCommand("snapshot"));
        var state = Fixture.Data(await f.UntilAsync("machineRegisters"));
        Assert.AreEqual("Hardware", state.GetProperty("executionModel").GetString());
    }

    [TestMethod]
    public async Task NativeOsColdBootAcceptsUploadedDubAsCardDeck()
    {
        string machine = "{\"executionModel\":\"functional\",\"nativeOs\":\"dubna\"," +
            "\"drum25\":false,\"memoryConfiguration\":\"dubna128k\",\"entryAddress\":512," +
            "\"controlFlags\":1027,\"instructionLimit\":0,\"memoryWords\":[],\"devices\":{\"media\":[]}}";
        string deck = "*NAME TEST\n*FORTRAN\n      STOP\n      END\n*EXECUTE\n*END FILE\n";
        await using var f = new Fixture();
        await f.StartAsync(machine);
        await File.WriteAllTextAsync(Path.Combine(f.DirectoryPath, "machine.json"), machine);
        await File.WriteAllTextAsync(Path.Combine(f.DirectoryPath, "job.dub"), deck);
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"),
            "full", MachineModel: "os-boot", InstructionLimit: 1));
        await f.UntilAsync("completed");
        await f.Host.SendAsync(new WorkerCommand("snapshot"));
        var state = Fixture.Data(await f.UntilAsync("machineRegisters"));
        Assert.AreEqual("Functional", state.GetProperty("executionModel").GetString());
        using var merged = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(f.DirectoryPath, "job.dub")));
        var card = merged.RootElement.GetProperty("devices").GetProperty("media").EnumerateArray()
            .Single(entry => entry.GetProperty("kind").GetString() == "card");
        string staged = card.GetProperty("file").GetString()!;
        StringAssert.StartsWith(staged, "media-");
        Assert.AreEqual(deck, await File.ReadAllTextAsync(Path.Combine(f.DirectoryPath, staged)));
    }

    [TestMethod]
    public async Task NativeOsLiveSubmissionAcceptsDubDecksWithoutReboot()
    {
        var catalog = new ExampleCatalog();
        Assert.IsTrue(catalog.TryGetPath("machines/native-dubna-media.json", out string machinePath));
        Assert.IsTrue(catalog.TryGetPath("decks/hello.dub", out string deckPath));
        byte[] deckBytes = await File.ReadAllBytesAsync(deckPath);
        await using var f = new Fixture();
        Directory.CreateDirectory(f.DirectoryPath);
        byte[] staged = await WebExampleAssets.StageAsync(
            await File.ReadAllBytesAsync(machinePath), machinePath, catalog.Root, f.DirectoryPath);
        await f.StartAsync(Encoding.UTF8.GetString(staged));
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"),
            "full", "max", 100_000_000, MachineModel: "os-boot", KeepOsReady: true));
        var booted = Fixture.Data(await f.UntilAsync("completed"));
        Assert.IsTrue(booted.GetProperty("success").GetBoolean(), booted.ToString());
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Completed");
        Assert.AreEqual(1, Regex.Matches(f.Output.ToString(), "ПЛАНИРОВЩИК").Count);
        Assert.AreEqual(1, Regex.Matches(f.Output.ToString(), "W23").Count);

        for (int index = 1; index <= 2; index++)
        {
            string media = Path.Combine(f.DirectoryPath, "media-" + Guid.NewGuid().ToString("N") + ".bin");
            await File.WriteAllBytesAsync(media, deckBytes);
            await f.Host.SendAsync(new WorkerCommand("submitJob", media, Text: $"live-{index}.dub"));
            var done = Fixture.Data(await f.UntilAsync("completed"));
            Assert.IsTrue(done.GetProperty("success").GetBoolean(), done.ToString());
            await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Completed");
            Assert.AreEqual(1, Regex.Matches(f.Output.ToString(), "W23").Count,
                "live submission rebooted the guest OS");
            Assert.AreEqual(1, Regex.Matches(f.Output.ToString(), "ПЛАНИРОВЩИК").Count);
        }
        Assert.IsTrue(Regex.Matches(f.Output.ToString(), "HELLO FROM OS DUBNA").Count >= 4, f.Output.ToString());
    }

    [TestMethod]
    [DataRow("buffered")]
    [DataRow("supervisor-functional")]
    public async Task JitFullRunIsAcceptedForBufferedAndSupervisorFunctional(string model)
    {
        await using var f = new Fixture();
        await f.StartAsync("*assem\nvtm 7(2), stop\n*end file\n");
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"),
            "full", "max", 1000, MachineModel: model, Jit: true));
        var completed = Fixture.Data(await f.UntilAsync("completed"));
        Assert.IsTrue(completed.GetProperty("success").GetBoolean());
    }

    [TestMethod]
    public async Task HardwareRunsDubAndCanRestartInDubna()
    {
        await using var f = new Fixture(); await f.StartAsync(TwoInstructions);
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"), "full", MachineModel: "supervisor-hardware"));
        Assert.IsTrue(Fixture.Data(await f.UntilAsync("completed")).GetProperty("success").GetBoolean());
        await f.Host.SendAsync(new WorkerCommand("snapshot"));
        var state = Fixture.Data(await f.UntilAsync("machineRegisters"));
        Assert.AreEqual("Hardware", state.GetProperty("executionModel").GetString());
        Assert.IsTrue(state.GetProperty("buffers").EnumerateArray()
            .Any(buffer => buffer.GetProperty("name").GetString() == "БРЧ"));
        await f.SendAsync("start", "full");
        Assert.IsTrue(Fixture.Data(await f.UntilAsync("completed")).GetProperty("success").GetBoolean());
    }

    [TestMethod]
    [DataRow("supervisor-functional", "full")]
    [DataRow("supervisor-hardware", "full")]
    [DataRow("supervisor-functional", "debug")]
    [DataRow("supervisor-hardware", "debug")]
    public async Task StandaloneOwnersExposeRealRegistersAndReachStop(string model, string mode)
    {
        string template = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"machine-template.json"));
        await using var f = new Fixture(); await f.StartAsync(template);
        await f.Host.SendAsync(new WorkerCommand("start",Path.Combine(f.DirectoryPath,"job.dub"),mode,InstructionLimit:10,MachineModel:model));
        if (mode == "debug")
        {
            await f.UntilAsync("state",e=>Fixture.Data(e).GetProperty("status").GetString()=="Paused");
            await f.SendAsync("step");
            await f.UntilAsync("state",e=>Fixture.Data(e).GetProperty("status").GetString()=="Paused");
            await f.SendAsync("resume");
        }
        Assert.IsTrue(Fixture.Data(await f.UntilAsync("completed")).GetProperty("success").GetBoolean());
        await f.Host.SendAsync(new WorkerCommand("snapshot"));
        var state=Fixture.Data(await f.UntilAsync("machineRegisters"));
        Assert.AreEqual(model.EndsWith("hardware") ? "Hardware" : "Functional",state.GetProperty("executionModel").GetString());
        Assert.AreEqual(model.EndsWith("hardware") ? 4 : 0,state.GetProperty("buffers").EnumerateArray().Count(b=>b.GetProperty("name").GetString()=="БРЧ"));
    }

    [TestMethod]
    [DataRow("dubna")]
    [DataRow("buffered")]
    [DataRow("supervisor-functional")]
    [DataRow("supervisor-hardware")]
    public async Task RunningSnapshotsAreLimitedToOnePerSecondButPauseAndStepAreImmediate(string model)
    {
        string job = "*assem\nuj 1000\n*end file\n";
        if (model == "supervisor-hardware")
        {
            var native = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(
                Path.Combine(AppContext.BaseDirectory, "machine-template.json")))!;
            native["entryAddress"] = 8;
            native["timing"]!["controlDurationsNs"]!["Uj"] = 300;
            native["memoryWords"] = JsonSerializer.SerializeToNode(new[] { new { address = 8,
                raw50 = Besm6.Architecture.Memory.MemoryWord50.Form(new(Asm("uj 10, uj 10")), false, false).RawValue } });
            job = native.ToJsonString();
        }
        await using var f = new Fixture(); await f.StartAsync(job);
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"), "debug",
            InstructionLimit: 0, MachineModel: model));
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
        await f.SendAsync("resume");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Running");
        await Task.Delay(1100);
        int before = f.EventCounts.GetValueOrDefault("registers");
        for (int request = 0; request < 12; request++)
        {
            await f.Host.SendAsync(new WorkerCommand("snapshot"));
            // Device acknowledgements still arrive for throttled requests.
            await f.UntilAsync("storage");
        }
        Assert.AreEqual(before + 1, f.EventCounts.GetValueOrDefault("registers"));
        Assert.AreEqual(before + 1, f.EventCounts.GetValueOrDefault("machineRegisters"));
        Assert.AreEqual(before + 1, f.EventCounts.GetValueOrDefault("memory"));
        await Task.Delay(1100);
        await f.Host.SendAsync(new WorkerCommand("snapshot"));
        await f.UntilAsync("storage");
        Assert.AreEqual(before + 2, f.EventCounts.GetValueOrDefault("registers"));
        await f.SendAsync("pause");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
        Assert.AreEqual(before + 3, f.EventCounts.GetValueOrDefault("registers"));
        await f.SendAsync("step");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
        Assert.AreEqual(before + 4, f.EventCounts.GetValueOrDefault("registers"));
        await f.SendAsync("stop");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Halted");
        Assert.AreEqual(before + 5, f.EventCounts.GetValueOrDefault("registers"));
    }

    [TestMethod]
    public async Task ManualSnapshotBypassesBackgroundRefreshBudgetButKeepsItsOwnLimit()
    {
        string job = "*assem\nuj 1000\n*end file\n";
        await using var f = new Fixture(); await f.StartAsync(job);
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"), "debug",
            InstructionLimit: 0, MachineModel: "dubna"));
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
        await f.SendAsync("resume");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Running");
        await Task.Delay(1100);
        int before = f.EventCounts.GetValueOrDefault("registers");
        await f.Host.SendAsync(new WorkerCommand("snapshot"));
        await f.UntilAsync("storage");
        Assert.AreEqual(before + 1, f.EventCounts.GetValueOrDefault("registers"));
        await f.Host.SendAsync(new WorkerCommand("snapshot", ForceSnapshot: true));
        await f.UntilAsync("storage");
        Assert.AreEqual(before + 2, f.EventCounts.GetValueOrDefault("registers"));
        await f.Host.SendAsync(new WorkerCommand("snapshot", ForceSnapshot: true));
        await f.UntilAsync("storage");
        Assert.AreEqual(before + 2, f.EventCounts.GetValueOrDefault("registers"));
        await f.SendAsync("stop");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Halted");
    }

    [TestMethod]
    public async Task MemoryDecodeIsOnlyIncludedWhenRequested()
    {
        await using var f = new Fixture(); await f.StartAsync(TwoInstructions);
        await f.SendAsync("start"); await f.UntilAsync("state",e=>Fixture.Data(e).GetProperty("status").GetString()=="Paused");
        await f.Host.SendAsync(new WorkerCommand("snapshot",MemoryAddress:512,MemoryCount:1,DecodeMemory:true));
        Assert.IsTrue(Fixture.Data(await f.UntilAsync("memory")).GetProperty("words")[0].GetProperty("disassembly").GetString()!.Contains("atx"));
        await f.Host.SendAsync(new WorkerCommand("snapshot",MemoryAddress:512,MemoryCount:1,DecodeMemory:false));
        Assert.AreEqual(JsonValueKind.Null,Fixture.Data(await f.UntilAsync("memory")).GetProperty("words")[0].GetProperty("disassembly").ValueKind);
    }

    [TestMethod]
    [DataRow("terminal")]
    [DataRow("teletype")]
    public async Task GuestInputWaitsForHostAndCanBeCancelled(string target)
    {
        await using var f = new Fixture();
        string job = Raw([Asm("*71 1002"), Asm("stop"), (6UL << 39) | (515UL << 24) | 515UL, 0UL]);
        await f.StartAsync(job); await f.SendAsync("start", "full");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "WaitingInput");
        await f.SendAsync("pause");
        await f.UntilAsync("commandError");
        await f.Host.SendAsync(new WorkerCommand("input", Text: "AB", InputTarget: target));
        Assert.IsTrue(Fixture.Data(await f.UntilAsync("completed")).GetProperty("success").GetBoolean());
        await f.Host.SendAsync(new WorkerCommand("snapshot", MemoryAddress: 515, MemoryCount: 1));
        Assert.AreEqual("414200000000", Fixture.Data(await f.UntilAsync("memory")).GetProperty("words")[0].GetProperty("hex").GetString());
        await f.SendAsync("start", "full");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "WaitingInput");
        await f.SendAsync("reset");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Idle");
        await f.SendAsync("start", "full");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "WaitingInput");
        await f.SendAsync("stop");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Halted");
    }

    [TestMethod]
    [DataRow("Tape")]
    [DataRow("Disk")]
    public async Task UploadedImageIsUsedByGuestE70AndCanBeInspected(string kind)
    {
        await using var f = new Fixture();
        string job = Raw([Asm("*70 1002"), Asm("stop"), (1UL << 39) | (2UL << 30) | (25UL << 12)]);
        await f.StartAsync(job);
        string id = Guid.NewGuid().ToString("N");
        var bytes = new byte[6144]; new byte[] {0x12,0x34,0x56,0x78,0x9A,0xBC}.CopyTo(bytes, 0);
        await File.WriteAllBytesAsync(Path.Combine(f.DirectoryPath, "media-" + id + ".bin"), bytes);
        await f.Host.SendAsync(new WorkerCommand("mount", MediaId: "upload:" + id, Kind: kind, Unit: 25));
        await f.UntilAsync("storage");
        await f.SendAsync("start", "full");
        Assert.IsTrue(Fixture.Data(await f.UntilAsync("completed")).GetProperty("success").GetBoolean());
        await f.Host.SendAsync(new WorkerCommand("snapshot", MemoryAddress: 2048, MemoryCount: 1));
        Assert.AreEqual("123456789ABC", Fixture.Data(await f.UntilAsync("memory")).GetProperty("words")[0].GetProperty("hex").GetString());
        await f.Host.SendAsync(new WorkerCommand("readMedia", MediaId: "mounted:" + kind + ":25", MediaCount: 1));
        var view = Fixture.Data(await f.UntilAsync("mediaView"));
        Assert.AreEqual("123456789ABC", view.GetProperty("words")[0].GetProperty("hex").GetString());
        Assert.IsTrue(view.GetProperty("words")[0].GetProperty("disassembly").GetString()!.Length > 0);
        await f.Host.SendAsync(new WorkerCommand("mediaToMemory", MediaId: "mounted:" + kind + ":25", MediaCount: 1, MemoryAddress: 3000));
        Assert.AreEqual("123456789ABC", Fixture.Data(await f.UntilAsync("memory")).GetProperty("words")[0].GetProperty("hex").GetString());
        await f.UntilAsync("mediaView");
        await f.Host.SendAsync(new WorkerCommand("unmount", Kind: kind, Unit: 25));
        var storage = Fixture.Data(await f.UntilAsync("storage"));
        Assert.IsFalse(storage.GetProperty("mounts").EnumerateArray().Any(m => m.GetProperty("unit").GetString() == "31"));
    }

    [TestMethod]
    public async Task MediaRequestsCannotMutateRunningMachineOrEscapeSession()
    {
        await using var f = new Fixture();
        await f.StartAsync("*assem\nuj 1000\n*end file\n");
        await f.SendAsync("start", "full", limit: 1_000_000_000);
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Running");
        await f.Host.SendAsync(new WorkerCommand("readMedia", MediaId: "builtin:monsys.9"));
        Assert.IsTrue(Fixture.Data(await f.UntilAsync("commandError")).GetProperty("message").GetString()!.Contains("Pause"));
        await f.SendAsync("pause");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
        await f.Host.SendAsync(new WorkerCommand("mount", MediaId: "upload:../job.dub"));
        await f.UntilAsync("commandError");
        await f.SendAsync("resume");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Running");
        await f.SendAsync("stop");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Halted");
    }

    private static ulong Asm(string text) => new Besm6.Assembler.Assembly.MadlenAssembler()
        .AssembleWord(text.Contains(',') ? text : text + ", atx");
    private static string Raw(IEnumerable<ulong> words, int address = 512) => "*trans-main:" + Convert.ToString(address, 8) + "\n"
        + string.Join('\n', words.Select(w => "`" + Convert.ToString((long)w, 8).PadLeft(16, '0'))) + "\n*end file\n";
    private static IEnumerable<ulong> Bytes(string text)
    {
        byte[] bytes = System.Text.Encoding.Latin1.GetBytes(text + '\0');
        for (int i = 0; i < bytes.Length; i += 6)
        {
            ulong word = 0;
            for (int j = 0; j < 6; j++) word = (word << 8) | (i + j < bytes.Length ? bytes[i + j] : 0UL);
            yield return word;
        }
    }

    [TestMethod]
    public async Task DebugStepAndFullRunComplete()
    {
        await using var f = new Fixture();
        await f.StartAsync(TwoInstructions);
        await f.SendAsync("start");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
        await f.SendAsync("step");
        var registers = await f.UntilAsync("registers");
        Assert.AreEqual(1L, Fixture.Data(registers).GetProperty("instructions").GetInt64());
        Assert.AreEqual(1UL, Fixture.Data(registers).GetProperty("ticks").GetUInt64());
        await f.SendAsync("resume");
        var done = await f.UntilAsync("completed");
        Assert.IsTrue(Fixture.Data(done).GetProperty("success").GetBoolean());
        await f.SendAsync("start", "full");
        done = await f.UntilAsync("completed");
        Assert.IsTrue(Fixture.Data(done).GetProperty("stopped").GetBoolean());
    }

    [TestMethod]
    public async Task InvalidJobFailsAndWorkerAcceptsNextStart()
    {
        await using var f = new Fixture();
        await f.StartAsync("`9999\n");
        await f.SendAsync("start");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Failed", allowError: true);
        await File.WriteAllTextAsync(Path.Combine(f.DirectoryPath, "job.dub"), TwoInstructions);
        await f.SendAsync("start", "full");
        var done = await f.UntilAsync("completed");
        Assert.IsTrue(Fixture.Data(done).GetProperty("success").GetBoolean());
    }

    [TestMethod]
    public async Task TwoWorkersHaveIndependentState()
    {
        await using var first = new Fixture();
        await using var second = new Fixture();
        await Task.WhenAll(first.StartAsync(TwoInstructions), second.StartAsync("*assem\nstop\n*end file\n"));
        await Task.WhenAll(first.SendAsync("start"), second.SendAsync("start"));
        await Task.WhenAll(first.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused"),
            second.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused"));
        await first.SendAsync("step");
        var firstRegs = await first.UntilAsync("registers");
        await second.Host.SendAsync(new WorkerCommand("snapshot"));
        var secondRegs = await second.UntilAsync("registers");
        Assert.AreEqual(1L, Fixture.Data(firstRegs).GetProperty("instructions").GetInt64());
        Assert.AreEqual(0L, Fixture.Data(secondRegs).GetProperty("instructions").GetInt64());
    }

    [TestMethod]
    public async Task OutputArrivesBeforeCompletion()
    {
        const string job = "*trans-main:1000\n`0064100200000000\n`0330000000000000\n`0000100400000000\n`0000000040000000\n`1324117200000000\n*execute\n*end file\n";
        await using var f = new Fixture();
        await f.StartAsync(job);
        await f.SendAsync("start", "full", 20_000_000);
        var output = await f.UntilAsync("output");
        StringAssert.Contains(Fixture.Data(output).GetProperty("text").GetString() ?? "", "HI");
        var done = await f.UntilAsync("completed");
        Assert.IsTrue(Fixture.Data(done).GetProperty("success").GetBoolean());
    }

    [TestMethod]
    [DataRow("full")]
    [DataRow("debug")]
    public async Task InstructionLimitReportsReason(string mode)
    {
        await using var f = new Fixture();
        await f.StartAsync("*assem\nuj 1000\n*end file\n");
        await f.SendAsync("start", mode, limit: 10);
        if (mode == "debug")
        {
            await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
            await f.SendAsync("resume");
        }
        var done = Fixture.Data(await f.UntilAsync("completed"));
        Assert.IsTrue(done.GetProperty("limitExceeded").GetBoolean());
        Assert.AreEqual(10L, done.GetProperty("instructions").GetInt64());
        Assert.IsFalse(string.IsNullOrWhiteSpace(done.GetProperty("errorMessage").GetString()));
    }

    [TestMethod]
    [DataRow("full")]
    [DataRow("debug")]
    public async Task HostedSupervisorRunsDubWithoutChangingSelectedProcessor(string mode)
    {
        await using var f = new Fixture(); await f.StartAsync(TwoInstructions);
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"), mode,
            InstructionLimit: 0, MachineModel: "supervisor-functional"));
        if (mode == "debug")
        {
            await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
            await f.SendAsync("step");
            await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
            await f.Host.SendAsync(new WorkerCommand("snapshot"));
            Assert.AreEqual(1L, Fixture.Data(await f.UntilAsync("registers")).GetProperty("instructions").GetInt64());
            await f.SendAsync("resume");
        }
        Assert.IsTrue(Fixture.Data(await f.UntilAsync("completed")).GetProperty("success").GetBoolean());
        await f.Host.SendAsync(new WorkerCommand("snapshot"));
        var state = Fixture.Data(await f.UntilAsync("machineRegisters"));
        Assert.AreEqual("Supervisor", state.GetProperty("processorProfile").GetString());
        Assert.AreEqual("HostedDubna", state.GetProperty("serviceRuntime").GetString());
        Assert.AreEqual("Mapped", state.GetProperty("memoryModel").GetString());
        Assert.IsFalse(state.GetProperty("buffers").EnumerateArray().Any(buffer => buffer.GetProperty("name").GetString() == "БРЧ"));
    }

    [TestMethod]
    [DataRow("dubna")]
    [DataRow("buffered")]
    [DataRow("supervisor-functional")]
    [DataRow("supervisor-hardware")]
    public async Task ZeroInstructionLimitRunsToStop(string model)
    {
        string job = model.StartsWith("supervisor-")
            ? await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "machine-template.json"))
            : TwoInstructions;
        await using var f = new Fixture();
        await f.StartAsync(job);
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"), "full",
            InstructionLimit: 0, MachineModel: model));
        var done = Fixture.Data(await f.UntilAsync("completed"));
        Assert.IsTrue(done.GetProperty("success").GetBoolean());
        Assert.IsFalse(done.GetProperty("limitExceeded").GetBoolean());
        Assert.IsTrue(done.GetProperty("instructions").GetInt64() > 0);
    }

    [TestMethod]
    public async Task ZeroInstructionLimitStillAllowsStoppingInfiniteJob()
    {
        await using var f = new Fixture();
        await f.StartAsync("*assem\nuj 1000\n*end file\n");
        await f.SendAsync("start", "full", limit: 0);
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Running");
        await f.SendAsync("stop");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Halted");
    }

    [TestMethod]
    public async Task DebugPauseResumeAndStop()
    {
        await using var f = new Fixture();
        await f.StartAsync("*assem\nuj 1000\n*end file\n");
        await f.SendAsync("start", limit: 1_000_000);
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
        await f.SendAsync("resume");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Running");
        await f.SendAsync("pause");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
        await f.SendAsync("step");
        await f.UntilAsync("registers");
        await f.SendAsync("stop");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Halted");
    }

    [TestMethod]
    [DataRow("full", false)]
    [DataRow("full", true)]
    [DataRow("debug", false)]
    [DataRow("debug", true)]
    public async Task GuestClockAccumulatesAcrossExecutionAndDebugSteps(string mode, bool enabled)
    {
        string[] program = ["*50 70210, atx 102", "vtm 77760(2), ntr 6", "vtm 60000(1), utc",
            "ntr 6, vlm 4(1)", "vlm 3(2), *50 70077", "atx 100, *50 70210", "atx 101, stop"];
        await using var f = new Fixture();
        await f.StartAsync(Raw(program.Select(Asm), 1));
        await f.SendAsync("start", mode, 1_000_000, guestClock: enabled);
        if (mode == "debug")
        {
            await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
            await f.SendAsync("step");
            await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
            await f.SendAsync("resume");
        }
        await f.UntilAsync("completed");
        await f.Host.SendAsync(new WorkerCommand("snapshot", MemoryAddress: 64, MemoryCount: 3));
        var words = Fixture.Data(await f.UntilAsync("memory")).GetProperty("words");
        string expected = enabled ? Besm6.Architecture.Numerics.Word48.FromDouble(.04).Value.ToString("X12") : "000000000000";
        Assert.AreEqual(expected, words[0].GetProperty("hex").GetString());
        Assert.AreEqual(expected, words[1].GetProperty("hex").GetString());
    }

    [TestMethod]
    [DataRow("watanabe")]
    [DataRow("tektronix")]
    [DataRow("calcomp")]
    public async Task PlotterDeviceOutputReachesHost(string type)
    {
        string data = type == "watanabe" ? "M0,0\nD100,100\n" : "XY";
        string job = type == "calcomp"
            ? Raw([Asm("xta 1002, *57 2"), Asm("stop"), 10UL])
            : Raw(new[] { Asm("xta 1002, *61 77777"), Asm("stop"), 515UL | (type == "tektronix" ? 0x300UL << 36 : 0UL) }.Concat(Bytes(data)));
        await using var f = new Fixture();
        await f.StartAsync(job);
        await f.SendAsync("start", "full");
        var output = Fixture.Data(await f.UntilAsync("output", e => Fixture.Data(e).GetProperty("channel").GetString() == type));
        Assert.AreEqual(type == "calcomp" ? "\n" : data, output.GetProperty("text").GetString());
        var done = Fixture.Data(await f.UntilAsync("completed"));
        Assert.IsTrue(done.GetProperty("success").GetBoolean());
    }

    [TestMethod]
    public async Task TerminalUsesItsOwnOutputChannel()
    {
        var job = Raw(new[] { Asm("*71 1002"), Asm("stop"), (4UL << 39) | (515UL << 24) }.Concat(Bytes("HI")));
        await using var f = new Fixture();
        await f.StartAsync(job);
        await f.SendAsync("start", "full");
        var output = Fixture.Data(await f.UntilAsync("output"));
        Assert.AreEqual("terminal", output.GetProperty("channel").GetString());
        Assert.AreEqual("HI\n", output.GetProperty("text").GetString());
        Assert.IsTrue(Fixture.Data(await f.UntilAsync("completed")).GetProperty("success").GetBoolean());
    }

    [TestMethod]
    public async Task PunchOutputIsFlushedAndCanBeProducedAgain()
    {
        var job = Raw(new[] { Asm("*71 1002"), Asm("stop"), (1UL << 39) | (515UL << 24) | 538UL }
            .Concat(Enumerable.Range(0, 24).Select(i => (ulong)i * 7)));
        await using var f = new Fixture();
        await f.StartAsync(job);
        string? previous = null;
        for (int run = 0; run < 2; run++)
        {
            await f.SendAsync("start", "full");
            var output = Fixture.Data(await f.UntilAsync("output", e => Fixture.Data(e).GetProperty("channel").GetString() == "punch"));
            string text = output.GetProperty("text").GetString() ?? "";
            Assert.IsTrue(text.Length > 0);
            if (previous is not null) Assert.AreEqual(previous, text);
            previous = text;
            Assert.IsTrue(Fixture.Data(await f.UntilAsync("completed")).GetProperty("success").GetBoolean());
        }
    }

    [TestMethod]
    [DataRow("full")]
    [DataRow("debug")]
    public async Task StatisticsAreOptionalAndCountTheSameInstructions(string mode)
    {
        await using var f = new Fixture();
        await f.StartAsync(TwoInstructions);
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"), mode,
            Statistics: true));
        if (mode == "debug")
        {
            await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
            await f.SendAsync("resume");
        }
        var statistics = Fixture.Data(await f.UntilAsync("statistics"));
        var completed = Fixture.Data(await f.UntilAsync("completed"));
        Assert.AreEqual(completed.GetProperty("instructions").GetInt64(), statistics.GetProperty("completedInstructions").GetInt64());
        Assert.IsTrue(statistics.GetProperty("elapsedSeconds").GetDouble() > 0);
        Assert.IsTrue(statistics.GetProperty("modelCycles").GetInt64() > 0);
    }

    [TestMethod]
    public async Task JitRunsFullAcrossSupportedModelsAndRejectsDebug()
    {
        await using var f = new Fixture();
        await f.StartAsync(TwoInstructions);
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"),
            "full", MachineModel: "dubna", Jit: true));
        Assert.IsTrue(Fixture.Data(await f.UntilAsync("completed")).GetProperty("success").GetBoolean());

        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"),
            "full", MachineModel: "supervisor-functional", Jit: true));
        Assert.IsTrue(Fixture.Data(await f.UntilAsync("completed")).GetProperty("success").GetBoolean());

        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"),
            "debug", MachineModel: "dubna", Jit: true));
        var debugRejected = await f.UntilAsync("error", allowError: true);
        StringAssert.Contains(Fixture.Data(debugRejected).GetProperty("message").GetString(), "JIT");
    }

    [TestMethod]
    [DataRow("full")]
    [DataRow("debug")]
    public async Task ResetClearsTheMachineAndPreservesTheUploadedJob(string mode)
    {
        await using var f = new Fixture();
        await f.StartAsync("*assem\nuj 1000\n*end file\n");
        await f.SendAsync("start", mode, limit: 1_000_000_000);
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == (mode == "full" ? "Running" : "Paused"));
        await f.SendAsync("reset");
        await f.UntilAsync("reset");
        var registers = Fixture.Data(await f.UntilAsync("registers"));
        Assert.AreEqual(0L, registers.GetProperty("instructions").GetInt64());
        Assert.AreEqual("000000000000", registers.GetProperty("a").GetString());
        var memory = Fixture.Data(await f.UntilAsync("memory"));
        Assert.IsTrue(memory.GetProperty("words").EnumerateArray().All(w => w.GetProperty("hex").GetString() == "000000000000"));
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Idle");
        Assert.IsTrue(File.Exists(Path.Combine(f.DirectoryPath, "job.dub")));
        await f.SendAsync("start", "debug");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
    }

    [TestMethod]
    public async Task HostedProfileAdvertisesLoaderPeripherals()
    {
        await using var f = new Fixture();
        await f.StartAsync(TwoInstructions);
        await f.SendAsync("start");
        var profile = Fixture.Data(await f.UntilAsync("peripherals"));
        Assert.AreEqual("dubna", profile.GetProperty("profile").GetString());
        var printers = profile.GetProperty("printers").EnumerateArray().ToArray();
        Assert.AreEqual(1, printers.Length);
        Assert.AreEqual("adpu", printers[0].GetProperty("kind").GetString());
        Assert.AreEqual(0, printers[0].GetProperty("unit").GetInt32());
        Assert.AreEqual("print", printers[0].GetProperty("channel").GetString());
        CollectionAssert.AreEqual(new[] { 0 }, profile.GetProperty("cardPunches").EnumerateArray().Select(x => x.GetInt32()).ToArray());
        CollectionAssert.AreEqual(new[] { "watanabe", "calcomp", "tektronix" },
            profile.GetProperty("plotterTypes").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.IsTrue(profile.GetProperty("hostedTerminal").GetBoolean());
        Assert.IsTrue(profile.GetProperty("teletype").GetBoolean());
        Assert.IsTrue(profile.GetProperty("hostedStorage").GetBoolean());
        Assert.IsFalse(profile.GetProperty("standaloneStorage").GetBoolean());
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Paused");
        await f.SendAsync("stop");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Halted");
    }

    [TestMethod]
    public async Task StandaloneProfileAdvertisesConfiguredPeripheralsAndReadsMountedDisk()
    {
        const int zoneWords = Besm6.Runtime.SupervisorIoController.ZoneWords;
        await using var f = new Fixture();
        Directory.CreateDirectory(f.DirectoryPath);
        string mediaName = "media-" + Guid.NewGuid().ToString("N") + ".bin";
        byte[] bytes = new byte[zoneWords * 8];
        for (int index = 0; index < zoneWords; index++)
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(index * 8, 8),
                (2UL << 48) | (index == 0 ? 0x123456789ABCUL : 0UL));
        await File.WriteAllBytesAsync(Path.Combine(f.DirectoryPath, mediaName), bytes);
        string machine = "{\"executionModel\":\"functional\",\"memoryConfiguration\":\"classical32k\"," +
            "\"entryAddress\":8,\"controlFlags\":1027,\"instructionLimit\":10,\"memoryWords\":[]," +
            "\"devices\":{\"printers\":[0],\"esPrinters\":[1],\"cardPunches\":[0],\"paperTapePunches\":[1]," +
            "\"plotter\":true,\"serialTerminals\":[1,2],\"consoles\":[0,1]," +
            "\"scratchDrums\":[0],\"scratchDisks\":[{\"unit\":2,\"volume\":2052}]," +
            "\"media\":[{\"role\":\"disk0\",\"kind\":\"disk\",\"unit\":0,\"volumeId\":0," +
            "\"file\":\"" + mediaName + "\",\"sha256\":\"\",\"readOnly\":true,\"allowUnwritten\":true}]}}";
        await f.StartAsync(machine);
        await f.Host.SendAsync(new WorkerCommand("start", Path.Combine(f.DirectoryPath, "job.dub"),
            "debug", "max", 10, MachineModel: "supervisor-functional"));
        var profile = Fixture.Data(await f.UntilAsync("peripherals"));
        var printers = profile.GetProperty("printers").EnumerateArray().ToArray();
        Assert.IsTrue(printers.Any(p => p.GetProperty("kind").GetString() == "adpu" && p.GetProperty("unit").GetInt32() == 0
            && p.GetProperty("channel").GetString() == "print"));
        Assert.IsTrue(printers.Any(p => p.GetProperty("kind").GetString() == "es" && p.GetProperty("unit").GetInt32() == 1
            && p.GetProperty("channel").GetString() == "esprint:1"));
        CollectionAssert.AreEqual(new[] { 0 }, profile.GetProperty("cardPunches").EnumerateArray().Select(x => x.GetInt32()).ToArray());
        CollectionAssert.AreEqual(new[] { 1 }, profile.GetProperty("paperTapePunches").EnumerateArray().Select(x => x.GetInt32()).ToArray());
        CollectionAssert.AreEqual(new[] { "clc" }, profile.GetProperty("plotterTypes").EnumerateArray().Select(x => x.GetString()).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1 }, profile.GetProperty("consoles").EnumerateArray().Select(x => x.GetInt32()).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 2 }, profile.GetProperty("serialTerminals").EnumerateArray().Select(x => x.GetInt32()).ToArray());
        Assert.IsFalse(profile.GetProperty("hostedTerminal").GetBoolean());
        Assert.IsTrue(profile.GetProperty("standaloneStorage").GetBoolean());
        var storage = Fixture.Data(await f.UntilAsync("storage"));
        var mounts = storage.GetProperty("mounts").EnumerateArray().Select(m => (m.GetProperty("kind").GetString(), m.GetProperty("unit").GetString())).ToArray();
        CollectionAssert.Contains(mounts, ("Disk", "0"));
        CollectionAssert.Contains(mounts, ("Disk", "2"));
        CollectionAssert.Contains(mounts, ("Drum", "0"));
        await f.Host.SendAsync(new WorkerCommand("readMedia", MediaId: "mounted:Disk:0", MediaOffset: 0, MediaCount: 1));
        var view = Fixture.Data(await f.UntilAsync("mediaView"));
        Assert.AreEqual("123456789ABC", view.GetProperty("words")[0].GetProperty("hex").GetString());
        await f.SendAsync("stop");
        await f.UntilAsync("state", e => Fixture.Data(e).GetProperty("status").GetString() == "Halted");
    }
}
