using System.Text;
using System.Text.Json;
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
    public void PresetAcceptsExplicitJitSelection()
    {
        var json = Encoding.UTF8.GetBytes("{\"kind\":\"web-job\",\"example\":\"fortran.dub\",\"jit\":true}");
        var job = WebJobPreset.Resolve(json, true, new ExampleCatalog());
        Assert.AreEqual(true, job.Options.Jit);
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
    [DataRow("dubna", "functional")]
    [DataRow("dispak", "functional")]
    [DataRow("dubna", "hardware")]
    public void MachineImageWithNativeOsSelectsTheColdBootModel(string nativeOs, string execution)
    {
        byte[] json = Encoding.UTF8.GetBytes(
            "{\"executionModel\":\"" + execution + "\",\"nativeOs\":\"" + nativeOs + "\"}");
        var job = WebJobPreset.Resolve(json, true, new ExampleCatalog());
        CollectionAssert.AreEqual(json, job.Content);
        Assert.AreEqual("os-boot", job.Options.MachineModel);
    }

    [TestMethod]
    public void NativeOsWorkerResolvesSelectedExecutionModel()
    {
        Assert.AreEqual(Besm6.Runtime.Machine.MachineExecutionModel.Hardware,
            Besm6.AspNetCore.Web.Worker.WorkerSession.ResolveNativeOsExecutionModel("supervisor-hardware",
                new Besm6.Runtime.Loading.MachineJobConfiguration { ExecutionModel = "functional" }));
        Assert.AreEqual(Besm6.Runtime.Machine.MachineExecutionModel.Hardware,
            Besm6.AspNetCore.Web.Worker.WorkerSession.ResolveNativeOsExecutionModel("native",
                new Besm6.Runtime.Loading.MachineJobConfiguration { ExecutionModel = "functional" }));
        Assert.AreEqual(Besm6.Runtime.Machine.MachineExecutionModel.Hardware,
            Besm6.AspNetCore.Web.Worker.WorkerSession.ResolveNativeOsExecutionModel("os-boot",
                new Besm6.Runtime.Loading.MachineJobConfiguration { ExecutionModel = "hardware" }));
        Assert.AreEqual(Besm6.Runtime.Machine.MachineExecutionModel.Functional,
            Besm6.AspNetCore.Web.Worker.WorkerSession.ResolveNativeOsExecutionModel("os-boot",
                new Besm6.Runtime.Loading.MachineJobConfiguration { ExecutionModel = "functional" }));
    }

    [TestMethod]
    public async Task NativeOsCardDeckReplacesBundledCardMediaAndResolvesColdBootModel()
    {
        var catalog = new ExampleCatalog();
        Assert.IsTrue(catalog.TryGetPath("machines/native-dubna-card.json", out string example));
        string session = Path.Combine(Path.GetTempPath(), "besm6-web-deck", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        try
        {
            byte[] staged = await WebExampleAssets.StageAsync(
                await File.ReadAllBytesAsync(example), example, catalog.Root, session);
            byte[] deck = Encoding.UTF8.GetBytes("*NAME USER\n*FORTRAN\n      STOP\n      END\n*EXECUTE\n*END FILE\n");
            byte[] merged = await WebExampleAssets.AttachCardDeckAsync(staged, deck, session);
            using var document = JsonDocument.Parse(merged);
            Assert.AreEqual("dubna", document.RootElement.GetProperty("nativeOs").GetString());
            var media = document.RootElement.GetProperty("devices").GetProperty("media")
                .EnumerateArray().Select(entry => entry.Clone()).ToArray();
            var cards = media.Where(entry => entry.GetProperty("kind").GetString() == "card").ToArray();
            Assert.AreEqual(1, cards.Length);
            Assert.AreEqual("card-deck-hello", cards[0].GetProperty("role").GetString());
            string stagedDeck = cards[0].GetProperty("file").GetString()!;
            StringAssert.StartsWith(stagedDeck, "media-");
            CollectionAssert.AreEqual(deck, await File.ReadAllBytesAsync(Path.Combine(session, stagedDeck)));
            Assert.AreEqual("", cards[0].GetProperty("sha256").GetString());
            Assert.AreEqual(1, media.Count(entry => entry.GetProperty("role").GetString() == "dd-drum0"));

            byte[] secondDeck = Encoding.UTF8.GetBytes("*NAME SECOND\n*FORTRAN\n      STOP\n      END\n*EXECUTE\n*END FILE\n");
            byte[] mergedTwice = await WebExampleAssets.AttachCardDeckAsync(merged, secondDeck, session);
            using var second = JsonDocument.Parse(mergedTwice);
            var secondCards = second.RootElement.GetProperty("devices").GetProperty("media").EnumerateArray()
                .Where(entry => entry.GetProperty("kind").GetString() == "card").ToArray();
            Assert.AreEqual(1, secondCards.Length);
            CollectionAssert.AreEqual(secondDeck, await File.ReadAllBytesAsync(
                Path.Combine(session, secondCards[0].GetProperty("file").GetString()!)));

            var job = WebJobPreset.Resolve(mergedTwice, true, catalog);
            Assert.AreEqual("json", job.Options.Format);
            Assert.AreEqual("os-boot", job.Options.MachineModel);
            CollectionAssert.AreEqual(mergedTwice, job.Content);
        }
        finally { Directory.Delete(session, recursive: true); }
    }

    [TestMethod]
    public async Task NativeOsCardDeckCanBeAttachedToMediaOnlyDubnaConfiguration()
    {
        var catalog = new ExampleCatalog();
        Assert.IsTrue(catalog.TryGetPath("machines/native-dubna-media.json", out string example));
        string session = Path.Combine(Path.GetTempPath(), "besm6-web-deck2", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        try
        {
            byte[] staged = await WebExampleAssets.StageAsync(
                await File.ReadAllBytesAsync(example), example, catalog.Root, session);
            byte[] deck = Encoding.UTF8.GetBytes("*NAME USER\n*FORTRAN\n      STOP\n      END\n*EXECUTE\n*END FILE\n");
            byte[] merged = await WebExampleAssets.AttachCardDeckAsync(staged, deck, session);
            using var document = JsonDocument.Parse(merged);
            var card = document.RootElement.GetProperty("devices").GetProperty("media").EnumerateArray()
                .Single(entry => entry.GetProperty("kind").GetString() == "card");
            Assert.AreEqual("job-card", card.GetProperty("role").GetString());
            Assert.AreEqual(0, card.GetProperty("unit").GetInt32());
            Assert.AreEqual(true, card.GetProperty("readOnly").GetBoolean());
            CollectionAssert.AreEqual(deck, await File.ReadAllBytesAsync(
                Path.Combine(session, card.GetProperty("file").GetString()!)));
        }
        finally { Directory.Delete(session, recursive: true); }
    }

    [TestMethod]
    public async Task DispakExampleStagesBootImageAndConfiguredMediaAndRejectsCardDeck()
    {
        var catalog = new ExampleCatalog();
        Assert.IsTrue(catalog.TryGetPath("machines/native-dispak.json", out string example));
        string root = Path.Combine(Path.GetTempPath(), "besm6-web-dispak-" + Guid.NewGuid().ToString("N"));
        string session = Path.Combine(root, "session");
        string mediaRoot = Path.Combine(root, "images");
        Directory.CreateDirectory(session);
        Directory.CreateDirectory(mediaRoot);
        try
        {
            byte[] original = await File.ReadAllBytesAsync(example);
            using var originalDoc = JsonDocument.Parse(original);
            foreach (var entry in originalDoc.RootElement.GetProperty("devices").GetProperty("media").EnumerateArray())
            {
                string basename = Path.GetFileName(entry.GetProperty("file").GetString()!);
                await File.WriteAllBytesAsync(Path.Combine(mediaRoot, basename),
                    Encoding.UTF8.GetBytes("image:" + basename));
            }
            byte[] staged = await WebExampleAssets.StageAsync(original, example, catalog.Root, session, mediaRoot);
            using var document = JsonDocument.Parse(staged);
            string bootFile = document.RootElement.GetProperty("bootImage").GetProperty("file").GetString()!;
            StringAssert.StartsWith(bootFile, "media-");
            Assert.AreEqual(await File.ReadAllTextAsync(Path.Combine(catalog.Root, "boot", "boot_dispak.b6")),
                await File.ReadAllTextAsync(Path.Combine(session, bootFile)));
            foreach (var entry in document.RootElement.GetProperty("devices").GetProperty("media").EnumerateArray())
            {
                string stagedFile = entry.GetProperty("file").GetString()!;
                StringAssert.StartsWith(stagedFile, "media-");
                Assert.IsTrue(File.Exists(Path.Combine(session, stagedFile)));
            }
            byte[] media = File.ReadAllBytes(Path.Combine(session,
                document.RootElement.GetProperty("devices").GetProperty("media")[0].GetProperty("file").GetString()!));
            Assert.AreEqual("image:sbor2048.bin", Encoding.UTF8.GetString(media));
            Assert.Throws<ArgumentException>(() =>
                WebExampleAssets.AttachCardDeckAsync(staged, Encoding.UTF8.GetBytes("deck"), session).GetAwaiter().GetResult());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task DispakJobAttachesPaperTapeAndReplacesReaderZero()
    {
        var catalog = new ExampleCatalog();
        Assert.IsTrue(catalog.TryGetPath("machines/native-dispak.json", out string example));
        Assert.IsTrue(catalog.TryGetPath("decks/hello.dub", out string deckPath));
        byte[] original = await File.ReadAllBytesAsync(example);
        Assert.IsTrue(WebExampleAssets.IsDispakConfiguration(original));
        Assert.IsFalse(WebExampleAssets.IsDispakConfiguration(
            Encoding.UTF8.GetBytes("{\"nativeOs\":\"dubna\"}")));
        byte[] deck = await File.ReadAllBytesAsync(deckPath);
        string session = Path.Combine(Path.GetTempPath(), "besm6-web-dispak-job",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        try
        {
            byte[] merged = await WebExampleAssets.AttachDispakJobAsync(original, deck, session);
            using (var document = JsonDocument.Parse(merged))
            {
                var tapes = document.RootElement.GetProperty("devices").GetProperty("paperTapes")
                    .EnumerateArray().ToArray();
                Assert.AreEqual(1, tapes.Length);
                Assert.AreEqual(0, tapes[0].GetProperty("reader").GetInt32());
                string staged = tapes[0].GetProperty("file").GetString()!;
                StringAssert.StartsWith(staged, "media-");
                string stagedPath = Path.Combine(session, staged);
                Assert.IsTrue(File.Exists(stagedPath));
                string text = await File.ReadAllTextAsync(stagedPath);
                StringAssert.StartsWith(text, "ШИФР 419999 ЗС5^\r\nEEВ1А3\r\n\u001D");
                StringAssert.Contains(text, "*NAME HELLO");
                StringAssert.EndsWith(text, "\u001DЕКОНЕЦ\r\n");
                Assert.IsFalse(text.Contains('`'));
                string sha = tapes[0].GetProperty("sha256").GetString()!;
                Assert.AreEqual(64, sha.Length);
                Assert.AreEqual(sha.ToLowerInvariant(),
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        await File.ReadAllBytesAsync(stagedPath))).ToLowerInvariant());
            }

            byte[] secondDeck = Encoding.UTF8.GetBytes(
                "*NAME SECOND\n*FORTRAN\n      STOP\n      END\n*EXECUTE\n*END FILE\n");
            byte[] second = await WebExampleAssets.AttachDispakJobAsync(merged, secondDeck, session);
            using (var document = JsonDocument.Parse(second))
            {
                var tapes = document.RootElement.GetProperty("devices").GetProperty("paperTapes")
                    .EnumerateArray().ToArray();
                Assert.AreEqual(1, tapes.Length);
                Assert.AreEqual(0, tapes[0].GetProperty("reader").GetInt32());
                string text = await File.ReadAllTextAsync(
                    Path.Combine(session, tapes[0].GetProperty("file").GetString()!));
                StringAssert.Contains(text, "*NAME SECOND");
            }
        }
        finally { Directory.Delete(session, recursive: true); }
    }

    [TestMethod]
    public async Task BundledExampleMediaInsideExamplesRootIsStagedForSession()
    {
        var catalog = new ExampleCatalog();
        Assert.IsTrue(catalog.TryGetPath("machines/native-dubna-card.json", out string example));
        byte[] original = await File.ReadAllBytesAsync(example);
        string session = Path.Combine(Path.GetTempPath(), "besm6-web-stage", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        try
        {
            byte[] staged = await WebExampleAssets.StageAsync(original, example, catalog.Root, session);
            using var document = JsonDocument.Parse(staged);
            var media = document.RootElement.GetProperty("devices").GetProperty("media")
                .EnumerateArray().Select(entry => entry.Clone()).ToArray();
            var card = media.Single(entry => entry.GetProperty("kind").GetString() == "card");
            string stagedFile = card.GetProperty("file").GetString()!;
            StringAssert.StartsWith(stagedFile, "media-");
            Assert.IsTrue(File.Exists(Path.Combine(session, stagedFile)));
            Assert.AreEqual(
                await File.ReadAllTextAsync(Path.Combine(catalog.Root, "decks", "hello.dub")),
                await File.ReadAllTextAsync(Path.Combine(session, stagedFile)));
            // OS media outside the examples tree keep their existing basename resolution.
            Assert.AreEqual("../../../os-dubna/BUILD/data/base/dubdrum2.bin",
                media.First(entry => entry.GetProperty("role").GetString() == "dd-drum0")
                    .GetProperty("file").GetString());
        }
        finally { Directory.Delete(session, recursive: true); }
    }
}
