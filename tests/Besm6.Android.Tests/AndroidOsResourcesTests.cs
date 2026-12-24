using System.Text;
using System.Text.Json.Nodes;
using Besm6.Android.Services;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Session.Launch;
using Besm6.Session.Resources;

namespace Besm6.Android.Tests;

[TestClass]
public sealed class AndroidOsResourcesTests
{
    private static string RepoFile(params string[] parts) =>
        Path.Combine([RepositoryPaths.Root, .. parts]);

    [TestMethod]
    public void BuiltInRequiredFilesMatchVerifiedDubnaAndDispakMediaSets()
    {
        CollectionAssert.AreEquivalent(
            new[] { "dubdrum1.bin", "dubdrum2.bin", "disk9.bin", "disk11.bin" },
            AndroidOsResources.BuiltInRequiredFiles(LaunchScenario.OsDubna).ToArray());
        CollectionAssert.AreEquivalent(
            new[]
            {
                "boot_dispak.b6", "sbor2048.bin", "svs2048.bin", "alt2048.bin",
                "krab2063.bin", "sbor2053.bin",
            },
            AndroidOsResources.BuiltInRequiredFiles(LaunchScenario.OsDispak).ToArray());
        CollectionAssert.AreEqual(Array.Empty<string>(),
            AndroidOsResources.BuiltInRequiredFiles(LaunchScenario.HostedDubna).ToArray());
    }

    [TestMethod]
    public async Task StageDubnaBuiltInReusesAliasesAndRewritesConfigToWorkspace()
    {
        string work = TestWorkspace.NewDirectory("android-os-stage");
        try
        {
            string sessionDir = Directory.CreateDirectory(Path.Combine(work, "session")).FullName;
            string images = Directory.CreateDirectory(Path.Combine(work, "images")).FullName;
            WriteImages(images, AndroidOsResources.BuiltInRequiredFiles(LaunchScenario.OsDubna));
            var before = ImageHashes(images);
            string workspaceDir = Path.Combine(sessionDir, "media");
            using var workspace = SessionResourceWorkspace.Open(workspaceDir,
                new SessionResourceWorkspaceOptions
                {
                    MaxStagedInputBytes = 1024 * 1024,
                    AllowedSourceRoots = [images],
                });
            AndroidOsStagingResult result = await AndroidOsMachineConfigStager.StageAsync(
                new AndroidOsStagingRequest(LaunchScenario.OsDubna, images, null,
                    ExecutionSpeed.Max, MachineExecutionModel.Functional, 1024 * 1024),
                sessionDir, workspace);

            Assert.AreEqual("dubna", result.Configuration.NativeOs);
            Assert.AreEqual(6, result.Configuration.Devices!.Media.Count);
            var byRole = result.Configuration.Devices.Media.ToDictionary(media => media.Role, media => media.File);
            foreach (string file in byRole.Values)
            {
                StringAssert.StartsWith(file, "media/media-");
                Assert.IsTrue(File.Exists(Path.Combine(sessionDir, file)), file);
            }
            Assert.AreEqual(byRole["ms-drums-21-22"], byRole["job-drum1"]);
            Assert.AreEqual(byRole["disk0-ms-and-catalogs"], byRole["monsys-disk24"]);
            Assert.AreNotEqual(byRole["ms-drums-21-22"], byRole["disk0-ms-and-catalogs"]);
            Assert.AreEqual(4, result.StagedMedia.Select(entry => entry.Name).Distinct().Count());
            Assert.AreEqual(4, workspace.Entries.Count);
            Assert.AreEqual(workspace.Entries.Sum(entry => entry.Length), workspace.StagedBytes);
            CollectionAssert.AreEquivalent(byRole.Values.Select(file => Path.GetFileName(file)).Distinct().ToArray(),
                result.StagedMedia.Select(entry => entry.Name).ToArray());

            string json = await File.ReadAllTextAsync(result.ConfigurationPath);
            Assert.IsFalse(json.Contains("assetDirectory", StringComparison.OrdinalIgnoreCase), json);
            MachineJobConfiguration reloaded = MachineJobConfiguration.Load(result.ConfigurationPath);
            Assert.AreEqual(sessionDir, reloaded.AssetDirectory);
            Assert.AreEqual("dubna", reloaded.NativeOs);
            Assert.AreEqual(6, reloaded.Devices!.Media.Count);
            AssertImageHashesUnchanged(images, before);
        }
        finally
        {
            DeleteDirectory(work);
        }
    }

    [TestMethod]
    public async Task StageDispakBuiltInCopiesBootImageAndFiveDisks()
    {
        string work = TestWorkspace.NewDirectory("android-os-dispak-stage");
        try
        {
            string sessionDir = Directory.CreateDirectory(Path.Combine(work, "session")).FullName;
            string images = Directory.CreateDirectory(Path.Combine(work, "images")).FullName;
            WriteImages(images, AndroidOsResources.BuiltInRequiredFiles(LaunchScenario.OsDispak));
            string workspaceDir = Path.Combine(sessionDir, "media");
            using var workspace = SessionResourceWorkspace.Open(workspaceDir,
                new SessionResourceWorkspaceOptions
                {
                    MaxStagedInputBytes = 1024 * 1024,
                    AllowedSourceRoots = [images],
                });
            AndroidOsStagingResult result = await AndroidOsMachineConfigStager.StageAsync(
                new AndroidOsStagingRequest(LaunchScenario.OsDispak, images, null,
                    ExecutionSpeed.Max, MachineExecutionModel.Functional, 1024 * 1024),
                sessionDir, workspace);

            Assert.AreEqual("dispak", result.Configuration.NativeOs);
            Assert.AreEqual("CM1", result.Configuration.ReadyMarker);
            StringAssert.StartsWith(result.Configuration.BootImage!.File, "media/media-");
            Assert.IsTrue(File.Exists(Path.Combine(sessionDir, result.Configuration.BootImage.File)));
            Assert.AreEqual(5, result.Configuration.Devices!.Media.Count);
            Assert.AreEqual(2, result.Configuration.Devices.ScratchDrums.Count);
            Assert.AreEqual(6, result.StagedMedia.Select(entry => entry.Name).Distinct().Count());
            Assert.AreEqual(6, workspace.Entries.Count);
            foreach (MachineMediaAttachment media in result.Configuration.Devices.Media)
            {
                StringAssert.StartsWith(media.File, "media/media-");
                Assert.IsTrue(File.Exists(Path.Combine(sessionDir, media.File)));
            }
        }
        finally
        {
            DeleteDirectory(work);
        }
    }

    [TestMethod]
    public async Task StageMissingImagesReportsAllMissingNamesWithoutStaging()
    {
        string work = TestWorkspace.NewDirectory("android-os-missing-stage");
        try
        {
            string sessionDir = Directory.CreateDirectory(Path.Combine(work, "session")).FullName;
            string images = Directory.CreateDirectory(Path.Combine(work, "images")).FullName;
            using var workspace = SessionResourceWorkspace.Open(Path.Combine(sessionDir, "media"),
                new SessionResourceWorkspaceOptions
                {
                    MaxStagedInputBytes = 1024 * 1024,
                    AllowedSourceRoots = [images],
                });
            var error = await Assert.ThrowsAsync<AndroidOsResourceException>(() =>
                AndroidOsMachineConfigStager.StageAsync(
                    new AndroidOsStagingRequest(LaunchScenario.OsDubna, images, null,
                        ExecutionSpeed.Max, MachineExecutionModel.Functional, 1024 * 1024),
                    sessionDir, workspace));
            StringAssert.Contains(error.Message, "dubdrum1.bin");
            StringAssert.Contains(error.Message, "dubdrum2.bin");
            StringAssert.Contains(error.Message, "disk9.bin");
            StringAssert.Contains(error.Message, "disk11.bin");
            StringAssert.Contains(error.Message, "Импортируйте");
            Assert.AreEqual(0, workspace.Entries.Count);
        }
        finally
        {
            DeleteDirectory(work);
        }
    }

    [TestMethod]
    public async Task StageCustomDubnaJsonResolvesBasenamesAndVerifiesSha256()
    {
        string work = TestWorkspace.NewDirectory("android-os-custom-stage");
        try
        {
            string images = Directory.CreateDirectory(Path.Combine(work, "images")).FullName;
            WriteImages(images, AndroidOsResources.BuiltInRequiredFiles(LaunchScenario.OsDubna));
            string configPath = Path.Combine(work, "custom-dubna.json");
            string json = await File.ReadAllTextAsync(RepoFile("examples", "machines", "native-dubna-media.json"));
            await File.WriteAllTextAsync(configPath, json, new UTF8Encoding(false));
            string sessionDir = Directory.CreateDirectory(Path.Combine(work, "session")).FullName;
            using (var workspace = SessionResourceWorkspace.Open(Path.Combine(sessionDir, "media"),
                       new SessionResourceWorkspaceOptions
                       {
                           MaxStagedInputBytes = 1024 * 1024,
                           AllowedSourceRoots = [images],
                       }))
            {
                AndroidOsStagingResult result = await AndroidOsMachineConfigStager.StageAsync(
                    new AndroidOsStagingRequest(LaunchScenario.OsDubna, images, configPath,
                        ExecutionSpeed.Max, MachineExecutionModel.Functional, 1024 * 1024),
                    sessionDir, workspace);
                var byRole = result.Configuration.Devices!.Media.ToDictionary(media => media.Role, media => media.File);
                Assert.AreEqual(byRole["ms-drums-21-22"], byRole["job-drum1"]);
                Assert.AreEqual(byRole["disk0-ms-and-catalogs"], byRole["monsys-disk24"]);
                Assert.AreEqual(4, result.StagedMedia.Select(entry => entry.Name).Distinct().Count());
                Assert.AreEqual(json, await File.ReadAllTextAsync(configPath));
            }

            string badSha = json.Replace("\"sha256\": \"\"", "\"sha256\": \"" + new string('0', 64) + "\"",
                StringComparison.Ordinal);
            Assert.AreNotEqual(json, badSha);
            string badPath = Path.Combine(work, "bad-sha.json");
            await File.WriteAllTextAsync(badPath, badSha, new UTF8Encoding(false));
            string session2 = Directory.CreateDirectory(Path.Combine(work, "session2")).FullName;
            using var workspace2 = SessionResourceWorkspace.Open(Path.Combine(session2, "media"),
                new SessionResourceWorkspaceOptions
                {
                    MaxStagedInputBytes = 1024 * 1024,
                    AllowedSourceRoots = [images],
                });
            var error = await Assert.ThrowsAsync<AndroidOsResourceException>(() =>
                AndroidOsMachineConfigStager.StageAsync(
                    new AndroidOsStagingRequest(LaunchScenario.OsDubna, images, badPath,
                        ExecutionSpeed.Max, MachineExecutionModel.Functional, 1024 * 1024),
                    session2, workspace2));
            StringAssert.Contains(error.Message, "SHA256");
        }
        finally
        {
            DeleteDirectory(work);
        }
    }

    [TestMethod]
    public async Task ImportMachineJsonAcceptsNativeConfigsAndRejectsEmbeddedQueueOrCardDeck()
    {
        string work = TestWorkspace.NewDirectory("android-os-import-json");
        try
        {
            string machines = Path.Combine(work, "machines");
            string dubnaJson = await File.ReadAllTextAsync(
                RepoFile("examples", "machines", "native-dubna-media.json"));
            AndroidMachineJsonImportResult dubna = await AndroidOsResources.ImportMachineJsonAsync(
                machines, dubnaJson);
            Assert.AreEqual(LaunchScenario.OsDubna, dubna.Scenario);
            Assert.IsTrue(File.Exists(dubna.Path));
            CollectionAssert.Contains(dubna.ReferencedFiles.ToArray(), "dubdrum1.bin");
            CollectionAssert.Contains(dubna.ReferencedFiles.ToArray(), "disk9.bin");

            string dispakJson = await File.ReadAllTextAsync(
                RepoFile("examples", "machines", "native-dispak.json"));
            AndroidMachineJsonImportResult dispak = await AndroidOsResources.ImportMachineJsonAsync(
                machines, dispakJson);
            Assert.AreEqual(LaunchScenario.OsDispak, dispak.Scenario);
            CollectionAssert.Contains(dispak.ReferencedFiles.ToArray(), "boot_dispak.b6");
            CollectionAssert.Contains(dispak.ReferencedFiles.ToArray(), "sbor2053.bin");
            Assert.IsTrue(AndroidOsResources.MissingFiles(LaunchScenario.OsDispak,
                Path.Combine(work, "empty-images"), dispak.Path).Contains("boot_dispak.b6"));

            Exception wrongFamily = await Assert.ThrowsAsync<AndroidOsResourceException>(() =>
                Task.Run(() => AndroidOsResources.RequiredFiles(LaunchScenario.OsDispak, dubna.Path)));
            StringAssert.Contains(wrongFamily.Message, "не подходит");

            string cardJson = await File.ReadAllTextAsync(
                RepoFile("examples", "machines", "native-dubna-card.json"));
            Exception card = await Assert.ThrowsAsync<AndroidOsResourceException>(() =>
                AndroidOsResources.ImportMachineJsonAsync(machines, cardJson));
            StringAssert.Contains(card.Message, "карточную колоду");

            JsonObject withJobs = JsonNode.Parse(dubnaJson)!.AsObject();
            withJobs["jobs"] = JsonNode.Parse("[{\"kind\":\"card\",\"file\":\"hello.dub\"}]");
            Exception embedded = await Assert.ThrowsAsync<AndroidOsResourceException>(() =>
                AndroidOsResources.ImportMachineJsonAsync(machines, withJobs.ToJsonString()));
            StringAssert.Contains(embedded.Message, "jobs");

            Exception noNativeOs = await Assert.ThrowsAsync<AndroidOsResourceException>(() =>
                AndroidOsResources.ImportMachineJsonAsync(machines, "{\"executionModel\":\"functional\"}"));
            StringAssert.Contains(noNativeOs.Message, "nativeOs");

            Exception poorDisk = await Assert.ThrowsAsync<AndroidOsResourceException>(() =>
                AndroidOsResources.ImportMachineJsonAsync(machines, "{\"nativeOs\":\"dispak\"}"));
            StringAssert.Contains(poorDisk.Message, "bootImage");
        }
        finally
        {
            DeleteDirectory(work);
        }
    }

    [TestMethod]
    public async Task ImportFilesCopiesAtomicallyReportsProgressAndCancelLeavesNoPartialFiles()
    {
        string work = TestWorkspace.NewDirectory("android-os-import-files");
        try
        {
            string destination = Path.Combine(work, "images");
            byte[] first = Enumerable.Range(0, 200_000).Select(index => (byte)(index % 251)).ToArray();
            byte[] second = Enumerable.Range(0, 50_000).Select(index => (byte)(index % 13)).ToArray();
            var reports = new List<AndroidCopyProgress>();
            var progress = new InlineProgress<AndroidCopyProgress>(sample => reports.Add(sample));
            AndroidImportResult imported = await AndroidOsResources.ImportFilesAsync(destination,
            [
                MemorySource("disk9.bin", first),
                MemorySource("boot_dispak.b6", second),
            ], progress);
            CollectionAssert.AreEqual(new[] { "disk9.bin", "boot_dispak.b6" }, imported.Files.ToArray());
            Assert.AreEqual(first.Length + second.Length, imported.TotalBytes);
            CollectionAssert.AreEqual(first, await File.ReadAllBytesAsync(Path.Combine(destination, "disk9.bin")));
            CollectionAssert.AreEqual(second,
                await File.ReadAllBytesAsync(Path.Combine(destination, "boot_dispak.b6")));
            Assert.IsTrue(reports.Any(sample => sample.BytesCopied > 0 && sample.TotalBytes == imported.TotalBytes));
            Assert.IsTrue(reports.Any(sample => sample.FileName == "boot_dispak.b6"));
            Assert.AreEqual(1.0, reports[^1].Fraction, 0.0001);

            byte[] updated = [1, 2, 3, 4];
            await AndroidOsResources.ImportFilesAsync(destination, [MemorySource("disk9.bin", updated)]);
            CollectionAssert.AreEqual(updated, await File.ReadAllBytesAsync(Path.Combine(destination, "disk9.bin")));
            Assert.AreEqual(0, Directory.EnumerateFiles(destination, "*.tmp").Count());

            var cts = new CancellationTokenSource();
            var cancelling = new InlineProgress<AndroidCopyProgress>(sample =>
            {
                if (sample.BytesCopied > 0) cts.Cancel();
            });
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                AndroidOsResources.ImportFilesAsync(destination, [MemorySource("new.bin", first)],
                    cancelling, cts.Token));
            Assert.IsFalse(File.Exists(Path.Combine(destination, "new.bin")));
            Assert.AreEqual(0, Directory.EnumerateFiles(destination, "*.tmp").Count());
            CollectionAssert.AreEqual(updated, await File.ReadAllBytesAsync(Path.Combine(destination, "disk9.bin")));

            Exception invalidName = await Assert.ThrowsAsync<AndroidOsResourceException>(() =>
                AndroidOsResources.ImportFilesAsync(destination, [MemorySource("..\\evil.bin", updated)]));
            StringAssert.Contains(invalidName.Message, "Недопустимое имя");
        }
        finally
        {
            DeleteDirectory(work);
        }
    }

    [TestMethod]
    public async Task RealFactoryReportsImageQuotaAsClearConfigurationError()
    {
        string work = TestWorkspace.NewDirectory("android-os-quota");
        try
        {
            string images = Directory.CreateDirectory(Path.Combine(work, "images")).FullName;
            WriteImages(images, AndroidOsResources.BuiltInRequiredFiles(LaunchScenario.OsDubna));
            string sessionDir = Path.Combine(work, "session");
            await using var session = new AndroidOsSession(new AndroidOsSessionOptions
            {
                Scenario = LaunchScenario.OsDubna,
                SessionDirectory = sessionDir,
                ImageDirectory = images,
                MaxImageBytes = 8,
            });
            Task run = session.RunAsync();
            AndroidOsStatus status = await WaitForTerminalAsync(session);
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(AndroidOsSessionState.Failed, status.State);
            StringAssert.Contains(status.Error ?? "", "квот");
            Assert.IsFalse(Directory.Exists(sessionDir));
        }
        finally
        {
            DeleteDirectory(work);
        }
    }

    private static async Task<AndroidOsStatus> WaitForTerminalAsync(AndroidOsSession session)
    {
        var tcs = new TaskCompletionSource<AndroidOsStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(AndroidOsStatus status)
        {
            if (status.State is AndroidOsSessionState.Failed or AndroidOsSessionState.Stopped)
                tcs.TrySetResult(status);
        }
        session.StatusChanged += Handler;
        try
        {
            AndroidOsStatus current = session.GetStatus();
            if (current.State is AndroidOsSessionState.Failed or AndroidOsSessionState.Stopped)
                return current;
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            session.StatusChanged -= Handler;
        }
    }

    private static AndroidImportSource MemorySource(string name, byte[] content) =>
        new(name, content.Length, _ => Task.FromResult<Stream>(new MemoryStream(content, writable: false)));

    private static void WriteImages(string directory, IReadOnlyList<string> names)
    {
        foreach (string name in names)
        {
            string content = "pristine-" + name + "-content";
            File.WriteAllText(Path.Combine(directory, name), content, new UTF8Encoding(false));
        }
    }

    private static Dictionary<string, string> ImageHashes(string directory) =>
        Directory.EnumerateFiles(directory)
            .ToDictionary(path => Path.GetFileName(path)!, path => Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))),
                StringComparer.OrdinalIgnoreCase);

    private static void AssertImageHashesUnchanged(string directory, Dictionary<string, string> before)
    {
        Dictionary<string, string> after = ImageHashes(directory);
        Assert.AreEqual(before.Count, after.Count);
        foreach ((string name, string hash) in before)
            Assert.AreEqual(hash, after[name], name);
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public InlineProgress(Action<T> handler) => _handler = handler;

        public void Report(T value) => _handler(value);
    }
}
