using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Besm6.Session.Launch;

namespace Besm6.Session.Resources;

/// <summary>
/// Session-scoped working-copy workspace for native OS and machine resources. Each unique
/// source is copied once into a backing file; aliases of the same source share that copy.
/// Created files are tracked in a manifest so cleanup deletes only resources owned by this
/// attempt and never foreign files. Persistent mode is explicit and takes an exclusive lock.
/// </summary>
public sealed class SessionResourceWorkspace : IAsyncDisposable, IDisposable
{
    private const string ManifestFileName = ".besm6-resource-workspace.json";
    private const string LockFileName = ".besm6-resource-workspace.lock";
    private const int ManifestVersion = 1;

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly string _root;
    private readonly string _manifestPath;
    private readonly SessionResourceWorkspaceOptions _options;
    private readonly long _effectiveMaxStagedInputBytes;
    private readonly string[]? _allowedSourceRoots;
    private readonly bool _createdRoot;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly Dictionary<string, ResourceWorkspaceEntry> _entriesBySource = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ResourceWorkspaceEntry> _entries = new();
    private FileStream? _lockStream;
    private int _disposed;

    private SessionResourceWorkspace(string root, SessionResourceWorkspaceOptions options,
        bool createdRoot)
    {
        _root = root;
        _manifestPath = Path.Combine(root, ManifestFileName);
        _options = options;
        _createdRoot = createdRoot;
        _effectiveMaxStagedInputBytes = Math.Min(options.MaxStagedInputBytes,
            LaunchQuotas.DefaultMaxStagedInputBytesPerSession);
        if (options.AllowedSourceRoots is { } roots)
        {
            if (roots.Count == 0)
                throw new ArgumentException("AllowedSourceRoots cannot be empty when specified.",
                    nameof(options));
            _allowedSourceRoots = roots.Select(rootPath =>
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
                return Path.GetFullPath(rootPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }).ToArray();
        }
    }

    /// <summary>Full path of the workspace directory.</summary>
    public string RootDirectory => _root;

    /// <summary>True when this workspace was opened in explicit persistent mode.</summary>
    public bool IsPersistent => _options.Persistent;

    /// <summary>Effective total staged-byte limit after host tightening and design defaults.</summary>
    public long MaxStagedInputBytes => _effectiveMaxStagedInputBytes;

    /// <summary>Total bytes of unique backing copies currently tracked by this workspace.</summary>
    public long StagedBytes
    {
        get { lock (_stateGate) return _entries.Sum(entry => entry.Length); }
    }

    /// <summary>Immutable snapshot of tracked backing copies.</summary>
    public IReadOnlyList<ResourceWorkspaceEntry> Entries
    {
        get { lock (_stateGate) return Array.AsReadOnly(_entries.ToArray()); }
    }

    /// <summary>Opens or creates a workspace at <paramref name="directory"/>.</summary>
    public static SessionResourceWorkspace Open(string directory,
        SessionResourceWorkspaceOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        options ??= new SessionResourceWorkspaceOptions();
        if (options.MaxStagedInputBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options),
                "MaxStagedInputBytes must be positive.");
        if (options.CopyBufferSize <= 0 || options.CopyBufferSize > 1_048_576)
            throw new ArgumentOutOfRangeException(nameof(options),
                "CopyBufferSize must be between 1 byte and 1 MiB.");
        string root = Path.GetFullPath(directory);
        if (File.Exists(root))
            throw new IOException($"Resource workspace path is a file: {root}");
        bool createdRoot = !Directory.Exists(root);
        Directory.CreateDirectory(root);
        var workspace = new SessionResourceWorkspace(root, options, createdRoot);
        try
        {
            workspace.AcquirePersistentLockIfRequested();
            workspace.LoadManifest();
            return workspace;
        }
        catch
        {
            workspace.ReleaseLock();
            if (createdRoot && Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
                Directory.Delete(root);
            throw;
        }
    }

    /// <summary>Returns true when the source is already staged and exposes its workspace entry.</summary>
    public bool TryGetEntry(string sourcePath, out ResourceWorkspaceEntry? entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        string source = Path.GetFullPath(sourcePath);
        lock (_stateGate)
        {
            if (_entriesBySource.TryGetValue(source, out ResourceWorkspaceEntry? existing))
            {
                entry = existing;
                return true;
            }
            entry = null;
            return false;
        }
    }

    /// <summary>
    /// Asynchronously copies <paramref name="sourcePath"/> into a backing file, or reuses the
    /// existing backing copy when the same source was already staged (alias identity). Quotas
    /// are checked against metadata before any copy begins; cancellation and failure remove
    /// temporary/partial data and never publish a manifest entry.
    /// </summary>
    public async Task<StagedResource> StageAsync(string sourcePath, long? maxBytes = null,
        IProgress<ResourceCopyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        if (maxBytes is <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "maxBytes must be positive.");
        string source = Path.GetFullPath(sourcePath);
        EnsureAllowedSource(source);
        if (!File.Exists(source))
            throw new FileNotFoundException("Resource source file was not found.", source);
        long length = new FileInfo(source).Length;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ResourceWorkspaceEntry? existing = FindEntryLocked(source);
            if (existing is not null)
            {
                string existingPath = OwnedPath(existing.StagedName);
                if (File.Exists(existingPath) && new FileInfo(existingPath).Length == existing.Length)
                {
                    if (maxBytes is { } existingLimit && existing.Length > existingLimit)
                        throw Quota(ResourceQuotaKind.JobBytes, "contentId", existingLimit, existing.Length);
                    return new StagedResource(existing.StagedName, existing.SourceKey,
                        existing.Length, existing.Sha256, Reused: true);
                }
                // A missing or mismatched backing file invalidates the alias; restage it.
                RemoveEntryLocked(existing);
                TryDeleteFile(existingPath);
                await SaveManifestAsync(cancellationToken).ConfigureAwait(false);
            }
            if (maxBytes is { } limit && length > limit)
                throw Quota(ResourceQuotaKind.JobBytes, "contentId", limit, length);
            EnsureTotalQuotaLocked(length);

            string stagedName = NewStagedName();
            string destination = OwnedPath(stagedName);
            string tempPath = TempPath(stagedName);
            bool published = false;
            try
            {
                string sha256 = await CopyFileAsync(source, tempPath, length, stagedName, progress,
                    cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(tempPath, destination);
                published = true;
                var entry = new ResourceWorkspaceEntry(stagedName, source, length, sha256);
                AddEntryLocked(entry);
                try
                {
                    await SaveManifestAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    RemoveEntryLocked(entry);
                    TryDeleteFile(destination);
                    throw;
                }
                return new StagedResource(stagedName, source, length, sha256, Reused: false);
            }
            catch
            {
                TryDeleteFile(tempPath);
                if (!published) TryDeleteFile(destination);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Asynchronously writes an in-memory payload as a new unique backing file. Quotas are
    /// checked before any file is created. Inline payloads are never aliased with each other.
    /// </summary>
    public async Task<StagedResource> StageBytesAsync(ReadOnlyMemory<byte> content,
        string logicalName, long? maxBytes = null, IProgress<ResourceCopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalName);
        if (maxBytes is <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "maxBytes must be positive.");
        int length = content.Length;
        if (maxBytes is { } limit && length > limit)
            throw Quota(ResourceQuotaKind.JobBytes, "contentId", limit, length);
        string sha256 = Convert.ToHexString(SHA256.HashData(content.Span)).ToLowerInvariant();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            EnsureTotalQuotaLocked(length);
            string stagedName = NewStagedName();
            string destination = OwnedPath(stagedName);
            string tempPath = TempPath(stagedName);
            string sourceKey = "inline:" + logicalName + ":" + Guid.NewGuid().ToString("N");
            bool published = false;
            try
            {
                await WriteBytesAsync(tempPath, content, stagedName, progress, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(tempPath, destination);
                published = true;
                var entry = new ResourceWorkspaceEntry(stagedName, sourceKey, length, sha256);
                AddEntryLocked(entry);
                try
                {
                    await SaveManifestAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    RemoveEntryLocked(entry);
                    TryDeleteFile(destination);
                    throw;
                }
                return new StagedResource(stagedName, sourceKey, length, sha256, Reused: false);
            }
            catch
            {
                TryDeleteFile(tempPath);
                if (!published) TryDeleteFile(destination);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Removes one tracked backing copy created by this workspace. Foreign files and files not
    /// present in the manifest are never touched.
    /// </summary>
    public async Task<bool> RemoveOwnedAsync(string stagedName,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!IsSafeStagedName(stagedName)) return false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ResourceWorkspaceEntry? existing = _entries.FirstOrDefault(entry =>
                string.Equals(entry.StagedName, stagedName, StringComparison.Ordinal));
            if (existing is null) return false;
            string path = OwnedPath(existing.StagedName);
            if (File.Exists(path))
            {
                File.Delete(path);
                if (File.Exists(path)) return false;
            }
            RemoveEntryLocked(existing);
            await SaveManifestAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Deletes all backing copies tracked by this workspace and the manifest. Untracked files,
    /// directories and foreign copies are preserved. Handles are not held while deleting.
    /// </summary>
    public async Task CleanupOwnedAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CleanupOwnedCoreLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Synchronously deletes all owned resources and releases workspace handles.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _gate.Wait();
        try
        {
            if (!_options.Persistent && _options.DeleteOwnedResourcesOnDispose)
                CleanupOwnedCoreLocked();
        }
        finally
        {
            _gate.Release();
            ReleaseLock();
            _gate.Dispose();
        }
    }

    /// <summary>Deletes owned resources when configured and releases workspace handles.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_options.Persistent && _options.DeleteOwnedResourcesOnDispose)
                CleanupOwnedCoreLocked();
        }
        finally
        {
            _gate.Release();
            ReleaseLock();
            _gate.Dispose();
        }
    }

    private void CleanupOwnedCoreLocked()
    {
        foreach (ResourceWorkspaceEntry entry in _entries.ToArray())
        {
            if (!IsSafeStagedName(entry.StagedName)) continue;
            string path = OwnedPath(entry.StagedName);
            if (File.Exists(path)) TryDeleteFile(path);
            if (!File.Exists(path)) RemoveEntryLocked(entry);
        }
        if (_entries.Count == 0 && File.Exists(_manifestPath)) TryDeleteFile(_manifestPath);
        if (_createdRoot && _entries.Count == 0 && Directory.Exists(_root) &&
            !Directory.EnumerateFileSystemEntries(_root).Any())
            Directory.Delete(_root);
    }

    private async Task<string> CopyFileAsync(string source, string tempPath, long expectedLength,
        string stagedName, IProgress<ResourceCopyProgress>? progress, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(_options.CopyBufferSize);
        try
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            long copied = 0;
            progress?.Report(new ResourceCopyProgress(stagedName, 0, expectedLength));
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await input.ReadAsync(buffer.AsMemory(0, _options.CopyBufferSize), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                copied += read;
                progress?.Report(new ResourceCopyProgress(stagedName, copied, expectedLength));
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (copied != expectedLength)
                throw new IOException("Resource source changed while it was being copied.");
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task WriteBytesAsync(string tempPath, ReadOnlyMemory<byte> content, string stagedName,
        IProgress<ResourceCopyProgress>? progress, CancellationToken cancellationToken)
    {
        await using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        int offset = 0;
        progress?.Report(new ResourceCopyProgress(stagedName, 0, content.Length));
        while (offset < content.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(_options.CopyBufferSize, content.Length - offset);
            await output.WriteAsync(content.Slice(offset, count), cancellationToken).ConfigureAwait(false);
            offset += count;
            progress?.Report(new ResourceCopyProgress(stagedName, offset, content.Length));
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private void EnsureTotalQuotaLocked(long length)
    {
        long current = _entries.Sum(entry => entry.Length);
        if (length > _effectiveMaxStagedInputBytes - current)
            throw Quota(ResourceQuotaKind.StagedInputBytes, "stagedInputBytes",
                _effectiveMaxStagedInputBytes, current + length);
    }

    private static ResourceQuotaExceededException Quota(ResourceQuotaKind kind, string field,
        long limit, long actual) => new(new ResourceQuotaViolation(kind, field, limit, actual));

    private void EnsureAllowedSource(string source)
    {
        if (_allowedSourceRoots is null) return;
        if (_allowedSourceRoots.Any(root => IsInside(root, source))) return;
        throw new UnauthorizedAccessException(
            $"Resource source is outside the allowed host resource roots: {Path.GetFileName(source)}");
    }

    private static bool IsInside(string root, string path)
    {
        string normalizedRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string full = Path.GetFullPath(path);
        if (string.Equals(full, normalizedRoot, StringComparison.OrdinalIgnoreCase)) return true;
        return full.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private void AcquirePersistentLockIfRequested()
    {
        if (!_options.Persistent) return;
        string lockPath = Path.Combine(_root, LockFileName);
        try
        {
            _lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException ex)
        {
            throw new ResourceWorkspaceLockedException(_root, lockPath, ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new ResourceWorkspaceLockedException(_root, lockPath, ex);
        }
    }

    private void ReleaseLock()
    {
        _lockStream?.Dispose();
        _lockStream = null;
    }

    private void LoadManifest()
    {
        if (!File.Exists(_manifestPath)) return;
        WorkspaceManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<WorkspaceManifest>(
                File.ReadAllText(_manifestPath), ManifestJsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("Resource workspace manifest is invalid.", ex);
        }
        if (manifest is null || manifest.Version != ManifestVersion || manifest.Resources is null)
            throw new InvalidDataException("Resource workspace manifest has an unsupported format.");
        ManifestEntry[] items = manifest.Resources;
        foreach (ManifestEntry item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Source) || string.IsNullOrWhiteSpace(item.File) ||
                !IsSafeStagedName(item.File) || item.Length < 0 ||
                string.IsNullOrWhiteSpace(item.Sha256) || item.Sha256.Length != 64)
                throw new InvalidDataException("Resource workspace manifest contains an invalid entry.");
            var entry = new ResourceWorkspaceEntry(item.File, item.Source, item.Length, item.Sha256);
            AddEntryLocked(entry);
        }
    }

    private async Task SaveManifestAsync(CancellationToken cancellationToken)
    {
        WorkspaceManifest manifest;
        lock (_stateGate)
        {
            manifest = new WorkspaceManifest
            {
                Version = ManifestVersion,
                Resources = _entries.Select(entry => new ManifestEntry
                {
                    Source = entry.SourceKey,
                    File = entry.StagedName,
                    Length = entry.Length,
                    Sha256 = entry.Sha256,
                }).ToArray(),
            };
        }
        if (manifest.Resources.Length == 0)
        {
            if (File.Exists(_manifestPath)) TryDeleteFile(_manifestPath);
            return;
        }
        string temp = _manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string json = JsonSerializer.Serialize(manifest, ManifestJsonOptions);
            await File.WriteAllTextAsync(temp, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, _manifestPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    private ResourceWorkspaceEntry? FindEntryLocked(string source)
    {
        lock (_stateGate)
            return _entriesBySource.TryGetValue(source, out ResourceWorkspaceEntry? entry) ? entry : null;
    }

    private void AddEntryLocked(ResourceWorkspaceEntry entry)
    {
        lock (_stateGate)
        {
            if (_entriesBySource.ContainsKey(entry.SourceKey)) return;
            _entriesBySource[entry.SourceKey] = entry;
            _entries.Add(entry);
        }
    }

    private void RemoveEntryLocked(ResourceWorkspaceEntry entry)
    {
        lock (_stateGate)
        {
            if (_entriesBySource.TryGetValue(entry.SourceKey, out ResourceWorkspaceEntry? current) &&
                ReferenceEquals(current, entry))
                _entriesBySource.Remove(entry.SourceKey);
            _entries.Remove(entry);
        }
    }

    private string OwnedPath(string stagedName)
    {
        if (!IsSafeStagedName(stagedName))
            throw new InvalidDataException("Unexpected resource workspace file name.");
        return Path.Combine(_root, stagedName);
    }

    private string TempPath(string stagedName) => Path.Combine(_root, "." + stagedName + ".tmp");

    private static string NewStagedName() => "media-" + Guid.NewGuid().ToString("N") + ".bin";

    private static bool IsSafeStagedName(string name) =>
        string.Equals(name, Path.GetFileName(name), StringComparison.Ordinal) &&
        name.StartsWith("media-", StringComparison.Ordinal) &&
        name.EndsWith(".bin", StringComparison.Ordinal) &&
        Guid.TryParseExact(name[6..^4], "N", out _);

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return !File.Exists(path);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class WorkspaceManifest
    {
        public int Version { get; set; }
        public ManifestEntry[]? Resources { get; set; }
    }

    private sealed class ManifestEntry
    {
        public string Source { get; set; } = "";
        public string File { get; set; } = "";
        public long Length { get; set; }
        public string Sha256 { get; set; } = "";
    }
}
