using System.Security.Cryptography;
using Besm6.Session.Launch;
using Besm6.Session.Resources;

namespace Besm6.Session.Tests;

[TestClass]
public sealed class ResourceWorkspaceTests
{
    private sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private static string NewTempRoot() =>
        Path.Combine(Path.GetTempPath(), "besm6-resource-" + Guid.NewGuid().ToString("N"));

    private static string Sha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static async Task<TException> ExpectAsync<TException>(Func<Task> action)
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException expected)
        {
            return expected;
        }
        catch (Exception other)
        {
            Assert.Fail($"Expected {typeof(TException).Name} but got {other.GetType().Name}: {other.Message}");
        }
        Assert.Fail($"Expected {typeof(TException).Name} but no exception was thrown.");
        throw new InvalidOperationException();
    }

    [TestMethod]
    public async Task StageCreatesWorkingCopyReportsProgressAndLeavesSourceUnchanged()
    {
        string temp = NewTempRoot();
        try
        {
            Directory.CreateDirectory(temp);
            string source = Path.Combine(temp, "source.bin");
            byte[] payload = new byte[20_000];
            new Random(1234).NextBytes(payload);
            await File.WriteAllBytesAsync(source, payload);
            string sourceBefore = Sha256(source);
            string session = Path.Combine(temp, "session");

            var progress = new List<ResourceCopyProgress>();
            var reporter = new CallbackProgress<ResourceCopyProgress>(progress.Add);
            string stagedName;
            string stagedSha;
            await using (SessionResourceWorkspace workspace = SessionResourceWorkspace.Open(session))
            {
                StagedResource staged = await workspace.StageAsync(source, progress: reporter);
                Assert.IsFalse(staged.Reused);
                Assert.AreEqual(payload.Length, staged.Length);
                Assert.AreEqual(sourceBefore, staged.Sha256);
                Assert.AreEqual(1, workspace.Entries.Count);
                Assert.AreEqual(payload.Length, workspace.StagedBytes);
                stagedName = staged.Name;
                stagedSha = staged.Sha256;
                StringAssert.StartsWith(stagedName, "media-");
                Assert.IsTrue(File.Exists(Path.Combine(session, stagedName)));
                Assert.IsTrue(progress.Count > 0);
                Assert.AreEqual(payload.Length, progress[^1].BytesCopied);
                Assert.AreEqual(payload.Length, progress[^1].TotalBytes);

                // Writable guest media changes only the session copy, never the pristine source.
                File.WriteAllBytes(Path.Combine(session, stagedName), new byte[] { 1, 2, 3 });
            }

            Assert.AreEqual(sourceBefore, Sha256(source));
            Assert.AreEqual(stagedSha, Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant());
            Assert.IsFalse(File.Exists(Path.Combine(session, stagedName)),
                "Ephemeral workspace must delete its own staged copy on dispose.");
            Assert.IsFalse(Directory.Exists(session),
                "Workspace-created empty directory should be removed after cleanup.");
            Assert.IsTrue(File.Exists(source));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public async Task AliasReferencesShareOneBackingCopyAndCleanupPreservesForeignFiles()
    {
        string temp = NewTempRoot();
        try
        {
            Directory.CreateDirectory(temp);
            string sourceA = Path.Combine(temp, "disk9.bin");
            string sourceB = Path.Combine(temp, "disk11.bin");
            await File.WriteAllBytesAsync(sourceA, Enumerable.Repeat((byte)7, 128).ToArray());
            await File.WriteAllBytesAsync(sourceB, Enumerable.Repeat((byte)9, 256).ToArray());
            string session = Path.Combine(temp, "session");
            Directory.CreateDirectory(session);
            string foreignFile = Path.Combine(session, "foreign.bin");
            await File.WriteAllTextAsync(foreignFile, "user-owned");
            string foreignDir = Path.Combine(session, "foreign-dir");
            Directory.CreateDirectory(foreignDir);

            string nameA;
            string nameB;
            var keepOptions = new SessionResourceWorkspaceOptions { DeleteOwnedResourcesOnDispose = false };
            await using (SessionResourceWorkspace workspace = SessionResourceWorkspace.Open(session, keepOptions))
            {
                StagedResource first = await workspace.StageAsync(sourceA);
                StagedResource alias = await workspace.StageAsync(sourceA);
                StagedResource other = await workspace.StageAsync(sourceB);
                Assert.IsTrue(alias.Reused);
                Assert.AreEqual(first.Name, alias.Name);
                Assert.AreNotEqual(first.Name, other.Name);
                Assert.AreEqual(2, workspace.Entries.Count);
                Assert.AreEqual(384, workspace.StagedBytes);
                nameA = first.Name;
                nameB = other.Name;
            }

            await using (SessionResourceWorkspace reopened = SessionResourceWorkspace.Open(session, keepOptions))
            {
                Assert.AreEqual(2, reopened.Entries.Count);
                StagedResource alias = await reopened.StageAsync(sourceA);
                Assert.IsTrue(alias.Reused);
                Assert.AreEqual(nameA, alias.Name);
                Assert.AreEqual(2, Directory.GetFiles(session, "media-*.bin").Length);
            }

            await using (SessionResourceWorkspace cleanup = SessionResourceWorkspace.Open(session))
            {
                Assert.AreEqual(2, cleanup.Entries.Count);
            }

            Assert.IsFalse(File.Exists(Path.Combine(session, nameA)));
            Assert.IsFalse(File.Exists(Path.Combine(session, nameB)));
            Assert.IsTrue(File.Exists(foreignFile), "Cleanup must not delete foreign files.");
            Assert.IsTrue(Directory.Exists(foreignDir), "Cleanup must not delete foreign directories.");
            Assert.IsTrue(File.Exists(Path.Combine(session, "foreign.bin")));
            Assert.IsTrue(File.Exists(sourceA));
            Assert.IsTrue(File.Exists(sourceB));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public async Task TwoSessionsUseIsolatedCopiesOfTheSameSource()
    {
        string temp = NewTempRoot();
        try
        {
            Directory.CreateDirectory(temp);
            string source = Path.Combine(temp, "disk.bin");
            byte[] payload = Enumerable.Repeat((byte)5, 64).ToArray();
            await File.WriteAllBytesAsync(source, payload);
            string session1 = Path.Combine(temp, "s1");
            string session2 = Path.Combine(temp, "s2");
            string name1;
            string name2;
            await using (SessionResourceWorkspace first = SessionResourceWorkspace.Open(session1))
            await using (SessionResourceWorkspace second = SessionResourceWorkspace.Open(session2))
            {
                StagedResource a = await first.StageAsync(source);
                StagedResource b = await second.StageAsync(source);
                Assert.AreNotEqual(a.Name, b.Name);
                Assert.AreNotEqual(first.RootDirectory, second.RootDirectory);
                name1 = a.Name;
                name2 = b.Name;
                await File.WriteAllBytesAsync(Path.Combine(session1, a.Name), new byte[] { 99 });
                CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(Path.Combine(session2, b.Name)));
                CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(source));
            }
            Assert.IsFalse(File.Exists(Path.Combine(session1, name1)));
            Assert.IsFalse(File.Exists(Path.Combine(session2, name2)));
            CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(source));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public async Task CancelledOrFailedCopyPublishesNothingAndLeavesNoPartialFiles()
    {
        string temp = NewTempRoot();
        try
        {
            Directory.CreateDirectory(temp);
            string source = Path.Combine(temp, "large.bin");
            byte[] payload = new byte[128 * 1024];
            new Random(4321).NextBytes(payload);
            await File.WriteAllBytesAsync(source, payload);
            string session = Path.Combine(temp, "session");
            var options = new SessionResourceWorkspaceOptions { CopyBufferSize = 4096 };
            await using (SessionResourceWorkspace workspace = SessionResourceWorkspace.Open(session, options))
            {
                using var cancellation = new CancellationTokenSource();
                bool cancelled = false;
                var progress = new CallbackProgress<ResourceCopyProgress>(sample =>
                {
                    if (!cancelled && sample.BytesCopied > 0 && sample.BytesCopied < sample.TotalBytes)
                    {
                        cancelled = true;
                        cancellation.Cancel();
                    }
                });
                await ExpectAsync<OperationCanceledException>(() =>
                    workspace.StageAsync(source, progress: progress, cancellationToken: cancellation.Token));
                Assert.AreEqual(0, workspace.Entries.Count);
                Assert.AreEqual(0, workspace.StagedBytes);
                Assert.AreEqual(0, Directory.EnumerateFiles(session).Count(),
                    "Cancelled copy must not leave staged, temporary or manifest files.");

                using var preCancelled = new CancellationTokenSource();
                preCancelled.Cancel();
                await ExpectAsync<OperationCanceledException>(() =>
                    workspace.StageAsync(source, cancellationToken: preCancelled.Token));
                Assert.AreEqual(0, workspace.Entries.Count);

                await ExpectAsync<FileNotFoundException>(() =>
                    workspace.StageAsync(Path.Combine(temp, "missing.bin")));
                Assert.AreEqual(0, workspace.Entries.Count);
                Assert.AreEqual(0, Directory.EnumerateFiles(session).Count());

                StagedResource ok = await workspace.StageAsync(source);
                Assert.IsFalse(ok.Reused);
                Assert.AreEqual(1, workspace.Entries.Count);
                CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(Path.Combine(session, ok.Name)));
            }
            Assert.IsFalse(Directory.Exists(session));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public async Task QuotasAreCheckedBeforeCopyAndHostCannotLoosenDefaults()
    {
        string temp = NewTempRoot();
        try
        {
            Directory.CreateDirectory(temp);
            string first = Path.Combine(temp, "first.bin");
            string second = Path.Combine(temp, "second.bin");
            await File.WriteAllBytesAsync(first, new byte[60]);
            await File.WriteAllBytesAsync(second, new byte[50]);
            string session = Path.Combine(temp, "session");
            var options = new SessionResourceWorkspaceOptions
            {
                MaxStagedInputBytes = 100,
                CopyBufferSize = 16,
            };
            await using (SessionResourceWorkspace workspace = SessionResourceWorkspace.Open(session, options))
            {
                Assert.AreEqual(100, workspace.MaxStagedInputBytes);
                await workspace.StageAsync(first);
                ResourceQuotaExceededException total = await ExpectAsync<ResourceQuotaExceededException>(() =>
                    workspace.StageAsync(second));
                Assert.AreEqual(ResourceQuotaKind.StagedInputBytes, total.Kind);
                Assert.AreEqual("stagedInputBytes", total.Field);
                Assert.AreEqual(100, total.Limit);
                Assert.AreEqual(110, total.Actual);
                Assert.AreEqual(1, workspace.Entries.Count);
                Assert.AreEqual(1, Directory.GetFiles(session, "media-*.bin").Length);

                ResourceQuotaExceededException perFile = await ExpectAsync<ResourceQuotaExceededException>(() =>
                    workspace.StageAsync(second, maxBytes: 40));
                Assert.AreEqual(ResourceQuotaKind.JobBytes, perFile.Kind);
                Assert.AreEqual(40, perFile.Limit);
                Assert.AreEqual(50, perFile.Actual);
                Assert.AreEqual(1, workspace.Entries.Count);
                Assert.AreEqual(1, Directory.GetFiles(session, "media-*.bin").Length);
            }

            string looseSession = Path.Combine(temp, "loose");
            await using (SessionResourceWorkspace loose = SessionResourceWorkspace.Open(looseSession,
                new SessionResourceWorkspaceOptions
                {
                    MaxStagedInputBytes = LaunchQuotas.DefaultMaxStagedInputBytesPerSession * 2,
                }))
            {
                Assert.AreEqual(LaunchQuotas.DefaultMaxStagedInputBytesPerSession, loose.MaxStagedInputBytes);
            }
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public async Task AllowedSourceRootsRejectsSourcesOutsideHostAdapterRoots()
    {
        string temp = NewTempRoot();
        try
        {
            string allowed = Path.Combine(temp, "allowed");
            string outside = Path.Combine(temp, "outside");
            string session = Path.Combine(temp, "session");
            Directory.CreateDirectory(allowed);
            Directory.CreateDirectory(outside);
            string insideSource = Path.Combine(allowed, "inside.bin");
            string outsideSource = Path.Combine(outside, "outside.bin");
            await File.WriteAllBytesAsync(insideSource, new byte[] { 1, 2, 3 });
            await File.WriteAllBytesAsync(outsideSource, new byte[] { 4, 5, 6 });
            await using SessionResourceWorkspace workspace = SessionResourceWorkspace.Open(session,
                new SessionResourceWorkspaceOptions { AllowedSourceRoots = [allowed] });
            await ExpectAsync<UnauthorizedAccessException>(() => workspace.StageAsync(outsideSource));
            StagedResource staged = await workspace.StageAsync(insideSource);
            Assert.AreEqual(1, workspace.Entries.Count);
            Assert.IsTrue(File.Exists(Path.Combine(session, staged.Name)));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public async Task PersistentWorkspaceHasExclusiveOwnershipAndRetainsCopies()
    {
        string temp = NewTempRoot();
        try
        {
            Directory.CreateDirectory(temp);
            string session = Path.Combine(temp, "persistent");
            string source = Path.Combine(temp, "source.bin");
            await File.WriteAllBytesAsync(source, Enumerable.Repeat((byte)3, 32).ToArray());
            string stagedName;
            await using (SessionResourceWorkspace first = SessionResourceWorkspace.Open(session,
                new SessionResourceWorkspaceOptions { Persistent = true }))
            {
                Assert.IsTrue(first.IsPersistent);
                StagedResource staged = await first.StageAsync(source);
                stagedName = staged.Name;
                ResourceWorkspaceLockedException locked = await ExpectAsync<ResourceWorkspaceLockedException>(
                    () => Task.FromResult(SessionResourceWorkspace.Open(session,
                        new SessionResourceWorkspaceOptions { Persistent = true })));
                Assert.AreEqual(first.RootDirectory, locked.WorkspaceDirectory);
                Assert.IsTrue(File.Exists(locked.LockPath));
            }
            Assert.IsTrue(File.Exists(Path.Combine(session, stagedName)),
                "Persistent workspace retains staged copies after dispose.");

            await using (SessionResourceWorkspace second = SessionResourceWorkspace.Open(session,
                new SessionResourceWorkspaceOptions { Persistent = true }))
            {
                StagedResource alias = await second.StageAsync(source);
                Assert.IsTrue(alias.Reused);
                Assert.AreEqual(stagedName, alias.Name);
                await second.CleanupOwnedAsync();
                Assert.AreEqual(0, second.StagedBytes);
            }
            Assert.IsFalse(File.Exists(Path.Combine(session, stagedName)));
            Assert.IsTrue(File.Exists(source));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
