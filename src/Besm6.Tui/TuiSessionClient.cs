using Besm6.Runtime.Configuration;
using Besm6.Session.Hosting;
using Besm6.Session.Protocol;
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
    private string? _startedProfileId;
    private string? _liveOsProfileId;
    private bool _keepOsRequested;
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
        string? dispakMedia = ConfiguredDispakMediaDirectory();
        if (json && examplePath is not null)
            content = await WebExampleAssets.StageAsync(content, examplePath, _examples.Root, _directory, dispakMedia);
        if (!json && profile.MachineModel is "os-boot" or "native-boot")
        {
            string machinePath = Path.Combine(_directory, "machine.json");
            byte[] machineContent;
            if (File.Exists(machinePath))
                machineContent = await File.ReadAllBytesAsync(machinePath);
            else
            {
                if (!_examples.TryGetPath("machines/native-dubna-card.json", out string fallback))
                    throw new FileNotFoundException("Native OS Dubna machine profile is not available.");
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
        if (json) await File.WriteAllBytesAsync(Path.Combine(_directory, "machine.json"), job.Content);
        _store.SetJob(name, job.Options);
        return job.Options;
    }

    public async Task QueueExampleAsync(string id, string profileId)
    {
        if (!_examples.TryGetPath(id, out string path)) throw new FileNotFoundException("Example not found: " + id);
        if (!Path.GetExtension(path).Equals(".dub", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Очередь принимает только .dub-файлы.");
        await QueueJobAsync(path, profileId);
    }

    public async Task QueueJobAsync(string path, string profileId)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Specify a .dub file path.");
        string full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("File not found: " + full);
        if (!Path.GetExtension(full).Equals(".dub", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Queue accepts only .dub task files.");
        byte[] content = await File.ReadAllBytesAsync(full);
        if (content.Length is 0 or > 10_000_000) throw new ArgumentException("File must be between 1 byte and 10 MB.");
        MachineProfile selected = _profiles.Get(profileId);
        string machinePath = Path.Combine(_directory, "machine.json");
        byte[] machineContent;
        if (File.Exists(machinePath))
            machineContent = await File.ReadAllBytesAsync(machinePath);
        else
        {
            string profileExample = selected.Id switch
            {
                "dispak" => "machines/native-dispak.json",
                "os-dubna-card" => "machines/native-dubna-card.json",
                _ => "machines/native-dubna-media.json",
            };
            if (!_examples.TryGetPath(profileExample, out string profilePath))
                throw new FileNotFoundException("Native OS profile is not available.");
            machineContent = await WebExampleAssets.StageAsync(await File.ReadAllBytesAsync(profilePath),
                profilePath, _examples.Root, _directory, ConfiguredDispakMediaDirectory());
        }
        string fileName = Path.GetFileName(full);
        byte[] merged = WebExampleAssets.IsDispakConfiguration(machineContent)
            ? await WebExampleAssets.AppendDispakJobAsync(machineContent, content, fileName, _directory)
            : await WebExampleAssets.AppendCardJobAsync(machineContent, content, fileName, _directory);
        await File.WriteAllBytesAsync(machinePath, merged);
        await File.WriteAllBytesAsync(Path.Combine(_directory, "job.dub"), merged);
        _store.AddQueue(fileName);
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
        string? startedProfileId;
        lock (_profileGate) startedProfileId = _startedProfileId;
        bool isDispak = startedProfileId is not null &&
            string.Equals(_profiles.Get(startedProfileId).OsFamily, "Dispak", StringComparison.OrdinalIgnoreCase);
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
        string mediaPath = Path.Combine(_directory, "media-" + Guid.NewGuid().ToString("N") + ".bin");
        await File.WriteAllBytesAsync(mediaPath, content);
        string name = Path.GetFileName(full);
        await SendCoreAsync(new WorkerCommand("submitJob", JobPath: mediaPath, Text: name));
        _store.SetJob(name, null);
    }

    public async Task<MediaEntry> UploadMediaAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Specify an image file path.");
        string full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("File not found: " + full);
        long length = new FileInfo(full).Length;
        if (length is 0 or > 8_000_000 || length % 6 != 0)
            throw new ArgumentException("Use a dense image of 48-bit words (6 bytes each), up to 8 MB.");
        string id = Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(Path.Combine(_directory, "media-" + id + ".bin"), await File.ReadAllBytesAsync(full));
        var entry = new MediaEntry("upload:" + id, Path.GetFileName(full), "000000000000", (int)(length / 6));
        _store.AddUploadedMedia(entry);
        return entry;
    }

    public async Task StartAsync(string profileId, string mode, string speed, long instructionLimit,
        long wallClockLimitMs, bool guestClock, bool statistics, bool jit, bool decodeMemory,
        bool keepOsReady = false)
    {
        MachineProfile profile = _profiles.Get(profileId);
        bool effectiveKeepOs = profile.OsProfile && (keepOsReady || profile.LiveOs || profile.KeepOsReady == true);
        lock (_profileGate)
        {
            _startedProfileId = profile.OsProfile ? profile.Id : null;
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
