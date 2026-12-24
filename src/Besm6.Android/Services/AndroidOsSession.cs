using Besm6.Runtime.Configuration;
using Besm6.Runtime.Devices;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Resources;
using Besm6.Session.Sessions;

namespace Besm6.Android.Services;

/// <summary>Lifecycle state of a local Android native-OS session.</summary>
public enum AndroidOsSessionState
{
    Created,
    Preparing,
    Booting,
    Ready,
    Busy,
    Stopping,
    Stopped,
    Failed,
}

/// <summary>Options of one local Android native-OS session (no worker process, no Web server).</summary>
public sealed record AndroidOsSessionOptions
{
    public required LaunchScenario Scenario { get; init; }
    public required string SessionDirectory { get; init; }
    public required string ImageDirectory { get; init; }
    public string? SessionId { get; init; }
    public string? MachineJsonPath { get; init; }
    public bool KeepOsReady { get; init; }
    public ExecutionSpeed Speed { get; init; } = ExecutionSpeed.Max;
    public MachineExecutionModel ExecutionModel { get; init; } = MachineExecutionModel.Functional;
    /// <summary>Native operator instruction budget; 0 uses <see cref="NativeOsBootSession.DefaultInstructionBudget"/>.</summary>
    public long OperatorInstructionBudget { get; init; }
    public long ChunkInstructions { get; init; } = 10_000;
    public int MaxPendingJobs { get; init; } = LaunchQuotas.DefaultMaxPendingJobs;
    public long MaxJobBytes { get; init; } = LaunchQuotas.DefaultMaxJobBytes;
    public long MaxStagedInputBytes { get; init; } = LaunchQuotas.DefaultMaxStagedInputBytesPerSession;
    /// <summary>Separate OS-image working-copy quota (clamped to the design staged-input default).</summary>
    public long MaxImageBytes { get; init; } = LaunchQuotas.DefaultMaxStagedInputBytesPerSession;
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(200);
}

/// <summary>Immutable status/snapshot published by the Android OS session.</summary>
public sealed record AndroidOsStatus(
    string SessionId,
    LaunchScenario Scenario,
    AndroidOsSessionState State,
    bool KeepOsReady,
    bool IsDispak,
    bool PlannerReached,
    NativeOsBootPhase BootPhase,
    long Instructions,
    string? Message,
    string? Error,
    SessionSnapshot Queue);

/// <summary>Progress notification of stage copying, boot and job execution.</summary>
public sealed record AndroidOsProgress(
    string SessionId,
    AndroidOsSessionState State,
    NativeOsBootPhase BootPhase,
    long Instructions,
    long? StageBytesCopied,
    long? StageBytesTotal,
    string? StageFile,
    string? Message);

/// <summary>
/// Narrow runtime adapter over a bootable native OS session. Tests substitute a lightweight fake;
/// the production adapter wraps <see cref="NativeOsBootSession"/> without changing Runtime semantics.
/// </summary>
public interface IAndroidNativeOsSession : IDisposable
{
    bool IsDispak { get; }
    NativeOsBootPhase Phase { get; }
    bool PlannerReached { get; }
    bool AllJobsCompleted { get; }
    long Instructions { get; }
    long JobsRevision { get; }
    IReadOnlyList<NativeOsJobResult> Jobs { get; }
    IReadOnlyList<string> PrinterLines { get; }
    bool RunDispakJob { get; }
    bool DispakJobCompleted { get; }
    bool DispakPrinterCompleted { get; }
    string ConsoleText { get; }
    IReadOnlyList<NativeOsBootStep> Prepare();
    LoadResult RunOperator(long instructionBudget = 0, Action<NativeOsBootProgress>? progress = null);
    int EnqueueJob(NativeOsJobInput job);
}

/// <summary>Creates the native runtime session after staging the working copies.</summary>
public interface IAndroidNativeOsSessionFactory
{
    Task<IAndroidNativeOsSession> CreateAsync(AndroidOsSessionOptions options,
        IProgress<AndroidCopyProgress>? mediaProgress, CancellationToken cancellationToken);
}

/// <summary>Runtime adapter around the real <see cref="NativeOsBootSession"/>.</summary>
public sealed class AndroidNativeOsSession : IAndroidNativeOsSession
{
    private readonly NativeOsBootSession _session;
    private readonly SessionResourceWorkspace _mediaWorkspace;

    public AndroidNativeOsSession(NativeOsBootSession session, SessionResourceWorkspace mediaWorkspace)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _mediaWorkspace = mediaWorkspace ?? throw new ArgumentNullException(nameof(mediaWorkspace));
    }

    public bool IsDispak => _session.IsDispak;
    public NativeOsBootPhase Phase => _session.Phase;
    public bool PlannerReached => _session.PlannerReached;
    public bool AllJobsCompleted => _session.AllJobsCompleted;
    public long Instructions => _session.Instructions;
    public long JobsRevision => _session.JobsRevision;
    public IReadOnlyList<NativeOsJobResult> Jobs => _session.Jobs;
    public IReadOnlyList<string> PrinterLines => _session.PrinterLines;
    public bool RunDispakJob => _session.RunDispakJob;
    public bool DispakJobCompleted => _session.DispakJobCompleted;
    public bool DispakPrinterCompleted => _session.DispakPrinterCompleted;
    public string ConsoleText => _session.ConsoleText;

    public IReadOnlyList<NativeOsBootStep> Prepare() => _session.Prepare();

    public LoadResult RunOperator(long instructionBudget = 0, Action<NativeOsBootProgress>? progress = null) =>
        _session.RunOperator(instructionBudget, progress);

    public int EnqueueJob(NativeOsJobInput job) => _session.EnqueueJob(job);

    public void Dispose() => _mediaWorkspace.Dispose();
}

/// <summary>
/// Production factory: stages imported images into a per-session app-private workspace, writes the
/// session machine JSON and creates <see cref="NativeOsBootSession"/> in-process. Missing images are
/// reported as a structured configuration error and never replaced by a hosted machine.
/// </summary>
public sealed class AndroidOsNativeSessionFactory : IAndroidNativeOsSessionFactory
{
    public async Task<IAndroidNativeOsSession> CreateAsync(AndroidOsSessionOptions options,
        IProgress<AndroidCopyProgress>? mediaProgress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        Directory.CreateDirectory(options.SessionDirectory);
        string mediaDirectory = Path.Combine(options.SessionDirectory, "media");
        if (!Directory.Exists(options.ImageDirectory))
            throw new AndroidOsResourceException(
                "Каталог образов ОС не найден: " + options.ImageDirectory +
                ". Импортируйте образы перед запуском ОС.");
        var workspace = SessionResourceWorkspace.Open(mediaDirectory, new SessionResourceWorkspaceOptions
        {
            Persistent = false,
            DeleteOwnedResourcesOnDispose = true,
            MaxStagedInputBytes = Math.Clamp(options.MaxImageBytes, 1,
                LaunchQuotas.DefaultMaxStagedInputBytesPerSession),
            AllowedSourceRoots = [options.ImageDirectory],
        });
        try
        {
            var request = new AndroidOsStagingRequest(
                options.Scenario,
                options.ImageDirectory,
                options.MachineJsonPath,
                options.Speed,
                options.ExecutionModel,
                Math.Clamp(options.MaxImageBytes, 1, LaunchQuotas.DefaultMaxStagedInputBytesPerSession));
            AndroidOsStagingResult staged;
            try
            {
                staged = await AndroidOsMachineConfigStager.StageAsync(
                    request, options.SessionDirectory, workspace, mediaProgress, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ResourceQuotaExceededException ex)
            {
                throw new AndroidOsResourceException(
                    "Недостаточно места или превышена квота рабочей копии образов ОС: " + ex.Message, ex);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var bootOptions = new NativeOsBootOptions
            {
                Speed = options.Speed,
                ExecutionModel = options.ExecutionModel,
                InstructionBudget = options.OperatorInstructionBudget > 0
                    ? options.OperatorInstructionBudget
                    : NativeOsBootSession.DefaultInstructionBudget,
                ChunkInstructions = options.ChunkInstructions > 0 ? options.ChunkInstructions : 10_000,
            };
            NativeOsBootSession native = NativeOsBootSession.Create(staged.Configuration, bootOptions);
            bool expectedDispak = options.Scenario == LaunchScenario.OsDispak;
            if (native.IsDispak != expectedDispak)
                throw new AndroidOsResourceException("Созданный сеанс ОС не соответствует выбранному сценарию.");
            return new AndroidNativeOsSession(native, workspace);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Local single-owner queue and lifecycle for real guest OS Dubna/DISPAK on Android.
/// The coordinator is the only acceptance point for jobs; the executor loop is the only code that
/// touches the native runtime session. Jobs are accepted before boot, while booting/busy and after
/// the queue drains (with KeepOsReady), while the same booted instance is preserved.
/// </summary>
public sealed class AndroidOsSession : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly AndroidOsSessionOptions _options;
    private readonly IAndroidNativeOsSessionFactory _factory;
    private readonly TimeProvider _timeProvider;
    private readonly string _sessionId;
    private readonly SessionCoordinator _coordinator;
    private readonly CapturedJobContentSource _contentSource;
    private readonly SessionResourceWorkspace _inputWorkspace;
    private readonly SemaphoreSlim _inputGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);

    private AndroidOsSessionState _state = AndroidOsSessionState.Created;
    private bool _keepOsReady;
    private string? _message;
    private string? _error;
    private bool _plannerReached;
    private NativeOsBootPhase _bootPhase = NativeOsBootPhase.Idle;
    private long _instructions;
    private long? _stageBytesCopied;
    private long? _stageBytesTotal;
    private string? _stageFile;
    private CancellationTokenSource? _lifetime;
    private Task? _runTask;
    private bool _started;
    private int _disposed;
    private int _cleanedUp;
    private long _lastProgressTimestamp;

    // Executor-thread-only output cursors.
    private int _printerLineCursor;
    private int _consoleCursor;
    private long _lastJobsRevision = -1;

    public AndroidOsSession(AndroidOsSessionOptions options,
        IAndroidNativeOsSessionFactory? factory = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!AndroidOsResources.IsOsScenario(options.Scenario))
            throw new ArgumentOutOfRangeException(nameof(options),
                "AndroidOsSession supports only OS Dubna and OS DISPAK scenarios.");
        ArgumentException.ThrowIfNullOrWhiteSpace(options.SessionDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ImageDirectory);
        if (options.ChunkInstructions <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "ChunkInstructions must be positive.");
        if (options.OperatorInstructionBudget < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "OperatorInstructionBudget cannot be negative.");
        if (options.ProgressInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ProgressInterval cannot be negative.");
        string sessionDirectory = Path.GetFullPath(options.SessionDirectory);
        if (File.Exists(sessionDirectory))
            throw new ArgumentException("Session directory path is a file.", nameof(options));
        if (Directory.Exists(sessionDirectory) &&
            Directory.EnumerateFileSystemEntries(sessionDirectory).Any())
            throw new ArgumentException("Session directory must be empty or not exist yet.", nameof(options));
        Directory.CreateDirectory(sessionDirectory);
        _options = options;
        _factory = factory ?? new AndroidOsNativeSessionFactory();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _sessionId = string.IsNullOrWhiteSpace(options.SessionId)
            ? "os-" + Guid.NewGuid().ToString("N")
            : options.SessionId;
        _keepOsReady = options.KeepOsReady;
        string inputsDirectory = Path.Combine(sessionDirectory, "inputs");
        _inputWorkspace = SessionResourceWorkspace.Open(inputsDirectory, new SessionResourceWorkspaceOptions
        {
            Persistent = false,
            DeleteOwnedResourcesOnDispose = true,
            MaxStagedInputBytes = Math.Clamp(options.MaxStagedInputBytes, 1,
                LaunchQuotas.DefaultMaxStagedInputBytesPerSession),
        });
        _contentSource = new CapturedJobContentSource();
        _coordinator = new SessionCoordinator(_sessionId, _contentSource, new SessionCoordinatorOptions
        {
            MaxPendingJobs = options.MaxPendingJobs,
            MaxJobBytes = options.MaxJobBytes,
            MaxSessionContentBytes = options.MaxStagedInputBytes,
            ContentValidator = content => ValidateJobContent(options.Scenario, content),
        });
    }

    public string SessionId => _sessionId;
    public LaunchScenario Scenario => _options.Scenario;
    public bool IsDispak => _options.Scenario == LaunchScenario.OsDispak;
    public AndroidOsSessionState State { get { lock (_gate) return _state; } }
    public string? Error { get { lock (_gate) return _error; } }
    public SessionSnapshot GetSnapshot() => _coordinator.GetSnapshot();

    public bool KeepOsReady
    {
        get { lock (_gate) return _keepOsReady; }
    }

    public event Action<AndroidOsStatus>? StatusChanged;
    public event Action<AndroidOsProgress>? ProgressChanged;
    public event Action<string, string>? OutputAppended;

    /// <summary>Explicitly enables or disables keeping the same booted OS instance after the queue drains.</summary>
    public void SetKeepOsReady(bool keepOsReady)
    {
        lock (_gate) _keepOsReady = keepOsReady;
        Wake();
        PublishStatus();
    }

    public AndroidOsStatus GetStatus()
    {
        SessionSnapshot queue = _coordinator.GetSnapshot();
        lock (_gate) return BuildStatusLocked(queue);
    }

    /// <summary>
    /// Copies selected .dub files into the session input workspace and atomically appends them to the
    /// session queue. Works before boot, during boot/busy work and after a KeepOsReady drain.
    /// </summary>
    public async Task<EnqueueJobsResult> AddJobsAsync(IReadOnlyList<string> filePaths,
        string? commandId = null,
        IProgress<AndroidCopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        if (Volatile.Read(ref _disposed) != 0)
            return Rejected(QueueIssueCode.SessionClosed, "Сеанс ОС уже закрыт.");
        EnqueueJobsResult? precheck = RejectIfNotAccepting();
        if (precheck is not null) return precheck;
        if (filePaths.Count == 0)
            return Rejected(QueueIssueCode.InvalidRequest, "Список файлов заданий пуст.");

        await _inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return Rejected(QueueIssueCode.SessionClosed, "Сеанс ОС уже закрыт.");
            precheck = RejectIfNotAccepting();
            if (precheck is not null) return precheck;

            long totalBytes = 0;
            foreach (string path in filePaths)
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    totalBytes += new FileInfo(path).Length;
            }
            var items = new List<JobRequestItem>(filePaths.Count);
            var newlyStaged = new List<(string ContentId, string StagedName)>();
            long fileBase = 0;
            for (int index = 0; index < filePaths.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = filePaths[index];
                if (string.IsNullOrWhiteSpace(path))
                {
                    await CleanupNewStagedAsync(newlyStaged).ConfigureAwait(false);
                    return Rejected(QueueIssueCode.InvalidRequest, "Путь к файлу задания не указан.", "Jobs");
                }
                string name = Path.GetFileName(path);
                if (!string.Equals(Path.GetExtension(name), ".dub", StringComparison.OrdinalIgnoreCase))
                {
                    await CleanupNewStagedAsync(newlyStaged).ConfigureAwait(false);
                    return Rejected(QueueIssueCode.ContentRejected,
                        $"Задание «{name}» должно быть файлом .dub.", "Jobs");
                }
                byte[] bytes;
                try
                {
                    if (!File.Exists(path))
                    {
                        await CleanupNewStagedAsync(newlyStaged).ConfigureAwait(false);
                        return Rejected(QueueIssueCode.ContentUnavailable, $"Файл задания не найден: {name}", "Jobs");
                    }
                    long length = new FileInfo(path).Length;
                    if (length == 0)
                    {
                        await CleanupNewStagedAsync(newlyStaged).ConfigureAwait(false);
                        return Rejected(QueueIssueCode.ContentRejected, $"Задание «{name}» пустое.", "Jobs");
                    }
                    if (length > _coordinator.MaxJobBytes)
                    {
                        await CleanupNewStagedAsync(newlyStaged).ConfigureAwait(false);
                        return Rejected(QueueIssueCode.QuotaExceeded,
                            $"Файл «{name}» превышает лимит {_coordinator.MaxJobBytes} байт.", "Jobs");
                    }
                    bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await CleanupNewStagedAsync(newlyStaged).ConfigureAwait(false);
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await CleanupNewStagedAsync(newlyStaged).ConfigureAwait(false);
                    return Rejected(QueueIssueCode.ContentUnavailable,
                        $"Не удалось прочитать файл «{name}»: {ex.Message}", "Jobs");
                }
                string contentId = "dub-" + Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
                if (!_contentSource.Contains(contentId))
                {
                    var snapshot = new JobContentSnapshot(contentId, bytes);
                    string? stagedName;
                    int fileIndex = index;
                    long baseBytes = fileBase;
                    IProgress<ResourceCopyProgress>? innerProgress = progress is null
                        ? null
                        : new InlineProgress<ResourceCopyProgress>(sample => progress.Report(new AndroidCopyProgress(
                            "job-copy", name, baseBytes + sample.BytesCopied,
                            totalBytes > 0 ? totalBytes : baseBytes + sample.TotalBytes,
                            fileIndex, filePaths.Count)));
                    try
                    {
                        StagedResource staged = await _inputWorkspace.StageBytesAsync(bytes, name,
                            _coordinator.MaxJobBytes, innerProgress, cancellationToken).ConfigureAwait(false);
                        stagedName = staged.Name;
                    }
                    catch (OperationCanceledException)
                    {
                        await CleanupNewStagedAsync(newlyStaged).ConfigureAwait(false);
                        throw;
                    }
                    catch (ResourceQuotaExceededException ex)
                    {
                        await CleanupNewStagedAsync(newlyStaged).ConfigureAwait(false);
                        return Rejected(QueueIssueCode.QuotaExceeded,
                            $"Файл «{name}» превышает квоту очереди: {ex.Message}", "Jobs");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                                   or ObjectDisposedException or InvalidDataException)
                    {
                        await CleanupNewStagedAsync(newlyStaged).ConfigureAwait(false);
                        return Rejected(QueueIssueCode.ContentUnavailable,
                            $"Не удалось подготовить файл «{name}»: {ex.Message}", "Jobs");
                    }
                    _contentSource.Register(contentId, snapshot);
                    newlyStaged.Add((contentId, stagedName));
                }
                fileBase += bytes.Length;
                items.Add(new JobRequestItem("in-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    name, contentId));
            }

            string id = string.IsNullOrWhiteSpace(commandId) ? Guid.NewGuid().ToString("N") : commandId;
            EnqueueJobsResult result = _coordinator.EnqueueJobs(new EnqueueJobsRequest(SessionId, id, items));
            if (!result.Succeeded)
            {
                await CleanupNewStagedAsync(newlyStaged).ConfigureAwait(false);
                return result;
            }
            PublishStatus();
            Wake();
            return result;
        }
        finally
        {
            _inputGate.Release();
        }
    }

    public QueueOperationResult PauseQueue()
    {
        QueueOperationResult result = _coordinator.PauseQueue();
        PublishStatus();
        return result;
    }

    public QueueOperationResult ResumeQueue()
    {
        QueueOperationResult result = _coordinator.ResumeQueue();
        PublishStatus();
        if (result.Succeeded) Wake();
        return result;
    }

    public QueueOperationResult RemovePending(string jobId)
    {
        QueueOperationResult result = _coordinator.RemovePending(jobId);
        PublishStatus();
        if (result.Succeeded) Wake();
        return result;
    }

    /// <summary>
    /// Starts the local OS session. The returned task completes when the session ends (closed after the
    /// queue, stopped, or failed); with KeepOsReady it stays alive for further jobs until stopped/disposed.
    /// </summary>
    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_started) throw new InvalidOperationException("Сеанс ОС уже запущен.");
            _started = true;
            _state = AndroidOsSessionState.Preparing;
            _message = "Подготовка ресурсов ОС…";
            _error = null;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            CancellationToken token = _lifetime.Token;
            _runTask = Task.Factory.StartNew(
                () => RunLoopAsync(token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
            return _runTask;
        }
    }

    public void RequestStop(string? reason = null)
    {
        string message = string.IsNullOrWhiteSpace(reason) ? "Сеанс остановлен пользователем." : reason;
        CancellationTokenSource? cancellation;
        bool started;
        lock (_gate)
        {
            if (_state is AndroidOsSessionState.Stopped or AndroidOsSessionState.Failed) return;
            started = _started;
            if (!started)
            {
                _state = AndroidOsSessionState.Stopped;
                _message = message;
            }
            else
            {
                _state = AndroidOsSessionState.Stopping;
                _message = "Остановка…";
            }
            cancellation = _lifetime;
        }
        _coordinator.BeginClose(message);
        _coordinator.CompleteClose();
        if (cancellation is not null)
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { /* session already disposed */ }
        }
        Wake();
        PublishStatus();
        if (!started) _ = CleanupAsync();
    }

    public async Task StopAsync(string? reason = null)
    {
        RequestStop(reason);
        Task? run;
        lock (_gate) run = _runTask;
        if (run is not null)
        {
            try { await run.ConfigureAwait(false); }
            catch (Exception)
            {
                // RunLoopAsync reports errors through status; stop must not throw.
            }
        }
        else
        {
            await CleanupAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (State != AndroidOsSessionState.Stopped && State != AndroidOsSessionState.Failed)
                RequestStop("Сеанс закрыт.");
            Task? run;
            lock (_gate) run = _runTask;
            if (run is not null)
            {
                try { await run.ConfigureAwait(false); }
                catch (Exception) { /* dispose is best effort */ }
            }
            await CleanupAsync().ConfigureAwait(false);
        }
        finally
        {
            _inputGate.Dispose();
            _wake.Dispose();
        }
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        IAndroidNativeOsSession? native = null;
        try
        {
            var mediaProgress = new InlineProgress<AndroidCopyProgress>(OnMediaProgress);
            native = await _factory.CreateAsync(_options, mediaProgress, token).ConfigureAwait(false);
            if (native.IsDispak != IsDispak)
                throw new AndroidOsResourceException("Созданный сеанс ОС не соответствует выбранному сценарию.");
            SetState(AndroidOsSessionState.Booting, "Загрузка ОС…");
            PublishStatus();

            var submitter = new AndroidNativeJobSubmitter(native);
            bool prepared = false;
            bool bootReached = false;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                TryDispatch(native, submitter);
                SyncRuntimeJobs(native);
                if (!prepared)
                {
                    native.Prepare();
                    prepared = true;
                    UpdateRuntimeFields(native);
                    CollectOutput(native);
                    PublishStatus();
                }
                SessionSnapshot snapshot = _coordinator.GetSnapshot();
                string? failedJobError = FindFailedJob(snapshot);
                if (failedJobError is not null || native.Phase == NativeOsBootPhase.Failed)
                {
                    FailSession(failedJobError ?? "Сессия ОС завершилась ошибкой.");
                    return;
                }
                if (snapshot.IsClosed || snapshot.IsClosing)
                {
                    FinishStopped("Сеанс закрыт.");
                    return;
                }
                bool needBootRun = !bootReached;
                bool hasActive = snapshot.ActiveCount > 0;
                if (needBootRun || hasActive)
                {
                    if (hasActive)
                    {
                        string? activeName = snapshot.Jobs.FirstOrDefault(job =>
                            job.Status is JobStatus.Submitted or JobStatus.Running or JobStatus.DrainingOutput)?.DisplayName;
                        SetState(AndroidOsSessionState.Busy,
                            activeName is null ? "Выполнение задания…" : $"Выполняется: {activeName}");
                    }
                    else
                    {
                        SetState(AndroidOsSessionState.Booting, "Загрузка ОС…");
                    }
                    LoadResult result = native.RunOperator(_options.OperatorInstructionBudget,
                        progress => OnNativeProgress(native, progress, token));
                    token.ThrowIfCancellationRequested();
                    SyncRuntimeJobs(native);
                    UpdateRuntimeFields(native);
                    CollectOutput(native);
                    PublishStatus();
                    snapshot = _coordinator.GetSnapshot();
                    if (native.Phase == NativeOsBootPhase.Failed || result.ErrorMessage is not null)
                    {
                        FailSession(result.ErrorMessage ?? "Сессия ОС завершилась ошибкой.");
                        return;
                    }
                    if (!bootReached)
                    {
                        if (!native.PlannerReached)
                        {
                            FailSession(result.LimitExceeded
                                ? "Лимит команд исчерпан до готовности ОС."
                                : "ОС не дошла до готовности.");
                            return;
                        }
                        bootReached = true;
                    }
                    failedJobError = FindFailedJob(snapshot);
                    if (failedJobError is not null)
                    {
                        FailSession(failedJobError);
                        return;
                    }
                    if (snapshot.ActiveCount > 0)
                    {
                        FailSession(native.Phase == NativeOsBootPhase.Failed
                            ? "Сессия ОС завершилась ошибкой."
                            : "Задание не завершилось в пределах бюджета выполнения ОС.");
                        return;
                    }
                    if (native.IsDispak && native.RunDispakJob && native.PlannerReached &&
                        native.DispakJobCompleted && !native.DispakPrinterCompleted)
                    {
                        FailSession("Печать задания Диспака не завершилась до лимита.");
                        return;
                    }
                    continue;
                }

                bool keepGoing;
                bool keepAlive = false;
                snapshot = _coordinator.GetSnapshot();
                if (snapshot.IsClosed || snapshot.IsClosing)
                {
                    FinishStopped("Сеанс закрыт.");
                    return;
                }
                if (snapshot.QueueState == JobQueueState.Running && snapshot.PendingCount > 0)
                {
                    keepGoing = true;
                }
                else if (KeepOsReady || snapshot.PendingCount > 0)
                {
                    keepAlive = true;
                    keepGoing = false;
                }
                else if (_coordinator.TryCloseIfEmpty())
                {
                    keepAlive = false;
                    keepGoing = false;
                }
                else
                {
                    keepAlive = false;
                    keepGoing = true;
                }
                if (keepGoing) continue;
                if (keepAlive)
                {
                    SetState(AndroidOsSessionState.Ready,
                        snapshot.PendingCount > 0 && snapshot.QueueState == JobQueueState.Paused
                            ? "Очередь приостановлена; ОС готова."
                            : "ОС готова к заданиям.");
                    await WaitForWakeAsync(token).ConfigureAwait(false);
                    continue;
                }
                FinishStopped("Очередь выполнена; сеанс завершён.");
                return;
            }
        }
        catch (OperationCanceledException)
        {
            FinishStopped("Сеанс остановлен.");
        }
        catch (AndroidOsResourceException ex)
        {
            FailSession(ex.Message);
        }
        catch (Exception ex)
        {
            FailSession(string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message);
        }
        finally
        {
            if (native is not null)
            {
                try { native.Dispose(); }
                catch (Exception) { /* runtime session disposal must not hide the outcome */ }
            }
            await CleanupAsync().ConfigureAwait(false);
        }
    }

    private void TryDispatch(IAndroidNativeOsSession native, IJobSubmitter submitter)
    {
        SessionSnapshot before = _coordinator.GetSnapshot();
        if (before.QueueState != JobQueueState.Running || before.PendingCount == 0 ||
            before.ActiveCount > 0 || before.IsClosed || before.IsClosing)
            return;
        JobDispatchResult dispatch = _coordinator.DispatchPending(submitter);
        if (dispatch.Status == JobDispatchStatus.Submitted)
        {
            SyncRuntimeJobs(native);
            PublishStatus();
        }
        else if (dispatch.Status == JobDispatchStatus.Failed)
        {
            PublishStatus();
        }
    }

    private void SyncRuntimeJobs(IAndroidNativeOsSession native)
    {
        bool changed = false;
        IReadOnlyList<NativeOsJobResult> jobs = native.Jobs;
        long revision = native.JobsRevision;
        for (int index = 0; index < jobs.Count; index++)
        {
            NativeOsJobResult job = jobs[index];
            JobStatus status = job.Failed ? JobStatus.Failed
                : job.Completed ? JobStatus.Succeeded
                : job.Started ? JobStatus.Running
                : JobStatus.Submitted;
            changed |= _coordinator.UpdateJobFromRuntime(job.Index, status,
                job.StartInstruction, job.EndInstruction, job.ErrorMessage);
        }
        if (revision != _lastJobsRevision)
        {
            _lastJobsRevision = revision;
        }
        if (changed) PublishStatus();
    }

    private void UpdateRuntimeFields(IAndroidNativeOsSession native)
    {
        lock (_gate)
        {
            _plannerReached = native.PlannerReached;
            _bootPhase = native.Phase;
            if (native.Instructions > _instructions) _instructions = native.Instructions;
        }
    }

    private void OnNativeProgress(IAndroidNativeOsSession native, NativeOsBootProgress progress,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _instructions = Math.Max(_instructions, progress.Instructions);
            _bootPhase = progress.Phase;
            _plannerReached = native.PlannerReached;
        }
        SyncRuntimeJobs(native);
        long now = _timeProvider.GetTimestamp();
        bool publish = _lastProgressTimestamp == 0 ||
            _timeProvider.GetElapsedTime(_lastProgressTimestamp, now) >= _options.ProgressInterval;
        if (!publish) return;
        _lastProgressTimestamp = now;
        UpdateRuntimeFields(native);
        CollectOutput(native);
        SessionSnapshot queue = _coordinator.GetSnapshot();
        AndroidOsProgress sample;
        lock (_gate)
        {
            sample = new AndroidOsProgress(_sessionId, _state, _bootPhase, _instructions,
                _stageBytesCopied, _stageBytesTotal, _stageFile, _message);
        }
        RaiseProgress(sample);
        RaiseStatus(BuildStatus(queue));
    }

    private AndroidOsStatus BuildStatus(SessionSnapshot queue)
    {
        lock (_gate) return BuildStatusLocked(queue);
    }

    private void OnMediaProgress(AndroidCopyProgress progress)
    {
        lock (_gate)
        {
            _stageBytesCopied = progress.BytesCopied;
            _stageBytesTotal = progress.TotalBytes;
            _stageFile = progress.FileName;
        }
        long now = _timeProvider.GetTimestamp();
        bool publish = _lastProgressTimestamp == 0 ||
            _timeProvider.GetElapsedTime(_lastProgressTimestamp, now) >= _options.ProgressInterval;
        if (!publish) return;
        _lastProgressTimestamp = now;
        SessionSnapshot queue = _coordinator.GetSnapshot();
        AndroidOsProgress sample;
        lock (_gate)
        {
            sample = new AndroidOsProgress(_sessionId, _state, _bootPhase, _instructions,
                _stageBytesCopied, _stageBytesTotal, _stageFile, _message);
        }
        RaiseProgress(sample);
        RaiseStatus(BuildStatus(queue));
    }

    private void CollectOutput(IAndroidNativeOsSession native)
    {
        IReadOnlyList<string> lines = native.PrinterLines;
        while (_printerLineCursor < lines.Count)
        {
            string line = lines[_printerLineCursor++];
            if (!string.IsNullOrEmpty(line)) EmitOutput(DeviceChannels.Printer, line);
        }
        string console = native.ConsoleText ?? string.Empty;
        if (console.Length > _consoleCursor)
        {
            string delta = console[_consoleCursor..];
            _consoleCursor = console.Length;
            if (delta.Length > 0) EmitOutput(DeviceChannels.Terminal, delta);
        }
    }

    private void EmitOutput(string channel, string text)
    {
        try { OutputAppended?.Invoke(channel, text); }
        catch (Exception) { /* a UI listener must never stop the executor */ }
    }

    private async Task WaitForWakeAsync(CancellationToken token)
    {
        try { await _wake.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        // Coalesce accumulated wake-ups; re-evaluation happens in the caller loop.
        while (_wake.Wait(0)) { }
    }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* already signalled */ }
        catch (ObjectDisposedException) { /* disposed */ }
    }

    private void SetState(AndroidOsSessionState state, string? message = null)
    {
        bool changed;
        lock (_gate)
        {
            changed = _state != state || !string.Equals(_message, message, StringComparison.Ordinal);
            _state = state;
            if (message is not null) _message = message;
        }
        if (changed) PublishStatus();
    }

    private void FailSession(string error)
    {
        string message = string.IsNullOrWhiteSpace(error) ? "Сессия ОС завершилась ошибкой." : error;
        _coordinator.FailActiveJobs(message);
        _coordinator.BeginClose(message);
        _coordinator.CompleteClose();
        lock (_gate)
        {
            _state = AndroidOsSessionState.Failed;
            _error = message;
            _message = "Ошибка: " + message;
        }
        PublishStatus();
    }

    private void FinishStopped(string reason)
    {
        if (!_coordinator.IsClosed)
        {
            _coordinator.BeginClose(reason);
            _coordinator.CompleteClose();
        }
        lock (_gate)
        {
            if (_state != AndroidOsSessionState.Failed)
            {
                _state = AndroidOsSessionState.Stopped;
                _message = reason;
            }
        }
        PublishStatus();
    }

    private void PublishStatus()
    {
        SessionSnapshot queue = _coordinator.GetSnapshot();
        AndroidOsStatus status;
        lock (_gate) status = BuildStatusLocked(queue);
        RaiseStatus(status);
    }

    private AndroidOsStatus BuildStatusLocked(SessionSnapshot queue) => new(
        _sessionId, _options.Scenario, _state, _keepOsReady, IsDispak, _plannerReached, _bootPhase,
        _instructions, _message, _error, queue);

    private void RaiseStatus(AndroidOsStatus status)
    {
        try { StatusChanged?.Invoke(status); }
        catch (Exception) { /* listener failure must not affect the executor */ }
    }

    private void RaiseProgress(AndroidOsProgress progress)
    {
        try { ProgressChanged?.Invoke(progress); }
        catch (Exception) { /* listener failure must not affect the executor */ }
    }

    private EnqueueJobsResult? RejectIfNotAccepting()
    {
        if (_coordinator.IsClosed || _coordinator.IsClosing)
        {
            QueueIssueCode code = _coordinator.IsClosing && !_coordinator.IsClosed
                ? QueueIssueCode.SessionClosing
                : QueueIssueCode.SessionClosed;
            string message = code == QueueIssueCode.SessionClosing
                ? "Сеанс ОС закрывается и не принимает задания."
                : "Сеанс ОС закрыт. Запустите новый сеанс с включённым «Оставить ОС загруженной», " +
                  "чтобы добавлять задания после опустошения очереди.";
            return Rejected(code, message);
        }
        AndroidOsSessionState state = State;
        if (state == AndroidOsSessionState.Failed)
            return Rejected(QueueIssueCode.RuntimeFailed,
                "Сеанс ОС завершился с ошибкой; создайте новый сеанс.");
        if (state == AndroidOsSessionState.Stopping)
            return Rejected(QueueIssueCode.SessionClosing, "Сеанс ОС останавливается.");
        return null;
    }

    private static EnqueueJobsResult Rejected(QueueIssueCode code, string message, string? field = null) =>
        new(EnqueueJobsStatus.Rejected, null,
            Array.AsReadOnly([new QueueIssue(code, message, field)]));

    private static string? FindFailedJob(SessionSnapshot snapshot)
    {
        foreach (JobSnapshot job in snapshot.Jobs)
            if (job.Status == JobStatus.Failed)
                return job.ErrorMessage ?? $"Задание «{job.DisplayName}» завершилось ошибкой.";
        return null;
    }

    private static string? ValidateJobContent(LaunchScenario scenario, JobContentSnapshot content)
    {
        string text = content.DecodeText();
        if (string.IsNullOrWhiteSpace(text)) return "Задание .dub пустое.";
        if (scenario == LaunchScenario.OsDispak)
        {
            try { DispakJobTape.Encode(text); }
            catch (ArgumentException ex) { return "Задание не кодируется для Диспака: " + ex.Message; }
            return null;
        }
        string? deckError = NativeCardDeckText.ValidateDeck(text);
        return deckError is null
            ? null
            : "Колода .dub не может быть перфорирована для ОС Дубна: " + deckError;
    }

    private async Task CleanupNewStagedAsync(List<(string ContentId, string StagedName)> staged)
    {
        foreach ((string contentId, string stagedName) in staged)
        {
            _contentSource.Remove(contentId);
            try { await _inputWorkspace.RemoveOwnedAsync(stagedName).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // Cleanup is best effort; session disposal removes remaining owned copies.
            }
        }
        staged.Clear();
    }

    private async Task CleanupAsync()
    {
        if (Interlocked.Exchange(ref _cleanedUp, 1) != 0) return;
        try
        {
            await _inputGate.WaitAsync().ConfigureAwait(false);
            try
            {
                try { await _inputWorkspace.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { /* owned resource cleanup is best effort */ }
                _contentSource.Clear();
            }
            finally
            {
                _inputGate.Release();
            }
            try
            {
                if (Directory.Exists(_options.SessionDirectory))
                    Directory.Delete(_options.SessionDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Leftover temporary files are recreated under a new unique session directory.
            }
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by DisposeAsync cleanup.
        }
    }

    /// <summary>
    /// Content-addressed snapshot store for accepted job inputs. Content is fixed when added:
    /// later edits to the source file produce a new content id and cannot mutate pending jobs.
    /// </summary>
    private sealed class CapturedJobContentSource : IJobContentSource
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, JobContentSnapshot> _snapshots = new(StringComparer.Ordinal);

        public bool Contains(string contentId)
        {
            lock (_gate) return _snapshots.ContainsKey(contentId);
        }

        public void Register(string contentId, JobContentSnapshot snapshot)
        {
            lock (_gate) _snapshots[contentId] = snapshot;
        }

        public void Remove(string contentId)
        {
            lock (_gate) _snapshots.Remove(contentId);
        }

        public void Clear()
        {
            lock (_gate) _snapshots.Clear();
        }

        public JobContentCaptureResult Capture(string contentId)
        {
            if (string.IsNullOrWhiteSpace(contentId))
                return JobContentCaptureResult.Failed("A content id is required.");
            lock (_gate)
            {
                return _snapshots.TryGetValue(contentId, out JobContentSnapshot? snapshot)
                    ? JobContentCaptureResult.Ok(snapshot)
                    : JobContentCaptureResult.Failed("The prepared job content is not available in this session.");
            }
        }
    }

    private sealed class AndroidNativeJobSubmitter : IJobSubmitter
    {
        private readonly IAndroidNativeOsSession _session;

        public AndroidNativeJobSubmitter(IAndroidNativeOsSession session) => _session = session;

        public JobSubmissionResult Submit(JobSubmission submission)
        {
            string text = submission.Content.DecodeText();
            if (string.IsNullOrWhiteSpace(text)) return JobSubmissionResult.Failed("Задание .dub пустое.");
            string kind;
            string payload;
            if (_session.IsDispak)
            {
                try { payload = DispakJobTape.Encode(text); }
                catch (ArgumentException ex) { return JobSubmissionResult.Failed(ex.Message); }
                kind = "paperTape";
            }
            else
            {
                string? deckError = NativeCardDeckText.ValidateDeck(text);
                if (deckError is not null)
                    return JobSubmissionResult.Failed(
                        "Колода .dub не может быть перфорирована для ОС Дубна: " + deckError);
                payload = text;
                kind = "card";
            }
            try
            {
                int index = _session.EnqueueJob(new NativeOsJobInput(kind, payload, 0, submission.DisplayName));
                return JobSubmissionResult.Accepted(index);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return JobSubmissionResult.Failed(ex.Message);
            }
        }
    }

}
