using System.Collections.Concurrent;
using System.Globalization;
using Besm6.Runtime.Configuration;
using Besm6.Session.Hosting;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Protocol;
using Besm6.Session.Resources;
using Besm6.Session.Worker;

namespace Besm6.Tui;

/// <summary>
/// In-process adapter over the shared <see cref="WorkerSession"/> engine. It owns
/// staging, session lifetime and command serialization for the TUI.
/// </summary>
public sealed class TuiSessionClient : IAsyncDisposable
{
    private readonly Config _config;
    private readonly MachineProfileCatalog _profiles;
    private readonly ExampleCatalog _examples;
    private readonly string _directory;
    private readonly string _sessionsRoot;
    private readonly WorkerSession _session;
    private readonly TuiSessionStore _store;
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly object _profileGate = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<QueueReceiptData>> _pendingReceipts =
        new(StringComparer.Ordinal);
    private string? _startedProfileId;
    private string? _liveOsProfileId;
    private LaunchScenario? _startedScenario;
    private LaunchOsFamily _startedOsFamily;
    private bool _keepOsRequested;
    private long _stagedMachineVersion;
    private bool _disposed;

    public TuiSessionClient(Config config, TuiSessionStore store, MachineProfileCatalog profiles, ExampleCatalog? examples = null)
    {
        _config = config;
        _profiles = profiles;
        _store = store;
        _examples = examples ?? new ExampleCatalog();
        _sessionsRoot = RepositoryPaths.ArtifactDirectory("tui-sessions");
        _directory = Path.Combine(_sessionsRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _session = new WorkerSession(_directory, OnEventAsync);
    }

    public ExampleCatalog Examples => _examples;

    public string SessionDirectory => _directory;

    /// <summary>Stable identifier of the worker session coordinator.</summary>
    public string SessionId => _session.SessionId;

    /// <summary>Increments whenever a staged machine configuration file is written.</summary>
    public long StagedMachineVersion => Interlocked.Read(ref _stagedMachineVersion);

    public string? StartedProfileId { get { lock (_profileGate) return _startedProfileId; } }

    public string? LiveOsProfileId { get { lock (_profileGate) return _liveOsProfileId; } }

    public IReadOnlyList<MediaEntry> MediaEntries
    {
        get
        {
            var result = MediaCatalog.Entries.ToList();
            result.AddRange(StoreUploadedMedia());
            return result;
        }
    }

    private IEnumerable<MediaEntry> StoreUploadedMedia() => _store.Capture().UploadedMedia;

    private Task OnEventAsync(WorkerEvent ev)
    {
        if (ev.Type == "queueReceipt" && ev.Data is QueueReceiptData receipt &&
            _pendingReceipts.TryRemove(receipt.CommandId, out TaskCompletionSource<QueueReceiptData>? waiter))
        {
            waiter.TrySetResult(receipt);
        }
        if (ev.Type == "completed" && ev.Data is CompletionData completion)
        {
            lock (_profileGate)
            {
                if (completion.Success && _startedProfileId is not null && _keepOsRequested)
                    _liveOsProfileId = _startedProfileId;
                else if (!completion.Success)
                    _liveOsProfileId = null;
            }
        }
        else if (ev.Type is "error" or "reset")
        {
            lock (_profileGate) _liveOsProfileId = null;
        }
        _store.Apply(ev);
        return Task.CompletedTask;
    }

    private async Task SendCoreAsync(WorkerCommand command)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _commandGate.WaitAsync();
        try { await _session.HandleAsync(command); }
        finally { _commandGate.Release(); }
    }

    private SessionResourceWorkspace OpenResourceWorkspace() => SessionResourceWorkspace.Open(_directory,
        new SessionResourceWorkspaceOptions { DeleteOwnedResourcesOnDispose = false });

    public async Task<JobOptions?> LoadExampleAsync(string id, string profileId)
    {
        if (!_examples.TryGetPath(id, out string path)) throw new FileNotFoundException("Example not found: " + id);
        byte[] content = await File.ReadAllBytesAsync(path);
        bool json = Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);
        return await StoreJobAsync(content, id, json, profileId, path);
    }

    public async Task<JobOptions?> UploadFileAsync(string path, string profileId)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Specify a .dub or .json file path.");
        string full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("File not found: " + full);
        string extension = Path.GetExtension(full).ToLowerInvariant();
        if (extension is not (".dub" or ".json")) throw new ArgumentException("Select a .dub job or a machine .json configuration.");
        long length = new FileInfo(full).Length;
        if (length is 0 or > 10_000_000) throw new ArgumentException("File must be between 1 byte and 10 MB.");
        byte[] content = await File.ReadAllBytesAsync(full);
        bool json = extension == ".json";
        return await StoreJobAsync(content, Path.GetFileName(full), json, profileId, null);
    }

    public async Task<JobOptions?> UploadTextAsync(string text, string profileId)
    {
        if (string.IsNullOrWhiteSpace(text) || System.Text.Encoding.UTF8.GetByteCount(text) > 1_000_000)
            throw new ArgumentException("Enter a .dub program or JSON configuration up to 1 MB.");
        bool json = text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[');
        byte[] content = System.Text.Encoding.UTF8.GetBytes(text);
        return await StoreJobAsync(content, json ? "editor.json" : "editor.dub", json, profileId, null);
    }

    private async Task<JobOptions?> StoreJobAsync(byte[] content, string name, bool json,
        string profileId, string? examplePath)
    {
        MachineProfile profile = _profiles.Get(profileId);
        LaunchScenario scenario = TuiLaunchPlanning.ResolveScenario(_profiles, profile.Id);
        string? dispakMedia = ConfiguredDispakMediaDirectory();
        if (json && examplePath is not null)
            content = await WebExampleAssets.StageAsync(content, examplePath, _examples.Root, _directory, dispakMedia);
        if (!json && scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak)
        {
            string machinePath = Path.Combine(_directory, "machine.json");
            byte[] machineContent;
            if (File.Exists(machinePath))
                machineContent = await File.ReadAllBytesAsync(machinePath);
            else
            {
                string fallbackExample = scenario == LaunchScenario.OsDubna
                    ? "machines/native-dubna-card.json"
                    : "machines/native-dispak.json";
                if (!_examples.TryGetPath(fallbackExample, out string fallback))
                    throw new FileNotFoundException("Native OS machine profile is not available: " + fallbackExample);
                machineContent = await WebExampleAssets.StageAsync(
                    await File.ReadAllBytesAsync(fallback), fallback, _examples.Root, _directory, dispakMedia);
            }
            try
            {
                content = WebExampleAssets.IsDispakConfiguration(machineContent)
                    ? await WebExampleAssets.AttachDispakJobAsync(machineContent, content, _directory)
                    : await WebExampleAssets.AttachCardDeckAsync(machineContent, content, _directory);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or System.Text.Json.JsonException)
            {
                throw new InvalidDataException(ex.Message, ex);
            }
            json = true;
        }
        ResolvedWebJob job;
        try { job = WebJobPreset.Resolve(content, json, _examples); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
        {
            throw new ArgumentException("Invalid JSON configuration: " + ex.Message, ex);
        }
        string jobPath = Path.Combine(_directory, "job.dub");
        await File.WriteAllBytesAsync(jobPath, job.Content);
        if (json)
        {
            await File.WriteAllBytesAsync(Path.Combine(_directory, "machine.json"), job.Content);
            Interlocked.Increment(ref _stagedMachineVersion);
        }
        _store.SetJob(name, job.Options);
        return job.Options;
    }

    public Task QueueExampleAsync(string id, string profileId) => QueueExamplesAsync([id], profileId);

    public async Task QueueExamplesAsync(IReadOnlyList<string> ids, string profileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) throw new ArgumentException("Выберите хотя бы один .dub-пример.", nameof(ids));
        var paths = new List<string>(ids.Count);
        foreach (string id in ids)
        {
            if (string.IsNullOrWhiteSpace(id) || !_examples.TryGetPath(id, out string path))
                throw new FileNotFoundException("Example not found: " + id);
            if (!Path.GetExtension(path).Equals(".dub", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Очередь принимает только .dub-файлы.");
            paths.Add(path);
        }
        await QueueJobsAsync(paths, profileId, cancellationToken);
    }

    public Task QueueJobAsync(string path, string profileId, CancellationToken cancellationToken = default) =>
        QueueJobsAsync([path], profileId, cancellationToken);

    /// <summary>
    /// Stages one or more ordered .dub tasks into the machine JSON used by the next cold OS boot.
    /// Runs without starting a machine and keeps an active live OS session untouched.
    /// </summary>
    public async Task QueueJobsAsync(IReadOnlyList<string> paths, string profileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0) throw new ArgumentException("Specify at least one .dub file path.", nameof(paths));
        var staged = new List<(string Name, byte[] Content)>(paths.Count);
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Specify a .dub file path.");
            string full = Path.GetFullPath(path);
            if (!File.Exists(full)) throw new FileNotFoundException("File not found: " + full);
            if (!Path.GetExtension(full).Equals(".dub", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Queue accepts only .dub task files.");
            byte[] content = await File.ReadAllBytesAsync(full, cancellationToken);
            if (content.Length is 0 or > 10_000_000)
                throw new ArgumentException("File must be between 1 byte and 10 MB.");
            staged.Add((Path.GetFileName(full), content));
        }
        MachineProfile selected = _profiles.Get(profileId);
        string machinePath = Path.Combine(_directory, "machine.json");
        byte[] machineContent;
        if (File.Exists(machinePath))
            machineContent = await File.ReadAllBytesAsync(machinePath, cancellationToken);
        else
        {
            LaunchScenario scenario = TuiLaunchPlanning.ResolveScenario(_profiles, selected.Id);
            string? profileExample = selected.DefaultExample is { Length: > 0 } example &&
                                     example.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? example
                : null;
            if (profileExample is null)
                profileExample = scenario == LaunchScenario.OsDispak
                    ? "machines/native-dispak.json"
                    : "machines/native-dubna-media.json";
            if (!_examples.TryGetPath(profileExample, out string profilePath))
                throw new FileNotFoundException("Native OS profile is not available: " + profileExample);
            machineContent = await WebExampleAssets.StageAsync(await File.ReadAllBytesAsync(profilePath, cancellationToken),
                profilePath, _examples.Root, _directory, ConfiguredDispakMediaDirectory());
        }
        foreach ((string fileName, byte[] content) in staged)
        {
            machineContent = WebExampleAssets.IsDispakConfiguration(machineContent)
                ? await WebExampleAssets.AppendDispakJobAsync(machineContent, content, fileName, _directory)
                : await WebExampleAssets.AppendCardJobAsync(machineContent, content, fileName, _directory);
        }
        await File.WriteAllBytesAsync(machinePath, machineContent, cancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(_directory, "job.dub"), machineContent, cancellationToken);
        Interlocked.Increment(ref _stagedMachineVersion);
        foreach ((string fileName, _) in staged) _store.AddQueue(fileName);
    }

    /// <summary>Adds .dub files to the session queue; before an OS start they are staged for the next boot.</summary>
    public async Task<QueueReceiptData?> AddJobsToSessionAsync(IReadOnlyList<string> paths, string profileId,
        CancellationToken cancellationToken = default)
    {
        if (IsStartedOsSession()) return await EnqueueLiveJobsAsync(paths, cancellationToken);
        await QueueJobsAsync(paths, profileId, cancellationToken);
        return null;
    }

    /// <summary>Adds .dub examples to the session queue; before an OS start they are staged for the next boot.</summary>
    public async Task<QueueReceiptData?> AddExamplesToSessionAsync(IReadOnlyList<string> ids, string profileId,
        CancellationToken cancellationToken = default)
    {
        if (IsStartedOsSession()) return await EnqueueLiveExamplesAsync(ids, cancellationToken);
        await QueueExamplesAsync(ids, profileId, cancellationToken);
        return null;
    }

    private bool IsStartedOsSession()
    {
        lock (_profileGate)
            return _startedProfileId is not null &&
                   _startedScenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
    }

    public async Task SubmitLiveJobAsync(string exampleId)
    {
        if (!_examples.TryGetPath(exampleId, out string path) ||
            !Path.GetExtension(path).Equals(".dub", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Выберите .dub-пример для работающей ОС.");
        await SubmitLiveJobFileAsync(path);
    }

    public async Task SubmitLiveJobFileAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Укажите путь к .dub-файлу.");
        string full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("Файл не найден: " + full);
        if (!Path.GetExtension(full).Equals(".dub", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("В работающую ОС можно отправлять только .dub-файлы.");
        long length = new FileInfo(full).Length;
        if (length is 0 or > 10_000_000) throw new ArgumentException("Файл должен быть от 1 байта до 10 MB.");
        byte[] content = await File.ReadAllBytesAsync(full);
        string text = System.Text.Encoding.UTF8.GetString(content).TrimStart('\uFEFF');
        LaunchOsFamily osFamily;
        lock (_profileGate) osFamily = _startedOsFamily;
        bool isDispak = osFamily == LaunchOsFamily.Dispak;
        if (isDispak)
        {
            try { Besm6.Runtime.Loading.DispakJobTape.Encode(text); }
            catch (ArgumentException ex) { throw new ArgumentException(ex.Message, ex); }
        }
        else
        {
            string? deckError = Besm6.Runtime.Devices.NativeCardDeckText.ValidateDeck(text);
            if (deckError is not null)
                throw new ArgumentException("Файл не помещается в перфокарты OS Dubna: " + deckError);
        }
        string name = Path.GetFileName(full);
        string mediaPath;
        await using (SessionResourceWorkspace workspace = OpenResourceWorkspace())
        {
            StagedResource staged = await workspace.StageBytesAsync(content, name, maxBytes: 10_000_000);
            mediaPath = Path.Combine(_directory, staged.Name);
        }
        await SendCoreAsync(new WorkerCommand("submitJob", JobPath: mediaPath, Text: name));
        _store.SetJob(name, null);
    }

    /// <summary>Sends a single .dub task through the coordinator's idempotent enqueueJobs command.</summary>
    public Task<QueueReceiptData> EnqueueLiveJobAsync(string path, CancellationToken cancellationToken = default) =>
        EnqueueLiveJobsAsync([path], cancellationToken);

    /// <summary>
    /// Atomically enqueues one or more .dub files into the active native OS session queue through
    /// <c>enqueueJobs</c> and waits for the matching <c>queueReceipt</c>. Works while booting,
    /// while a job is running and after the queue drained when the OS is kept ready.
    /// </summary>
    public async Task<QueueReceiptData> EnqueueLiveJobsAsync(IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0) throw new ArgumentException("Укажите хотя бы один .dub-файл.", nameof(paths));
        var staged = new List<(string StagedName, string DisplayName)>(paths.Count);
        await using SessionResourceWorkspace workspace = OpenResourceWorkspace();
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Укажите путь к .dub-файлу.");
            string full = Path.GetFullPath(path);
            if (!File.Exists(full)) throw new FileNotFoundException("Файл не найден: " + full);
            if (!Path.GetExtension(full).Equals(".dub", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("В работающую ОС можно отправлять только .dub-файлы.");
            long length = new FileInfo(full).Length;
            if (length is 0 or > 10_000_000) throw new ArgumentException("Файл должен быть от 1 байта до 10 MB.");
            byte[] content = await File.ReadAllBytesAsync(full, cancellationToken);
            string displayName = Path.GetFileName(full);
            try
            {
                StagedResource resource = await workspace.StageBytesAsync(content, displayName,
                    maxBytes: 10_000_000, cancellationToken: cancellationToken);
                staged.Add((resource.Name, displayName));
            }
            catch
            {
                await RemoveStagedAsync(workspace, staged.Select(item => item.StagedName));
                throw;
            }
        }
        string commandId = "tui-" + Guid.NewGuid().ToString("N");
        JobRequestItem[] items = staged.Select((item, index) => new JobRequestItem(
            "tui-" + commandId + "-" + index.ToString(CultureInfo.InvariantCulture),
            item.DisplayName,
            item.StagedName)).ToArray();
        var completion = new TaskCompletionSource<QueueReceiptData>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingReceipts[commandId] = completion;
        try
        {
            try
            {
                await SendCoreAsync(new WorkerCommand("enqueueJobs",
                    SessionId: SessionId,
                    CommandId: commandId,
                    Jobs: items));
            }
            catch
            {
                await RemoveStagedAsync(workspace, staged.Select(item => item.StagedName));
                throw;
            }
            QueueReceiptData receipt = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            if (receipt.Status is not (EnqueueJobsStatus.Accepted or EnqueueJobsStatus.Replayed))
            {
                await RemoveStagedAsync(workspace, staged.Select(item => item.StagedName));
                string details = receipt.Issues.Length > 0
                    ? string.Join("; ", receipt.Issues.Select(issue => issue.Code + ": " + issue.Message))
                    : "команда отклонена " + receipt.Status;
                throw new InvalidOperationException("Очередь сеанса отклонила задания: " + details);
            }
            return receipt;
        }
        finally
        {
            _pendingReceipts.TryRemove(commandId, out _);
        }
    }

    private static async Task RemoveStagedAsync(SessionResourceWorkspace workspace, IEnumerable<string> names)
    {
        foreach (string name in names)
        {
            try { await workspace.RemoveOwnedAsync(name, CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public Task<QueueReceiptData> EnqueueLiveExampleAsync(string id, CancellationToken cancellationToken = default) =>
        EnqueueLiveExamplesAsync([id], cancellationToken);

    public async Task<QueueReceiptData> EnqueueLiveExamplesAsync(IReadOnlyList<string> ids,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) throw new ArgumentException("Выберите хотя бы один .dub-пример.", nameof(ids));
        var paths = new List<string>(ids.Count);
        foreach (string id in ids)
        {
            if (string.IsNullOrWhiteSpace(id) || !_examples.TryGetPath(id, out string path) ||
                !Path.GetExtension(path).Equals(".dub", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Выберите .dub-пример для работающей ОС: " + id);
            paths.Add(path);
        }
        return await EnqueueLiveJobsAsync(paths, cancellationToken);
    }

    public Task PauseQueueAsync() => SendCoreAsync(new WorkerCommand("pauseQueue"));
    public Task ResumeQueueAsync() => SendCoreAsync(new WorkerCommand("resumeQueue"));

    public Task RemovePendingJobAsync(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            throw new ArgumentException("Укажите ID ожидающего задания (например, job-1).", nameof(jobId));
        return SendCoreAsync(new WorkerCommand("removePending", JobId: jobId.Trim()));
    }

    public Task RequestSessionSnapshotAsync() => SendCoreAsync(new WorkerCommand("sessionSnapshot"));

    /// <summary>Reads explicit machine-file parameters from the staged session machine.json, if present.</summary>
    public MachineFileParameters? DescribeStagedMachineFile(out string? error) =>
        TuiMachineFileDescriptor.TryLoad(Path.Combine(_directory, "machine.json"), out error);

    public async Task<MediaEntry> UploadMediaAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Specify an image file path.");
        string full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("File not found: " + full);
        long length = new FileInfo(full).Length;
        if (length is 0 or > 8_000_000 || length % 6 != 0)
            throw new ArgumentException("Use a dense image of 48-bit words (6 bytes each), up to 8 MB.");
        byte[] content = await File.ReadAllBytesAsync(full);
        await using SessionResourceWorkspace workspace = OpenResourceWorkspace();
        StagedResource staged = await workspace.StageBytesAsync(content, Path.GetFileName(full),
            maxBytes: 8_000_000);
        string id = staged.Name.StartsWith("media-", StringComparison.Ordinal) &&
                    staged.Name.EndsWith(".bin", StringComparison.Ordinal)
            ? staged.Name[6..^4]
            : Guid.NewGuid().ToString("N");
        var entry = new MediaEntry("upload:" + id, Path.GetFileName(full), "000000000000", (int)(length / 6));
        _store.AddUploadedMedia(entry);
        return entry;
    }

    /// <summary>
    /// Starts a machine. <paramref name="keepOsReady"/> explicitly controls OS retention when
    /// provided; omitting it keeps the legacy profile default (profile.LiveOs/KeepOsReady).
    /// </summary>
    public async Task StartAsync(string profileId, string mode, string speed, long instructionLimit,
        long wallClockLimitMs, bool guestClock, bool statistics, bool jit, bool decodeMemory,
        bool? keepOsReady = null)
    {
        MachineProfile profile = _profiles.Get(profileId);
        LaunchScenario scenario = TuiLaunchPlanning.ResolveScenario(_profiles, profile.Id);
        bool isOs = scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
        bool effectiveKeepOs = isOs && (keepOsReady ?? (profile.LiveOs || profile.KeepOsReady == true));
        lock (_profileGate)
        {
            _startedProfileId = isOs ? profile.Id : null;
            _startedScenario = isOs ? scenario : null;
            _startedOsFamily = scenario == LaunchScenario.OsDispak
                ? LaunchOsFamily.Dispak
                : isOs ? LaunchOsFamily.Dubna : LaunchOsFamily.None;
            _liveOsProfileId = null;
            _keepOsRequested = effectiveKeepOs;
        }
        _store.ClearMachine();
        _store.ClearError();
        await SendCoreAsync(new WorkerCommand("start",
            JobPath: Path.Combine(_directory, "job.dub"),
            Mode: mode,
            Speed: speed,
            InstructionLimit: instructionLimit,
            WallClockLimitMs: wallClockLimitMs,
            GuestClock: guestClock,
            Statistics: statistics,
            MachineModel: profile.MachineModel,
            DecodeMemory: decodeMemory,
            Jit: jit,
            KeepOsReady: effectiveKeepOs));
    }

    public Task PauseAsync() => SendCoreAsync(new WorkerCommand("pause"));
    public Task ResumeAsync() => SendCoreAsync(new WorkerCommand("resume"));
    public Task StepAsync() => SendCoreAsync(new WorkerCommand("step"));
    public Task StopAsync() => SendCoreAsync(new WorkerCommand("stop"));

    public async Task ResetAsync()
    {
        _store.ClearMachine();
        _store.ClearError();
        _store.ClearQueue();
        lock (_profileGate)
        {
            _startedProfileId = null;
            _liveOsProfileId = null;
            _startedScenario = null;
            _startedOsFamily = LaunchOsFamily.None;
            _keepOsRequested = false;
        }
        await SendCoreAsync(new WorkerCommand("reset"));
    }

    public Task RequestSnapshotAsync(int memoryAddress, int memoryCount, bool decodeMemory) =>
        SendCoreAsync(new WorkerCommand("snapshot", MemoryAddress: memoryAddress, MemoryCount: memoryCount,
            DecodeMemory: decodeMemory));

    public Task InputAsync(string text, string? target)
    {
        if (text is null || text.Length > 4096 || text.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new ArgumentException("Enter one line up to 4096 characters without NUL.");
        return SendCoreAsync(new WorkerCommand("input", Text: text, InputTarget: target ?? ""));
    }

    public Task MountAsync(string mediaId, string kind, int unit, string volume, bool readOnly, bool replace) =>
        SendCoreAsync(new WorkerCommand("mount", MediaId: mediaId, Kind: kind, Unit: unit,
            Volume: volume, ReadOnly: readOnly, Replace: replace));

    public Task UnmountAsync(string kind, int unit) =>
        SendCoreAsync(new WorkerCommand("unmount", Kind: kind, Unit: unit));

    public Task ReadMediaAsync(string mediaId, int offset, int count) =>
        SendCoreAsync(new WorkerCommand("readMedia", MediaId: mediaId, MediaOffset: offset, MediaCount: count));

    public Task MediaToMemoryAsync(string mediaId, int offset, int count, int memoryAddress) =>
        SendCoreAsync(new WorkerCommand("mediaToMemory", MediaId: mediaId, MediaOffset: offset,
            MediaCount: count, MemoryAddress: memoryAddress));

    private string? ConfiguredDispakMediaDirectory() =>
        string.IsNullOrWhiteSpace(_config.DispakImages) ? null : _config.ResolvePath(_config.DispakImages);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _session.Dispose(); } catch { }
        await _commandGate.WaitAsync();
        try { _commandGate.Release(); } catch { }
        _commandGate.Dispose();
        string full = Path.GetFullPath(_directory);
        string root = Path.GetFullPath(_sessionsRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
        for (int attempt = 0; attempt < 5 && Directory.Exists(full); attempt++)
        {
            try { Directory.Delete(full, recursive: true); }
            catch (IOException) { await Task.Delay(50); }
            catch (UnauthorizedAccessException) { await Task.Delay(50); }
        }
    }
}
