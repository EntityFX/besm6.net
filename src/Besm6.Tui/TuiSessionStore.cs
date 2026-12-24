using System.Text;
using Besm6.Runtime;
using Besm6.Runtime.Execution;
using Besm6.Session.Hosting;
using Besm6.Session.Jobs;
using Besm6.Session.Protocol;
using Besm6.Session.Sessions;

namespace Besm6.Tui;

/// <summary>Thread-safe view model updated by <c>WorkerSession</c> events and read by the SharpConsoleUI loop.</summary>
public sealed class TuiSessionStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, OutputBuffer> _outputs = new(StringComparer.Ordinal);
    private readonly List<PunchCardData> _cards = [];
    private readonly Dictionary<int, List<byte>> _paperPunch = [];
    private readonly Dictionary<int, CardReaderData> _cardReaders = [];
    private readonly List<PlotterWordData> _plotterWords = [];
    private readonly List<MediaEntry> _uploadedMedia = [];
    private readonly List<string> _queue = [];
    private NativeJobData[] _nativeJobs = [];

    private string _state = "Idle";
    private string _status = "ready";
    private string _error = "";
    private string _jobName = "";
    private JobOptions? _jobOptions;
    private PeripheralProfileData? _peripheralProfile;
    private RegisterData? _registers;
    private MemoryWord[] _memory = [];
    private DetailedMachineState? _machineState;
    private PlotterData? _plotter;
    private StorageData? _storage;
    private MediaViewData? _mediaView;
    private ExecutionStatistics? _statistics;
    private CompletionData? _completion;
    private string? _inputPrompt;
    private SessionSnapshot? _queueSnapshot;
    private QueueReceiptData? _lastQueueReceipt;
    private bool _uploaded;
    private long _version;

    public long Version { get { lock (_gate) return _version; } }
    public string State { get { lock (_gate) return _state; } }
    public string Error { get { lock (_gate) return _error; } }
    public bool Uploaded { get { lock (_gate) return _uploaded; } }
    public JobOptions? JobOptions { get { lock (_gate) return _jobOptions; } }
    public string JobName { get { lock (_gate) return _jobName; } }

    public void SetReady() => Locked(() => _status = "ready");

    public void SetJob(string name, JobOptions? options)
    {
        lock (_gate)
        {
            _jobName = name;
            _jobOptions = options;
            _uploaded = true;
            _error = "";
            _status = options is null ? "job staged: " + name : "job staged: " + name + " (" + options.Format + ")";
            _version++;
        }
    }

    public void ClearQueue() => Locked(() => _queue.Clear());

    public void AddQueue(string name) => Locked(() => _queue.Add(name));

    public void AddUploadedMedia(MediaEntry entry) => Locked(() => _uploadedMedia.Add(entry));

    public void MarkError(string message) => Locked(() =>
    {
        _error = message;
        _status = "error: " + message;
    });

    public void ClearError() => Locked(() => _error = "");

    public void ClearMachine()
    {
        lock (_gate)
        {
            _outputs.Clear();
            _cards.Clear();
            _paperPunch.Clear();
            _cardReaders.Clear();
            _plotterWords.Clear();
            _registers = null;
            _memory = [];
            _machineState = null;
            _plotter = null;
            _storage = null;
            _mediaView = null;
            _statistics = null;
            _completion = null;
            _inputPrompt = null;
            _nativeJobs = [];
            _queueSnapshot = null;
            _lastQueueReceipt = null;
            _version++;
        }
    }

    public void ResetSession()
    {
        lock (_gate)
        {
            _uploaded = false;
            _jobName = "";
            _jobOptions = null;
            _queue.Clear();
            _uploadedMedia.Clear();
            _nativeJobs = [];
            _queueSnapshot = null;
            _lastQueueReceipt = null;
            _error = "";
            _status = "ready";
            _version++;
        }
    }

    public void Apply(WorkerEvent ev)
    {
        lock (_gate)
        {
            _version++;
            switch (ev.Type)
            {
                case "state":
                    if (ev.Data is StateData state)
                    {
                        _state = state.Status;
                        if (_state != "WaitingInput") _inputPrompt = null;
                    }
                    break;
                case "peripherals":
                    _peripheralProfile = ev.Data as PeripheralProfileData;
                    break;
                case "output":
                    if (ev.Data is OutputData output) AppendOutput(output.Channel, output.Text);
                    break;
                case "punchcard":
                    if (ev.Data is PunchCardData card) _cards.Add(card);
                    break;
                case "paperPunch":
                    if (ev.Data is PaperTapePunchData paper)
                    {
                        if (!_paperPunch.TryGetValue(paper.Unit, out List<byte>? bytes))
                            _paperPunch[paper.Unit] = bytes = [];
                        bytes.Add((byte)(paper.Value & 0xFF));
                    }
                    break;
                case "cardReader":
                    if (ev.Data is CardReaderData reader)
                    {
                        if (reader.Event == "column" && _cardReaders.TryGetValue(reader.Unit, out CardReaderData? old))
                            _cardReaders[reader.Unit] = reader with
                            {
                                Cards = old.Cards,
                                Command = old.Command,
                            };
                        else _cardReaders[reader.Unit] = reader;
                    }
                    break;
                case "plotterWord":
                    if (ev.Data is PlotterWordData word) _plotterWords.Add(word);
                    break;
                case "plotter":
                    _plotter = ev.Data as PlotterData;
                    break;
                case "storage":
                    _storage = ev.Data as StorageData;
                    break;
                case "mediaView":
                    _mediaView = ev.Data as MediaViewData;
                    break;
                case "registers":
                    _registers = ev.Data as RegisterData;
                    break;
                case "memory":
                    if (ev.Data is MemoryData memory) _memory = memory.Words;
                    break;
                case "machineRegisters":
                    _machineState = ev.Data as DetailedMachineState;
                    break;
                case "nativeOsJobs":
                    if (ev.Data is NativeJobData[] jobs) _nativeJobs = [.. jobs];
                    break;
                case "queueState":
                case "sessionSnapshot":
                    if (ev.Data is SessionSnapshot queueSnapshot) _queueSnapshot = queueSnapshot;
                    break;
                case "queueReceipt":
                    if (ev.Data is QueueReceiptData receipt)
                    {
                        _lastQueueReceipt = receipt;
                        if (!receipt.Status.Equals(EnqueueJobsStatus.Accepted) &&
                            !receipt.Status.Equals(EnqueueJobsStatus.Replayed) &&
                            receipt.Issues.Length > 0)
                        {
                            _error = string.Join("; ", receipt.Issues.Select(issue => issue.Message));
                            _status = "error: " + _error;
                        }
                    }
                    break;
                case "statistics":
                    _statistics = ev.Data as ExecutionStatistics;
                    break;
                case "inputRequest":
                    if (ev.Data is InputRequestData request) _inputPrompt = request.Prompt;
                    break;
                case "inputAccepted":
                    _inputPrompt = null;
                    break;
                case "commandError":
                case "error":
                    if (ev.Data is ErrorData error)
                    {
                        _error = error.Message;
                        _status = "error: " + error.Message;
                        _inputPrompt = null;
                    }
                    break;
                case "completed":
                    _completion = ev.Data as CompletionData;
                    break;
                case "reset":
                    ClearMachineLocked();
                    break;
            }
        }
    }

    private void Locked(Action action)
    {
        lock (_gate)
        {
            action();
            _version++;
        }
    }

    private void AppendOutput(string channel, string text)
    {
        if (!_outputs.TryGetValue(channel, out OutputBuffer? buffer))
            _outputs[channel] = buffer = new OutputBuffer();
        buffer.Append(text);
    }

    private void ClearMachineLocked()
    {
        _outputs.Clear();
        _cards.Clear();
        _paperPunch.Clear();
        _cardReaders.Clear();
        _plotterWords.Clear();
        _registers = null;
        _memory = [];
        _machineState = null;
        _plotter = null;
        _storage = null;
        _mediaView = null;
        _statistics = null;
        _completion = null;
        _inputPrompt = null;
        _nativeJobs = [];
        _queueSnapshot = null;
        _lastQueueReceipt = null;
    }

    /// <summary>Consistent copy for rendering a frame without holding the lock.</summary>
    public TuiSnapshot Capture()
    {
        lock (_gate)
        {
            var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in _outputs) outputs[pair.Key] = pair.Value.ToString();
            var paper = new Dictionary<int, byte[]>();
            foreach (var pair in _paperPunch) paper[pair.Key] = pair.Value.ToArray();
            return new TuiSnapshot(
                _version, _state, _status, _error, _jobName, _jobOptions, _uploaded,
                _peripheralProfile, _registers, [.. _memory], _machineState,
                outputs, [.. _cards], paper, new Dictionary<int, CardReaderData>(_cardReaders),
                [.. _plotterWords], _plotter, _storage, _mediaView, [.. _uploadedMedia],
                _statistics, _completion, _inputPrompt, [.. _queue], [.. _nativeJobs],
                _queueSnapshot, _lastQueueReceipt);
        }
    }

    private sealed class OutputBuffer
    {
        private const int Maximum = 300_000;
        private readonly StringBuilder _text = new();

        public void Append(string value)
        {
            _text.Append(value);
            if (_text.Length <= Maximum) return;
            int remove = _text.Length - Maximum + (Maximum / 5);
            _text.Remove(0, Math.Min(remove, _text.Length));
        }

        public override string ToString() => _text.ToString();
    }
}

public sealed record TuiSnapshot(
    long Version,
    string State,
    string Status,
    string Error,
    string JobName,
    JobOptions? JobOptions,
    bool Uploaded,
    PeripheralProfileData? PeripheralProfile,
    RegisterData? Registers,
    MemoryWord[] Memory,
    DetailedMachineState? MachineState,
    IReadOnlyDictionary<string, string> Outputs,
    PunchCardData[] Cards,
    IReadOnlyDictionary<int, byte[]> PaperPunch,
    IReadOnlyDictionary<int, CardReaderData> CardReaders,
    PlotterWordData[] PlotterWords,
    PlotterData? Plotter,
    StorageData? Storage,
    MediaViewData? MediaView,
    MediaEntry[] UploadedMedia,
    ExecutionStatistics? Statistics,
    CompletionData? Completion,
    string? InputPrompt,
    string[] Queue,
    NativeJobData[] NativeJobs,
    SessionSnapshot? QueueSnapshot = null,
    QueueReceiptData? LastQueueReceipt = null);
