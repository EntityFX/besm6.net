using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Besm6.Android.Mvvm;
using Besm6.Android.Services;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Sessions;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Storage;
using MachineProfileCatalog = Besm6.Session.Hosting.MachineProfileCatalog;

namespace Besm6.Android.ViewModels;

/// <summary>
/// Screen state and commands for the local machine. The MAUI view binds only to
/// this model; all machine callbacks are marshalled to the UI thread here.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    private static readonly string[] DevicePlotter =
    [
        DeviceChannels.Watanabe,
        DeviceChannels.Calcomp,
        DeviceChannels.Tektronix,
    ];

    private static readonly string[] FontFamilies = ["monospace", "sans-serif", "serif"];
    private static readonly int[] MemoryWordCounts = [16, 32, 64, 128];

    private readonly AssetInstaller _installer;
    private readonly SettingsStore _settingsStore;
    private readonly ThemeService _theme;
    private readonly MachineRunService _runService;
    private readonly IUiDispatcher _dispatcher;
    private readonly DeviceTextBuffer _deviceBuffer = new();
    private readonly CodeSearchService _search;
    private readonly Stopwatch _runClock = new();
    private readonly string _examplesDirectory;

    private static readonly string[] PlotterTypes = ["Watanabe", "Calcomp", "Tektronix"];

    private ExampleEntry? _selectedExample;
    private string _code = string.Empty;
    private string _status = "Подготовка…";
    private string _inputText = string.Empty;
    private string _inputPrompt = string.Empty;
    private string _deviceInput = string.Empty;
    private string _deviceText = string.Empty;
    private string _deviceTitle = string.Empty;
    private string _registersText = "Снимок регистров ещё не получен.";
    private string _popupTitle = string.Empty;
    private string _popupError = string.Empty;
    private bool _isInitialized;
    private bool _isBusy;
    private bool _isRunning;
    private bool _isWaitingInput;
    private bool _isPaused;
    private bool _isSettingsOpen;
    private bool _isRegistersOpen;
    private bool _isDeviceOpen;
    private bool _isTerminalDevice;
    private bool _isPlotterDevice;
    private bool _isSearchOpen;
    private bool _isMemoryOpen;
    private string _activeTab = "code";
    private string _terminalText = string.Empty;
    private string _printerText = string.Empty;
    private string _punchText = string.Empty;
    private string _searchQuery = string.Empty;
    private string _searchStatus = string.Empty;
    private SearchHit? _selectedSearchHit;
    private readonly ObservableCollection<SearchHit> _searchResults = new();
    private string _memoryAddressText = "1000";
    private string _memoryText = "Снимок памяти ещё не получен.";
    private string _plotterText = string.Empty;
    private int _plotterTypeIndex;
    private RunSettings _settings = RunSettings.Default;
    private RegisterSnapshot? _snapshot;
    private RunOutcome? _lastOutcome;
    private int _speedIndex;
    private int _modelIndex;
    private string _instructionLimitText = string.Empty;
    private string _wallClockSecondsText = string.Empty;
    private bool _guestClock;
    private bool _statistics;
    private bool _debugMode;
    private bool _useWallClock = true;
    private bool _loopDetect;
    private bool _hangDetect;
    private bool _forexAsFortran;
    private int _fontFamilyIndex;
    private double _outputFontSize = 10.5;
    private double _editorFontSize = 11;
    private int _memoryWordsIndex = 1;
    private int _numberBaseIndex;

    private MachineProfileCatalog? _catalog;
    private string _presetId = AndroidLaunchPresets.DefaultPresetId;
    private int _selectedScenarioIndex;
    private int _selectedExtendedIndex;
    private bool _keepOsReady;
    private bool _isOsScenarioSelected;
    private string _planSummary = "План запуска ещё не рассчитан.";
    private string _osSessionStatusText = "Сеанс ОС не запущен.";
    private string _osQueueSummary = "Очередь пуста.";
    private string _osResourceStatusText = string.Empty;
    private string _lifecycleNotice =
        "Сеанс ОС живёт в процессе приложения: при уходе в фон он продолжается, пока процесс не " +
        "остановлен системой. После потери процесса очередь и состояние ОС не сохраняются — " +
        "потребуется новый запуск и повторное добавление заданий.";
    private string _operationProgressText = string.Empty;
    private bool _isOperationInProgress;
    private readonly ObservableCollection<OsQueueItem> _osQueueItems = new();
    private AndroidOsSession? _osSession;
    private CancellationTokenSource? _osOperationCts;
    private long _lastProgressPostTimestamp;
    private int _lastProgressPercent = -1;

    public MainViewModel(
        AssetInstaller installer,
        SettingsStore settingsStore,
        ThemeService theme,
        MachineRunService runService,
        IUiDispatcher dispatcher)
    {
        _installer = installer;
        _settingsStore = settingsStore;
        _theme = theme;
        _runService = runService;
        _dispatcher = dispatcher;
        _examplesDirectory = installer.ExamplesDirectory;
        _search = new CodeSearchService(_examplesDirectory);

        RunCommand = new RelayCommand(() => _ = RunAsync(), () => CanRun);
        StopCommand = new RelayCommand(Stop, () => IsRunning);
        OpenSettingsCommand = new RelayCommand(OpenSettings);
        OpenRegistersCommand = new RelayCommand(() => SelectTab("registers"));
        OpenDeviceCommand = new RelayCommand<string>(OpenDevice);
        SelectTabCommand = new RelayCommand<string>(SelectTab);
        OpenSearchCommand = new RelayCommand(() => SelectTab("search"));
        SearchFilesCommand = new RelayCommand(() => _ = SearchAsync());
        OpenMemoryCommand = new RelayCommand(OpenMemory);
        InspectMemoryCommand = new RelayCommand(InspectMemory);
        ToggleThemeCommand = new RelayCommand(ToggleTheme);
        PauseCommand = new RelayCommand(Pause, () => IsDebugMode && IsRunning && !IsPaused);
        StepCommand = new RelayCommand(Step, () => IsDebugMode && IsPaused);
        ResumeCommand = new RelayCommand(Resume, () => IsDebugMode && IsPaused);
        ClosePopupCommand = new RelayCommand(ClosePopup);
        ApplySettingsCommand = new RelayCommand(ApplySettings);
        SendInputCommand = new RelayCommand(SendInput);
        SendDeviceInputCommand = new RelayCommand(SendDeviceInput);
        AddOsJobsCommand = new RelayCommand(() => _ = AddOsJobsAsync());
        PauseOsQueueCommand = new RelayCommand(PauseOsQueue);
        ResumeOsQueueCommand = new RelayCommand(ResumeOsQueue);
        RemovePendingJobCommand = new RelayCommand<string>(RemovePendingJob);
        ImportOsImagesCommand = new RelayCommand(() => _ = ImportOsImagesAsync());
        ImportMachineJsonCommand = new RelayCommand(() => _ = ImportMachineJsonAsync());
        CancelOsOperationCommand = new RelayCommand(CancelOsOperation, () => IsOperationInProgress);

        _runService.OutputAppended += OnOutputAppended;
        _runService.PhaseChanged += OnPhaseChanged;
        _runService.RegistersChanged += OnRegistersChanged;
        _runService.MemoryChanged += OnMemoryChanged;
        _runService.InputRequested += OnInputRequested;
        _runService.Completed += OnCompleted;
    }

    public ObservableCollection<ExampleEntry> Examples { get; } = new();
    public IReadOnlyList<string> SpeedOptions { get; } =
    [
        "Максимальная",
        "Как на БЭСМ-6 (original)",
        "Виртуальная",
    ];
    public IReadOnlyList<string> ModelOptions { get; } =
    [
        "Дубна",
        "Дубна + БРЗ/БРС",
        "Supervisor (функциональный)",
        "Supervisor (аппаратный)",
    ];
    public IReadOnlyList<string> FontFamilyOptions { get; } =
    [
        "Моноширинный",
        "Системный",
        "С засечками",
    ];
    public IReadOnlyList<string> MemoryWordsOptions { get; } = ["16", "32", "64", "128"];
    public IReadOnlyList<string> NumberBaseOptions { get; } =
    [
        "Восьмеричная",
        "Десятичная",
        "Шестнадцатеричная",
    ];
    public IReadOnlyList<string> ScenarioOptions { get; } =
        AndroidLaunchPresets.FirstLevel.Select(option => option.Title).ToArray();
    public IReadOnlyList<string> ExtendedScenarioOptions { get; } =
        new[] { "Расширенные: не выбрано" }
            .Concat(AndroidLaunchPresets.Extended.Select(option => "Расширенные: " + option.Title))
            .ToArray();
    public ObservableCollection<OsQueueItem> OsQueueItems => _osQueueItems;
    public IReadOnlyList<AndroidLaunchScenarioOption> ExtendedOptions => AndroidLaunchPresets.Extended;

    public RelayCommand RunCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand OpenRegistersCommand { get; }
    public RelayCommand<string> OpenDeviceCommand { get; }
    public RelayCommand<string> SelectTabCommand { get; }
    public RelayCommand OpenSearchCommand { get; }
    public RelayCommand SearchFilesCommand { get; }
    public RelayCommand OpenMemoryCommand { get; }
    public RelayCommand InspectMemoryCommand { get; }
    public RelayCommand PauseCommand { get; }
    public RelayCommand StepCommand { get; }
    public RelayCommand ResumeCommand { get; }
    public RelayCommand ToggleThemeCommand { get; }
    public RelayCommand ClosePopupCommand { get; }
    public RelayCommand ApplySettingsCommand { get; }
    public RelayCommand SendInputCommand { get; }
    public RelayCommand SendDeviceInputCommand { get; }
    public RelayCommand AddOsJobsCommand { get; }
    public RelayCommand PauseOsQueueCommand { get; }
    public RelayCommand ResumeOsQueueCommand { get; }
    public RelayCommand<string> RemovePendingJobCommand { get; }
    public RelayCommand ImportOsImagesCommand { get; }
    public RelayCommand ImportMachineJsonCommand { get; }
    public RelayCommand CancelOsOperationCommand { get; }

    public int SelectedScenarioIndex
    {
        get => _selectedScenarioIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, AndroidLaunchPresets.FirstLevel.Count - 1);
            if (!SetProperty(ref _selectedScenarioIndex, clamped)) return;
            if (_selectedExtendedIndex != 0)
            {
                _selectedExtendedIndex = 0;
                OnPropertyChanged(nameof(SelectedExtendedIndex));
            }
            SelectPreset(AndroidLaunchPresets.FirstLevel[clamped].PresetId);
        }
    }

    public int SelectedExtendedIndex
    {
        get => _selectedExtendedIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, AndroidLaunchPresets.Extended.Count);
            if (!SetProperty(ref _selectedExtendedIndex, clamped)) return;
            if (clamped == 0) return;
            AndroidLaunchScenarioOption option = AndroidLaunchPresets.Extended[clamped - 1];
            _selectedScenarioIndex = option.Scenario == LaunchScenario.StandaloneMachine
                ? AndroidLaunchPresets.FirstLevel.Count - 1
                : 0;
            OnPropertyChanged(nameof(SelectedScenarioIndex));
            SelectPreset(option.PresetId);
        }
    }

    public bool IsOsScenarioSelected
    {
        get => _isOsScenarioSelected;
        private set
        {
            if (SetProperty(ref _isOsScenarioSelected, value))
            {
                OnPropertyChanged(nameof(IsNotOsScenarioSelected));
                OnPropertyChanged(nameof(RunButtonText));
            }
        }
    }

    public bool IsNotOsScenarioSelected => !IsOsScenarioSelected;

    public bool KeepOsReady
    {
        get => _keepOsReady;
        set
        {
            if (!SetProperty(ref _keepOsReady, value)) return;
            _settingsStore.SaveKeepOsReady(value);
            if (IsOsScenarioSelected && _osSession is { } session)
                session.SetKeepOsReady(value);
            RefreshPlanSummary();
            if (!IsOsScenarioSelected && value)
                OsResourceStatusText = "«Оставить ОС загруженной» доступно только для сценариев ОС Дубна/Диспак.";
        }
    }

    public string PlanSummary
    {
        get => _planSummary;
        private set => SetProperty(ref _planSummary, value);
    }

    public string OsSessionStatusText
    {
        get => _osSessionStatusText;
        private set => SetProperty(ref _osSessionStatusText, value);
    }

    public string OsQueueSummary
    {
        get => _osQueueSummary;
        private set => SetProperty(ref _osQueueSummary, value);
    }

    public string OsResourceStatusText
    {
        get => _osResourceStatusText;
        private set => SetProperty(ref _osResourceStatusText, value);
    }

    public string LifecycleNotice
    {
        get => _lifecycleNotice;
        private set => SetProperty(ref _lifecycleNotice, value);
    }

    public string OperationProgressText
    {
        get => _operationProgressText;
        private set
        {
            if (SetProperty(ref _operationProgressText, value))
                OnPropertyChanged(nameof(HasOperationProgressText));
        }
    }

    public bool HasOperationProgressText => !string.IsNullOrWhiteSpace(OperationProgressText);

    public bool CanPauseOsQueue => _osSession is { } session &&
        session.GetSnapshot().QueueState == JobQueueState.Running && !session.GetSnapshot().IsClosed;

    public bool CanResumeOsQueue => _osSession is { } session &&
        session.GetSnapshot().QueueState == JobQueueState.Paused && !session.GetSnapshot().IsClosed;

    public bool IsOperationInProgress
    {
        get => _isOperationInProgress;
        private set
        {
            if (!SetProperty(ref _isOperationInProgress, value)) return;
            CancelOsOperationCommand.RaiseCanExecuteChanged();
            RaiseRunState();
        }
    }

    public string RunButtonText =>
        IsOsScenarioSelected ? "Загрузить ОС и очередь" : "Пуск";

    public string JobPath => Path.Combine(_installer.WorkDirectory, "job.dub");

    public ExampleEntry? SelectedExample
    {
        get => _selectedExample;
        set
        {
            if (!SetProperty(ref _selectedExample, value) || value is null) return;
            LoadExample(value);
        }
    }

    public string Code
    {
        get => _code;
        set
        {
            if (!SetProperty(ref _code, value)) return;
            RunCommand.RaiseCanExecuteChanged();
        }
    }

    public string Status
    {
        get => _status;
        private set
        {
            if (!SetProperty(ref _status, value)) return;
            RaiseStatusColor();
        }
    }

    public string ThemeLabel => _theme.Label;

    public Color StatusColor => LastOutcome is { Success: false, Cancelled: false }
        ? Color.FromArgb("#C24A3A")
        : IsWaitingInput
            ? Color.FromArgb("#C08A2E")
            : IsRunning
                ? Color.FromArgb("#3E8A5A")
                : Color.FromArgb("#8C7C70");

    public string InputText
    {
        get => _inputText;
        set => SetProperty(ref _inputText, value);
    }

    public string InputPrompt
    {
        get => _inputPrompt;
        private set => SetProperty(ref _inputPrompt, value);
    }

    public string DeviceInput
    {
        get => _deviceInput;
        set => SetProperty(ref _deviceInput, value);
    }

    public string DeviceText
    {
        get => _deviceText;
        private set => SetProperty(ref _deviceText, value);
    }

    public string DeviceTitle
    {
        get => _deviceTitle;
        private set => SetProperty(ref _deviceTitle, value);
    }

    public ObservableCollection<SearchHit> SearchResults => _searchResults;

    public string SearchQuery
    {
        get => _searchQuery;
        set => SetProperty(ref _searchQuery, value);
    }

    public string SearchStatus
    {
        get => _searchStatus;
        private set => SetProperty(ref _searchStatus, value);
    }

    public SearchHit? SelectedSearchHit
    {
        get => _selectedSearchHit;
        set
        {
            if (!SetProperty(ref _selectedSearchHit, value) || value is null) return;
            OpenSearchHit(value);
            _dispatcher.Post(() =>
            {
                _selectedSearchHit = null;
                OnPropertyChanged(nameof(SelectedSearchHit));
            });
        }
    }

    public string MemoryAddressText
    {
        get => _memoryAddressText;
        set => SetProperty(ref _memoryAddressText, value);
    }

    public string MemoryText
    {
        get => _memoryText;
        private set => SetProperty(ref _memoryText, value);
    }

    public string PlotterText
    {
        get => _plotterText;
        private set => SetProperty(ref _plotterText, value);
    }

    public IReadOnlyList<string> PlotterTypeOptions => PlotterTypes;

    public int PlotterTypeIndex
    {
        get => _plotterTypeIndex;
        set
        {
            if (!SetProperty(ref _plotterTypeIndex, value)) return;
            OnPropertyChanged(nameof(PlotterKind));
            PlotterText = _deviceBuffer.Get(PlotterKind);
        }
    }

    public string PlotterKind => PlotterTypes[Math.Clamp(PlotterTypeIndex, 0, PlotterTypes.Length - 1)]
        .ToLowerInvariant();

    public string RegistersText
    {
        get => _registersText;
        private set => SetProperty(ref _registersText, value);
    }

    public string PopupTitle
    {
        get => _popupTitle;
        private set => SetProperty(ref _popupTitle, value);
    }

    public string PopupError
    {
        get => _popupError;
        private set
        {
            if (!SetProperty(ref _popupError, value)) return;
            OnPropertyChanged(nameof(HasPopupError));
        }
    }

    public bool HasPopupError => !string.IsNullOrEmpty(PopupError);

    public bool IsInitialized
    {
        get => _isInitialized;
        private set
        {
            if (SetProperty(ref _isInitialized, value)) RaiseRunState();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value)) RaiseRunState();
        }
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!SetProperty(ref _isRunning, value)) return;
            StopCommand.RaiseCanExecuteChanged();
            RaiseRunState();
            RaiseStatusColor();
        }
    }

    public bool IsWaitingInput
    {
        get => _isWaitingInput;
        private set
        {
            if (SetProperty(ref _isWaitingInput, value)) RaiseStatusColor();
        }
    }

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (!SetProperty(ref _isPaused, value)) return;
            RaiseDebugCommands();
        }
    }

    public bool IsDebugMode => Settings.DebugMode;

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        private set
        {
            if (SetProperty(ref _isSettingsOpen, value)) OnPropertyChanged(nameof(IsPopupOpen));
        }
    }

    public bool IsRegistersOpen
    {
        get => _isRegistersOpen;
        private set
        {
            if (SetProperty(ref _isRegistersOpen, value)) OnPropertyChanged(nameof(IsPopupOpen));
        }
    }

    public bool IsDeviceOpen
    {
        get => _isDeviceOpen;
        private set
        {
            if (SetProperty(ref _isDeviceOpen, value)) OnPropertyChanged(nameof(IsPopupOpen));
        }
    }

    public bool IsSearchOpen
    {
        get => _isSearchOpen;
        private set
        {
            if (SetProperty(ref _isSearchOpen, value)) OnPropertyChanged(nameof(IsPopupOpen));
        }
    }

    public bool IsMemoryOpen
    {
        get => _isMemoryOpen;
        private set
        {
            if (SetProperty(ref _isMemoryOpen, value)) OnPropertyChanged(nameof(IsPopupOpen));
        }
    }

    public bool IsPopupOpen => IsSettingsOpen;

    public string ActiveTab => _activeTab;
    public bool IsCodeTab => _activeTab == "code";
    public bool IsSearchTab => _activeTab == "search";
    public bool IsRegistersTab => _activeTab == "registers";
    public bool IsLampTab => _activeTab == "lamps";
    public bool IsMemoryTab => _activeTab == "memory";
    public bool IsTerminalTab => _activeTab == "terminal";
    public bool IsPrinterTab => _activeTab == "print";
    public bool IsPunchTab => _activeTab == "punch";
    public bool IsPlotterTab => _activeTab == "plotter";

    public string TerminalText
    {
        get => _terminalText;
        private set => SetProperty(ref _terminalText, value);
    }

    public string PrinterText
    {
        get => _printerText;
        private set => SetProperty(ref _printerText, value);
    }

    public string PunchText
    {
        get => _punchText;
        private set => SetProperty(ref _punchText, value);
    }

    public bool IsTerminalDevice
    {
        get => _isTerminalDevice;
        private set => SetProperty(ref _isTerminalDevice, value);
    }

    public bool IsPlotterDevice
    {
        get => _isPlotterDevice;
        private set
        {
            if (!SetProperty(ref _isPlotterDevice, value)) return;
            OnPropertyChanged(nameof(IsRawDevice));
        }
    }

    public bool IsRawDevice => !IsPlotterDevice;

    public bool CanRun => IsInitialized && !IsBusy && !IsRunning && !IsOperationInProgress;

    public RunSettings Settings
    {
        get => _settings;
        private set
        {
            if (!SetProperty(ref _settings, value)) return;
            OnPropertyChanged(nameof(IsDebugMode));
            RaiseDebugCommands();
        }
    }

    public bool DebugMode
    {
        get => _debugMode;
        set => SetProperty(ref _debugMode, value);
    }

    public RegisterSnapshot? Snapshot
    {
        get => _snapshot;
        private set => SetProperty(ref _snapshot, value);
    }

    public RunOutcome? LastOutcome
    {
        get => _lastOutcome;
        private set
        {
            if (SetProperty(ref _lastOutcome, value)) RaiseStatusColor();
        }
    }

    public int SpeedIndex
    {
        get => _speedIndex;
        set => SetProperty(ref _speedIndex, value);
    }

    public int ModelIndex
    {
        get => _modelIndex;
        set
        {
            if (!SetProperty(ref _modelIndex, value)) return;
            if (value == (int)MachineModel.SupervisorHardware) DebugMode = false;
            OnPropertyChanged(nameof(IsDebugEnabled));
        }
    }

    public bool IsDebugEnabled => ModelIndex != (int)MachineModel.SupervisorHardware;

    public bool UseWallClock
    {
        get => _useWallClock;
        set => SetProperty(ref _useWallClock, value);
    }

    public bool LoopDetect
    {
        get => _loopDetect;
        set => SetProperty(ref _loopDetect, value);
    }

    public bool HangDetect
    {
        get => _hangDetect;
        set => SetProperty(ref _hangDetect, value);
    }

    public bool ForexAsFortran
    {
        get => _forexAsFortran;
        set => SetProperty(ref _forexAsFortran, value);
    }

    public int FontFamilyIndex
    {
        get => _fontFamilyIndex;
        set
        {
            if (!SetProperty(ref _fontFamilyIndex, value)) return;
            OnPropertyChanged(nameof(OutputFontFamily));
        }
    }

    public string OutputFontFamily =>
        FontFamilies[Math.Clamp(FontFamilyIndex, 0, FontFamilies.Length - 1)];

    public double OutputFontSize
    {
        get => _outputFontSize;
        set => SetProperty(ref _outputFontSize, value);
    }

    public double EditorFontSize
    {
        get => _editorFontSize;
        set => SetProperty(ref _editorFontSize, value);
    }

    public int MemoryWordsIndex
    {
        get => _memoryWordsIndex;
        set => SetProperty(ref _memoryWordsIndex, value);
    }

    public int MemoryWords => MemoryWordCounts[Math.Clamp(MemoryWordsIndex, 0, MemoryWordCounts.Length - 1)];

    public int NumberBaseIndex
    {
        get => _numberBaseIndex;
        set => SetProperty(ref _numberBaseIndex, value);
    }

    public NumberBase NumberBase => (NumberBase)Math.Clamp(NumberBaseIndex, 0, 2);

    public string InstructionLimitText
    {
        get => _instructionLimitText;
        set => SetProperty(ref _instructionLimitText, value);
    }

    public string WallClockSecondsText
    {
        get => _wallClockSecondsText;
        set => SetProperty(ref _wallClockSecondsText, value);
    }

    public bool GuestClock
    {
        get => _guestClock;
        set => SetProperty(ref _guestClock, value);
    }

    public bool Statistics
    {
        get => _statistics;
        set => SetProperty(ref _statistics, value);
    }

    public async Task InitializeAsync()
    {
        try
        {
            await Task.Run(() => _installer.EnsureInstalled());
            var catalog = new ExampleCatalog(_examplesDirectory);
            var entries = await Task.Run(catalog.Load);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                Examples.Clear();
                foreach (var entry in entries) Examples.Add(entry);
                Settings = _settingsStore.Load();
                ApplySavedPresetSelection(_settingsStore.LoadPresetId());
                _keepOsReady = _settingsStore.LoadKeepOsReady();
                OnPropertyChanged(nameof(KeepOsReady));
                ApplyDisplay(_settingsStore.LoadDisplay());
                IsInitialized = true;
                Status = entries.Count == 0
                    ? "Примеры не найдены."
                    : $"Готово. Примеров: {entries.Count}.";
                SelectedExample = ExampleCatalog.FindPreferred(entries);
                EnsureCatalogOrNull();
                RefreshPlanSummary();
                UpdateOsResourceStatus();
                RefreshRunButtonAndCommands();
            });
        }
        catch (Exception ex)
        {
            await MainThread.InvokeOnMainThreadAsync(() => Status = "Ошибка подготовки: " + ex.Message);
        }
    }

    private void ApplyDisplay(DisplaySettings display)
    {
        int fontIndex = Array.FindIndex(FontFamilies,
            value => string.Equals(value, display.OutputFontFamily, StringComparison.Ordinal));
        FontFamilyIndex = fontIndex < 0 ? 0 : fontIndex;
        OutputFontSize = display.OutputFontSize;
        EditorFontSize = display.EditorFontSize;
        int wordsIndex = Array.IndexOf(MemoryWordCounts, display.MemoryWords);
        MemoryWordsIndex = wordsIndex < 0 ? 1 : wordsIndex;
        NumberBaseIndex = (int)display.NumberBase;
    }

    private void LoadExample(ExampleEntry entry)
    {
        try
        {
            Code = File.ReadAllText(entry.FullPath, Encoding.UTF8);
            Status = "Загружен пример " + entry.RelativePath + ".";
        }
        catch (Exception ex)
        {
            Status = "Не удалось открыть пример: " + ex.Message;
        }
    }

    private async Task RunAsync()
    {
        if (!CanRun) return;
        if (IsOsScenarioSelected)
        {
            await RunOsScenarioAsync();
            return;
        }
        if (ValidateSelectedPlan() is null) return;
        if (!Settings.TryValidate(out string? settingsError))
        {
            Status = settingsError ?? "Некорректные настройки.";
            return;
        }
        if (string.IsNullOrWhiteSpace(Code))
        {
            Status = "Текст задания пуст.";
            return;
        }

        IsBusy = true;
        IsRunning = true;
        IsWaitingInput = false;
        _runClock.Restart();
        LastOutcome = null;
        InputText = string.Empty;
        InputPrompt = string.Empty;
        DeviceInput = string.Empty;
        _deviceBuffer.Clear();
        TerminalText = string.Empty;
        PrinterText = string.Empty;
        PunchText = string.Empty;
        PlotterText = string.Empty;
        Status = "Загрузка задания…";

        try
        {
            string code = Code;
            await Task.Run(() => File.WriteAllText(JobPath, code, new UTF8Encoding(false)));
            await _runService.Start(JobPath, Settings);
        }
        catch (Exception ex)
        {
            Status = "Ошибка запуска: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
            IsRunning = _runService.IsRunning;
            RunCommand.RaiseCanExecuteChanged();
        }
    }

    private void Stop()
    {
        if (_osSession is { } os && os.State is not (AndroidOsSessionState.Stopped or AndroidOsSessionState.Failed))
        {
            _ = StopOsSessionAsync(os);
            return;
        }
        _runService.RequestStop();
        IsPaused = false;
        Status = "Остановка…";
    }

    private void Pause()
    {
        _runService.Pause();
        Status = "Пауза…";
    }

    private void Step()
    {
        _runService.Step();
        IsPaused = false;
        Status = "Шаг…";
    }

    private void Resume()
    {
        _runService.Resume();
        IsPaused = false;
        Status = "Выполнение…";
    }

    private void SendInput()
    {
        if (_runService.SubmitInput(InputText))
        {
            InputText = string.Empty;
            InputPrompt = string.Empty;
            IsWaitingInput = false;
            Status = "Выполнение…";
        }
    }

    private void SendDeviceInput()
    {
        if (_runService.SubmitInput(DeviceInput))
        {
            DeviceInput = string.Empty;
            InputPrompt = string.Empty;
            IsWaitingInput = false;
            Status = "Выполнение…";
        }
    }

    private void OpenSettings()
    {
        PopupError = string.Empty;
        SpeedIndex = Settings.Speed switch
        {
            ExecutionSpeed.Original => 1,
            ExecutionSpeed.Virtual => 2,
            _ => 0,
        };
        ModelIndex = (int)Settings.Model;
        InstructionLimitText = Settings.InstructionLimit.ToString(CultureInfo.InvariantCulture);
        WallClockSecondsText = (Settings.WallClockLimitMs / 1000.0)
            .ToString("0.###", CultureInfo.InvariantCulture);
        GuestClock = Settings.GuestClock;
        Statistics = Settings.CollectStatistics;
        DebugMode = Settings.DebugMode;
        UseWallClock = Settings.UseWallClock;
        LoopDetect = Settings.LoopDetect;
        HangDetect = Settings.HangDetect;
        ForexAsFortran = Settings.ForexAsFortran;
        PopupTitle = "Запуск и очередь";
        IsRegistersOpen = false;
        IsDeviceOpen = false;
        IsSearchOpen = false;
        IsMemoryOpen = false;
        IsSettingsOpen = true;
        EnsureCatalogOrNull();
        RefreshPlanSummary();
        UpdateOsResourceStatus();
        RefreshLiveSession();
    }

    private void ApplySettings()
    {
        if (!long.TryParse(InstructionLimitText, NumberStyles.None, CultureInfo.InvariantCulture,
                out long instructionLimit))
        {
            PopupError = "Лимит команд должен быть целым неотрицательным числом.";
            return;
        }

        string secondsText = (WallClockSecondsText ?? string.Empty).Trim().Replace(',', '.');
        if (!double.TryParse(secondsText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                out double seconds) || seconds < 0 || seconds > 3600)
        {
            PopupError = "Лимит времени должен быть от 0 до 3600 секунд.";
            return;
        }

        var speed = SpeedIndex switch
        {
            1 => ExecutionSpeed.Original,
            2 => ExecutionSpeed.Virtual,
            _ => ExecutionSpeed.Max,
        };
        var model = (MachineModel)Math.Clamp(ModelIndex, 0, ModelOptions.Count - 1);
        long wallClockMs = (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);
        bool debug = model == MachineModel.SupervisorHardware ? false : DebugMode;
        var candidate = new RunSettings(speed, instructionLimit, wallClockMs, model,
            GuestClock, Statistics, debug, UseWallClock, LoopDetect, HangDetect, ForexAsFortran);
        if (!candidate.TryValidate(out string? error))
        {
            PopupError = error ?? "Некорректные настройки.";
            return;
        }

        if (EnsureCatalogOrNull() is not { } catalog)
        {
            PopupError = "Каталог профилей запуска недоступен.";
            return;
        }
        LaunchResolution resolution = AndroidLaunchPresets.Resolve(
            catalog,
            _presetId,
            IsOsScenarioSelected ? null : candidate.InstructionLimit,
            IsOsScenarioSelected && KeepOsReady);
        if (!resolution.Succeeded)
        {
            PopupError = "План запуска содержит ошибки: " + string.Join("; ",
                resolution.Errors.Select(issue => issue.Code.ToString()));
            return;
        }

        var display = new DisplaySettings(OutputFontFamily, OutputFontSize, EditorFontSize,
            MemoryWords, NumberBase);
        if (!display.TryValidate(out string? displayError))
        {
            PopupError = displayError ?? "Некорректные настройки отображения.";
            return;
        }

        Settings = candidate;
        _settingsStore.Save(candidate);
        _settingsStore.SaveDisplay(display);
        _settingsStore.SavePresetId(_presetId);
        _settingsStore.SaveKeepOsReady(KeepOsReady);
        ApplyDisplay(display);
        RefreshPlanSummary();
        UpdateOsResourceStatus();
        RefreshRunButtonAndCommands();
        PopupError = string.Empty;
        ClosePopup();
        Status = "Настройки сохранены.";
    }

    private void SelectTab(string? tab)
    {
        string value = tab is "code" or "search" or "registers" or "lamps" or "memory"
            or "terminal" or "print" or "punch" or "plotter" ? tab : "code";
        if (_activeTab != value)
        {
            _activeTab = value;
            OnPropertyChanged(nameof(ActiveTab));
            NotifyTabFlags();
        }

        switch (value)
        {
            case "registers":
                RegistersText = RegisterFormatter.Format(Snapshot);
                break;
            case "memory":
                if (Snapshot is { } snapshot)
                {
                    int address = snapshot.K == 0 ? 512 : (int)snapshot.K;
                    MemoryAddressText = MemoryAddress(address);
                }
                InspectMemory();
                break;
            case "terminal":
                TerminalText = _deviceBuffer.Get(DeviceChannels.Terminal);
                break;
            case "print":
                PrinterText = _deviceBuffer.Get(DeviceChannels.Printer);
                break;
            case "punch":
                PunchText = _deviceBuffer.Get(DeviceChannels.Punch);
                break;
            case "plotter":
                int index = Array.FindIndex(DevicePlotter, channel => _deviceBuffer.Get(channel).Length > 0);
                PlotterTypeIndex = index < 0 ? 0 : index;
                PlotterText = _deviceBuffer.Get(PlotterKind);
                break;
            case "search":
                SearchStatus = SearchResults.Count == 0
                    ? "Поиск по имени файла и строкам кода."
                    : $"Найдено: {SearchResults.Count}.";
                break;
        }
    }

    private void NotifyTabFlags()
    {
        OnPropertyChanged(nameof(IsCodeTab));
        OnPropertyChanged(nameof(IsSearchTab));
        OnPropertyChanged(nameof(IsRegistersTab));
        OnPropertyChanged(nameof(IsLampTab));
        OnPropertyChanged(nameof(IsMemoryTab));
        OnPropertyChanged(nameof(IsTerminalTab));
        OnPropertyChanged(nameof(IsPrinterTab));
        OnPropertyChanged(nameof(IsPunchTab));
        OnPropertyChanged(nameof(IsPlotterTab));
    }

    private async Task SearchAsync()
    {
        string query = SearchQuery.Trim();
        if (query.Length == 0)
        {
            SearchResults.Clear();
            SearchStatus = "Введите запрос.";
            return;
        }

        SearchStatus = "Поиск…";
        var hits = await Task.Run(() => _search.Search(query));
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            SearchResults.Clear();
            foreach (var hit in hits) SearchResults.Add(hit);
            SearchStatus = hits.Count == 0 ? "Ничего не найдено." : $"Найдено: {hits.Count}.";
        });
    }

    private void OpenSearchHit(SearchHit hit)
    {
        var entry = Examples.FirstOrDefault(item =>
            string.Equals(item.RelativePath, hit.RelativePath, StringComparison.OrdinalIgnoreCase));
        if (entry is not null)
        {
            SelectedExample = entry;
        }
        else
        {
            Code = File.ReadAllText(hit.FullPath, Encoding.UTF8);
        }
        Status = "Открыт " + hit.RelativePath + ".";
        SelectTab("code");
    }

    private void OpenMemory() => SelectTab("memory");

    private void InspectMemory()
    {
        if (!TryParseAddress(MemoryAddressText, out int address))
        {
            Status = "Некорректный адрес памяти.";
            return;
        }
        _runService.RequestMemorySnapshot(address, MemoryWords);
    }

    private string MemoryAddress(int address) => NumberBase switch
    {
        NumberBase.Decimal => address.ToString("D5", CultureInfo.InvariantCulture),
        NumberBase.Hexadecimal => address.ToString("X4", CultureInfo.InvariantCulture),
        _ => Convert.ToString(address, 8).PadLeft(5, '0'),
    };

    private bool TryParseAddress(string? text, out int address)
    {
        text = (text ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            address = 512;
            return true;
        }

        int radix = NumberBase switch
        {
            NumberBase.Decimal => 10,
            NumberBase.Hexadecimal => 16,
            _ => 8,
        };
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            radix = 16;
            text = text[2..];
        }
        else if (text.StartsWith("0d", StringComparison.OrdinalIgnoreCase))
        {
            radix = 10;
            text = text[2..];
        }
        try
        {
            address = Convert.ToInt32(text, radix);
            return address is >= 0 and < 32768;
        }
        catch (FormatException)
        {
            address = 0;
            return false;
        }
        catch (OverflowException)
        {
            address = 0;
            return false;
        }
    }

    private void OpenDevice(string? channel) => SelectTab(channel);

    private void ClosePopup()
    {
        IsSettingsOpen = false;
        IsSearchOpen = false;
        PopupError = string.Empty;
    }

    private void OnOutputAppended(string channel, string text)
    {
        bool trimmed = _deviceBuffer.Append(channel, text);
        _dispatcher.Post(() =>
        {
            switch (channel)
            {
                case DeviceChannels.Terminal:
                    TerminalText = trimmed ? _deviceBuffer.Get(channel) : TerminalText + text;
                    break;
                case DeviceChannels.Printer:
                    PrinterText = trimmed ? _deviceBuffer.Get(channel) : PrinterText + text;
                    break;
                case DeviceChannels.Punch:
                    PunchText = trimmed ? _deviceBuffer.Get(channel) : PunchText + text;
                    break;
            }
            if (channel == PlotterKind)
                PlotterText = trimmed ? _deviceBuffer.Get(channel) : PlotterText + text;
        });
    }

    private void OnPhaseChanged(RunPhase phase)
    {
        _dispatcher.Post(() =>
        {
            switch (phase)
            {
                case RunPhase.Preparing:
                    Status = "Подготовка машины…";
                    IsWaitingInput = false;
                    break;
                case RunPhase.Running:
                    Status = "Выполнение…";
                    IsWaitingInput = false;
                    IsPaused = false;
                    break;
                case RunPhase.Paused:
                    IsPaused = true;
                    Status = "Пауза. Регистры и память доступны.";
                    break;
                case RunPhase.WaitingInput:
                    IsWaitingInput = true;
                    Status = "Ожидание ввода.";
                    break;
                case RunPhase.Stopping:
                    IsWaitingInput = false;
                    IsPaused = false;
                    Status = "Остановка…";
                    break;
                case RunPhase.Completed:
                case RunPhase.Failed:
                    IsWaitingInput = false;
                    IsPaused = false;
                    break;
            }
        });
    }

    private void OnInputRequested(string prompt)
    {
        _dispatcher.Post(() =>
        {
            InputPrompt = string.IsNullOrWhiteSpace(prompt) ? "Введите строку:" : prompt.Trim();
            IsWaitingInput = true;
            Status = "Ожидание ввода.";
            SelectTab("terminal");
        });
    }

    private void OnRegistersChanged(RegisterSnapshot snapshot)
    {
        _dispatcher.Post(() =>
        {
            Snapshot = snapshot;
            RegistersText = RegisterFormatter.Format(snapshot);
            if (IsRunning)
                Status = $"Выполнение · {_runClock.Elapsed.TotalSeconds:0} с · {snapshot.Instructions:N0} команд";
        });
    }

    private void OnMemoryChanged(MemorySnapshot snapshot)
    {
        _dispatcher.Post(() =>
        {
            MemoryText = RegisterFormatter.FormatMemory(snapshot, NumberBase);
            MemoryAddressText = MemoryAddress(snapshot.Address);
        });
    }

    private void OnCompleted(RunOutcome outcome)
    {
        _dispatcher.Post(() =>
        {
            _runClock.Stop();
            LastOutcome = outcome;
            IsRunning = HasLiveOsSession();
            IsWaitingInput = false;
            IsPaused = false;
            Status = outcome.Cancelled
                ? "Остановлено пользователем."
                : outcome.Success
                    ? $"Завершено. Команд: {outcome.Instructions:N0}."
                    : outcome.LimitExceeded
                        ? $"Достигнут лимит. Команд: {outcome.Instructions:N0}."
                        : "Ошибка: " + (outcome.Error ?? "неизвестная причина");
            RaiseRunState();
        });
    }

    private const string DefaultLifecycleNotice =
        "Сеанс ОС живёт в процессе приложения: при уходе в фон он продолжается, пока процесс не " +
        "остановлен системой. После потери процесса очередь и состояние ОС не сохраняются — " +
        "потребуется новый запуск и повторное добавление заданий.";

    private MachineProfileCatalog? EnsureCatalogOrNull()
    {
        if (_catalog is not null) return _catalog;
        try
        {
            _catalog = MachineProfileCatalog.Load(_installer.ProfilesPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            PlanSummary = "Каталог профилей запуска недоступен: " + ex.Message;
            return null;
        }
        return _catalog;
    }

    private void ApplySavedPresetSelection(string presetId)
    {
        AndroidLaunchScenarioOption option = AndroidLaunchPresets.FindOption(presetId);
        _presetId = option.PresetId;
        int extendedIndex = -1;
        for (int index = 0; index < AndroidLaunchPresets.Extended.Count; index++)
        {
            if (string.Equals(AndroidLaunchPresets.Extended[index].PresetId, option.PresetId,
                    StringComparison.OrdinalIgnoreCase))
            {
                extendedIndex = index;
                break;
            }
        }
        _selectedExtendedIndex = extendedIndex < 0 ? 0 : extendedIndex + 1;
        _selectedScenarioIndex = Math.Max(0, AndroidLaunchPresets.FirstLevel
            .ToList().FindIndex(entry => entry.Scenario == option.Scenario));
        _isOsScenarioSelected = AndroidLaunchPresets.IsOsScenario(option.Scenario);
        OnPropertyChanged(nameof(SelectedScenarioIndex));
        OnPropertyChanged(nameof(SelectedExtendedIndex));
        OnPropertyChanged(nameof(IsOsScenarioSelected));
        OnPropertyChanged(nameof(IsNotOsScenarioSelected));
        OnPropertyChanged(nameof(RunButtonText));
    }

    private void SelectPreset(string presetId)
    {
        AndroidLaunchScenarioOption option = AndroidLaunchPresets.FindOption(presetId);
        _presetId = option.PresetId;
        _settingsStore.SavePresetId(_presetId);
        IsOsScenarioSelected = AndroidLaunchPresets.IsOsScenario(option.Scenario);
        ApplyPresetDefaultsToPreview();
        EnsureCatalogOrNull();
        RefreshPlanSummary();
        UpdateOsResourceStatus();
        RefreshRunButtonAndCommands();
    }

    private void ApplyPresetDefaultsToPreview()
    {
        if (EnsureCatalogOrNull() is not { } catalog) return;
        try
        {
            LaunchResolution resolution = AndroidLaunchPresets.Resolve(catalog, _presetId,
                instructionLimit: IsOsScenarioSelected ? null : Settings.InstructionLimit,
                keepOsReady: false);
            if (!resolution.Succeeded || resolution.Plan is null) return;
            RunSettings defaults = LaunchPresetService.ToRunSettings(resolution);
            SpeedIndex = defaults.Speed switch
            {
                ExecutionSpeed.Original => 1,
                ExecutionSpeed.Virtual => 2,
                _ => 0,
            };
            ModelIndex = (int)defaults.Model;
            if (IsOsScenarioSelected || defaults.Model == MachineModel.SupervisorHardware)
                DebugMode = false;
        }
        catch (ArgumentException)
        {
            // A preset without host mapping keeps the current UI values; the plan still explains it.
        }
    }

    private LaunchResolution? ValidateSelectedPlan()
    {
        if (EnsureCatalogOrNull() is not { } catalog)
        {
            Status = "Каталог профилей запуска недоступен.";
            return null;
        }
        LaunchResolution resolution = AndroidLaunchPresets.Resolve(catalog, _presetId,
            instructionLimit: IsOsScenarioSelected ? null : Settings.InstructionLimit,
            keepOsReady: IsOsScenarioSelected && KeepOsReady);
        if (resolution.Succeeded) return resolution;
        Status = "План запуска не сформирован: " +
                 AndroidLaunchPresets.FormatIssues(resolution).Replace(Environment.NewLine, " ").Trim();
        return null;
    }

    private void RefreshPlanSummary()
    {
        if (EnsureCatalogOrNull() is not { } catalog) return;
        LaunchResolution resolution = AndroidLaunchPresets.Resolve(catalog, _presetId,
            instructionLimit: IsOsScenarioSelected ? null : Settings.InstructionLimit,
            keepOsReady: IsOsScenarioSelected && KeepOsReady);
        PlanSummary = AndroidLaunchPresets.FormatPlan(resolution);
    }

    private void RefreshRunButtonAndCommands()
    {
        OnPropertyChanged(nameof(RunButtonText));
        RunCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanPauseOsQueue));
        OnPropertyChanged(nameof(CanResumeOsQueue));
    }

    public void OnAppBackgrounded()
    {
        LifecycleNotice = "Приложение в фоне: сеанс ОС продолжается, пока процесс не остановлен системой. " +
                          "Очередь и состояние ОС не сохраняются после потери процесса.";
    }

    public void RefreshLiveSession()
    {
        LifecycleNotice = DefaultLifecycleNotice;
        if (_osSession is { } session)
        {
            ApplyOsStatus(session, session.GetStatus());
            if (HasLiveOsSession())
                LifecycleNotice = "Живой сеанс ОС восстановлен из процесса приложения. " + DefaultLifecycleNotice;
        }
        UpdateOsResourceStatus();
        RefreshRunButtonAndCommands();
    }

    private bool HasLiveOsSession() =>
        _osSession is { } session &&
        session.State is not (AndroidOsSessionState.Stopped or AndroidOsSessionState.Failed) &&
        !session.GetSnapshot().IsClosed;

    private void UpdateOsResourceStatus()
    {
        AndroidLaunchScenarioOption option = AndroidLaunchPresets.FindOption(_presetId);
        if (AndroidOsResources.IsOsScenario(option.Scenario))
        {
            string images = AndroidOsResources.ImagesDirectory(_installer.RootDirectory, option.Scenario);
            string? machineJson = _settingsStore.LoadMachineJsonPath(option.Scenario);
            try
            {
                IReadOnlyList<string> missing = AndroidOsResources.MissingFiles(
                    option.Scenario, images, machineJson);
                string sourceText = machineJson is null
                    ? "Встроенная конфигурация"
                    : "Импортированный JSON " + Path.GetFileName(machineJson);
                OsResourceStatusText = missing.Count == 0
                    ? $"{sourceText}: образы найдены."
                    : $"{sourceText}: не найдены образы: {string.Join(", ", missing)}. " +
                      "Импортируйте образы ОС (файлы не входят в APK).";
            }
            catch (AndroidOsResourceException ex)
            {
                OsResourceStatusText = ex.Message;
            }
        }
        else if (HasLiveOsSession())
        {
            OsResourceStatusText = "Активный сеанс ОС сохраняется; новый сценарий применится после его " +
                                   "завершения или нового запуска.";
        }
        else
        {
            OsResourceStatusText = "Очередь ОС и импорт образов доступны для сценариев «ОС Дубна» и «ОС Диспак».";
        }
    }

    private AndroidOsSession? CreateOsSession(LaunchResolution resolution)
    {
        ResolvedLaunchPlan plan = resolution.Plan!;
        LaunchScenario scenario = plan.Scenario;
        string sessionId = "os-" + Guid.NewGuid().ToString("N");
        string sessionDirectory = Path.Combine(_installer.WorkDirectory, "os-sessions", sessionId);
        string images = AndroidOsResources.ImagesDirectory(_installer.RootDirectory, scenario);
        string? machineJson = _settingsStore.LoadMachineJsonPath(scenario);
        try
        {
            var options = new AndroidOsSessionOptions
            {
                Scenario = scenario,
                SessionDirectory = sessionDirectory,
                ImageDirectory = images,
                SessionId = sessionId,
                MachineJsonPath = machineJson,
                KeepOsReady = KeepOsReady,
                Speed = plan.Tempo,
                ExecutionModel = plan.Machine.ExecutionModel,
                OperatorInstructionBudget = plan.Limits.NativeInstructionBudget.EffectiveValue,
            };
            var session = new AndroidOsSession(options);
            session.StatusChanged += status => OnOsStatus(session, status);
            session.ProgressChanged += progress => _dispatcher.Post(() =>
            {
                if (ReferenceEquals(_osSession, session)) ApplyOsProgress(progress);
            });
            session.OutputAppended += OnOutputAppended;
            AndroidOsSession? previous = _osSession;
            _osSession = session;
            if (previous is not null) _ = previous.DisposeAsync().AsTask();
            ApplyOsStatus(session, session.GetStatus());
            return session;
        }
        catch (Exception ex)
        {
            Status = "Не удалось создать сеанс ОС: " + ex.Message;
            return null;
        }
    }

    private async Task RunOsScenarioAsync()
    {
        LaunchResolution? resolution = ValidateSelectedPlan();
        if (resolution?.Plan is null ||
            !AndroidLaunchPresets.IsOsScenario(resolution.Plan.Scenario))
        {
            Status = "Выбранный сценарий не является сеансом настоящей ОС.";
            return;
        }
        AndroidOsSession? session = _osSession;
        if (session is not null && HasLiveOsSession() &&
            session.Scenario != resolution.Plan.Scenario)
        {
            string current = session.Scenario == LaunchScenario.OsDubna ? "ОС Дубна" : "ОС Диспак";
            string selected = resolution.Plan.Scenario == LaunchScenario.OsDubna ? "ОС Дубна" : "ОС Диспак";
            Status = $"Очередь принадлежит активному сеансу «{current}»; выбран сценарий «{selected}». " +
                     "Остановите текущий сеанс, чтобы начать новый.";
            return;
        }
        if (session is null || !HasLiveOsSession())
        {
            session = CreateOsSession(resolution);
            if (session is null) return;
        }
        if (session.State != AndroidOsSessionState.Created)
        {
            RefreshLiveSession();
            return;
        }
        SessionSnapshot snapshot = session.GetSnapshot();
        if (snapshot.PendingCount == 0 && !session.KeepOsReady)
        {
            Status = "Очередь ОС пуста: добавьте .dub или включите «Оставить ОС загруженной».";
            return;
        }
        IsRunning = true;
        Status = "Запуск сеанса ОС…";
        try
        {
            Task run = session.RunAsync();
            _ = ObserveOsRunAsync(session, run);
        }
        catch (Exception ex)
        {
            IsRunning = false;
            Status = "Ошибка запуска ОС: " + ex.Message;
        }
        RefreshRunButtonAndCommands();
    }

    private async Task ObserveOsRunAsync(AndroidOsSession session, Task run)
    {
        try
        {
            await run;
        }
        catch (Exception ex)
        {
            _dispatcher.Post(() =>
            {
                if (ReferenceEquals(_osSession, session))
                    Status = "Сеанс ОС: " + ex.Message;
            });
        }
        _dispatcher.Post(() =>
        {
            if (!ReferenceEquals(_osSession, session)) return;
            ApplyOsStatus(session, session.GetStatus());
            IsRunning = _runService.IsRunning;
            if (session.State == AndroidOsSessionState.Failed)
                Status = "Ошибка ОС: " + (session.Error ?? "неизвестная причина");
            else if (session.State == AndroidOsSessionState.Stopped)
                Status = "Сеанс ОС завершён.";
            RefreshRunButtonAndCommands();
        });
    }

    private async Task StopOsSessionAsync(AndroidOsSession session)
    {
        Status = "Остановка сеанса ОС…";
        try
        {
            await session.StopAsync();
        }
        catch (Exception ex)
        {
            Status = "Ошибка остановки ОС: " + ex.Message;
        }
        _dispatcher.Post(() =>
        {
            if (!ReferenceEquals(_osSession, session)) return;
            ApplyOsStatus(session, session.GetStatus());
            IsRunning = _runService.IsRunning;
            RefreshRunButtonAndCommands();
        });
    }

    private void OnOsStatus(AndroidOsSession session, AndroidOsStatus status)
    {
        _dispatcher.Post(() =>
        {
            if (!ReferenceEquals(_osSession, session)) return;
            ApplyOsStatus(session, status);
        });
    }

    private void ApplyOsStatus(AndroidOsSession session, AndroidOsStatus status)
    {
        _osQueueItems.Clear();
        bool canRemove = status.State is not (AndroidOsSessionState.Stopped or AndroidOsSessionState.Failed) &&
                         !status.Queue.IsClosed;
        foreach (JobSnapshot job in status.Queue.Jobs)
        {
            _osQueueItems.Add(new OsQueueItem(
                job.JobId,
                job.DisplayName,
                DescribeJobStatus(job.Status),
                job.ErrorMessage,
                canRemove && job.Status == JobStatus.Pending,
                RemovePendingJobCommand));
        }
        string scenarioText = status.Scenario == LaunchScenario.OsDubna ? "ОС Дубна" : "ОС Диспак";
        string queueState = status.Queue.QueueState switch
        {
            JobQueueState.Running => "приём заданий разрешён",
            JobQueueState.Paused => "подача приостановлена",
            JobQueueState.Closed => "очередь закрыта",
            _ => status.Queue.QueueState.ToString(),
        };
        string summary = $"{DescribeSessionState(status.State)} · {queueState} · ожидает {status.Queue.PendingCount}" +
                         $" · выполняется {status.Queue.ActiveCount} · готово {status.Queue.SucceededCount}" +
                         $" · ошибок {status.Queue.FailedCount}";
        if (status.Queue.CancelledCount > 0) summary += $" · удалено {status.Queue.CancelledCount}";
        if (status.Queue.InterruptedCount > 0) summary += $" · прервано {status.Queue.InterruptedCount}";
        OsQueueSummary = summary;
        string text = $"{scenarioText}: {status.Message ?? DescribeSessionState(status.State)}";
        if (status.Error is not null) text += " — " + status.Error;
        if (status.PlannerReached) text += " · планировщик достигнут";
        text += $" · команд {status.Instructions:N0}";
        text += status.KeepOsReady ? " · ОС удерживается после очереди" : " · после очереди сеанс завершится";
        OsSessionStatusText = text;
        bool active = status.State is AndroidOsSessionState.Preparing or AndroidOsSessionState.Booting
            or AndroidOsSessionState.Ready or AndroidOsSessionState.Busy or AndroidOsSessionState.Stopping;
        IsRunning = active || _runService.IsRunning;
        if (!IsOperationInProgress && status.State != AndroidOsSessionState.Preparing)
            OperationProgressText = string.Empty;
        OnPropertyChanged(nameof(CanPauseOsQueue));
        OnPropertyChanged(nameof(CanResumeOsQueue));
        RefreshRunButtonAndCommands();
        if (status.State == AndroidOsSessionState.Failed && status.Error is not null)
            Status = "Ошибка ОС: " + status.Error;
    }

    private void ApplyOsProgress(AndroidOsProgress progress)
    {
        if (progress.StageBytesCopied is { } copied && progress.StageBytesTotal is > 0 and var total)
        {
            string file = string.IsNullOrWhiteSpace(progress.StageFile) ? "" : " (" + progress.StageFile + ")";
            OperationProgressText = $"Подготовка образов ОС: {FormatMegabytes(copied)} / " +
                                    $"{FormatMegabytes(total)}{file}";
        }
    }

    private static string DescribeSessionState(AndroidOsSessionState state) => state switch
    {
        AndroidOsSessionState.Created => "сеанс создан, ожидает запуска",
        AndroidOsSessionState.Preparing => "подготовка ресурсов ОС",
        AndroidOsSessionState.Booting => "загрузка ОС",
        AndroidOsSessionState.Ready => "ОС готова",
        AndroidOsSessionState.Busy => "выполнение задания",
        AndroidOsSessionState.Stopping => "остановка",
        AndroidOsSessionState.Stopped => "сеанс завершён",
        AndroidOsSessionState.Failed => "ошибка",
        _ => state.ToString(),
    };

    private static string DescribeJobStatus(JobStatus status) => status switch
    {
        JobStatus.Pending => "Ожидает",
        JobStatus.Submitted => "Передано",
        JobStatus.Running => "Выполняется",
        JobStatus.DrainingOutput => "Завершение вывода",
        JobStatus.Succeeded => "Выполнено",
        JobStatus.Failed => "Ошибка",
        JobStatus.Cancelled => "Удалено",
        JobStatus.Interrupted => "Прервано",
        _ => status.ToString(),
    };

    private void PauseOsQueue()
    {
        if (_osSession is not { } session)
        {
            Status = "Сеанс ОС не запущен.";
            return;
        }
        QueueOperationResult result = session.PauseQueue();
        if (!result.Succeeded)
            Status = result.Issues.FirstOrDefault()?.Message ?? "Не удалось приостановить очередь.";
        else
            Status = "Подача новых заданий приостановлена; текущее задание продолжает работу.";
        ApplyOsStatus(session, session.GetStatus());
    }

    private void ResumeOsQueue()
    {
        if (_osSession is not { } session)
        {
            Status = "Сеанс ОС не запущен.";
            return;
        }
        QueueOperationResult result = session.ResumeQueue();
        if (!result.Succeeded)
            Status = result.Issues.FirstOrDefault()?.Message ?? "Не удалось продолжить очередь.";
        else
            Status = "Подача заданий продолжена.";
        ApplyOsStatus(session, session.GetStatus());
    }

    private void RemovePendingJob(string? jobId)
    {
        if (_osSession is not { } session || string.IsNullOrWhiteSpace(jobId)) return;
        QueueOperationResult result = session.RemovePending(jobId);
        Status = result.Succeeded
            ? "Ожидающее задание удалено из очереди."
            : result.Issues.FirstOrDefault()?.Message ?? "Не удалось удалить задание.";
        ApplyOsStatus(session, session.GetStatus());
    }

    private async Task AddOsJobsAsync()
    {
        if (IsOperationInProgress)
        {
            Status = "Дождитесь завершения текущей операции.";
            return;
        }
        AndroidLaunchScenarioOption option = AndroidLaunchPresets.FindOption(_presetId);
        AndroidOsSession? session = _osSession;
        if (session is null || !HasLiveOsSession())
        {
            if (!AndroidOsResources.IsOsScenario(option.Scenario))
            {
                Status = "Выберите сценарий «ОС Дубна» или «ОС Диспак».";
                return;
            }
            LaunchResolution? resolution = ValidateSelectedPlan();
            if (resolution?.Plan is null) return;
            session = CreateOsSession(resolution);
            if (session is null) return;
        }

        IEnumerable<FileResult>? picked;
        try
        {
            picked = await FilePicker.Default.PickMultipleAsync(new PickOptions
            {
                PickerTitle = "Выберите задания .dub для очереди ОС",
            });
        }
        catch (Exception ex)
        {
            Status = "Не удалось открыть выбор файлов: " + ex.Message;
            return;
        }
        if (picked is null) return;
        List<FileResult> files = picked.ToList();
        if (files.Count == 0) return;

        string tempRoot = Path.Combine(FileSystem.CacheDirectory, "besm6-jobs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var cts = new CancellationTokenSource();
        _osOperationCts = cts;
        _lastProgressPercent = -1;
        _lastProgressPostTimestamp = 0;
        IsOperationInProgress = true;
        OperationProgressText = "Подготовка выбранных файлов…";
        try
        {
            var tempPaths = new List<string>();
            int index = 0;
            foreach (FileResult file in files)
            {
                cts.Token.ThrowIfCancellationRequested();
                string safeName = Path.GetFileName(file.FileName ?? string.Empty);
                if (string.IsNullOrWhiteSpace(safeName)) safeName = "job-" + index + ".dub";
                if (!safeName.EndsWith(".dub", StringComparison.OrdinalIgnoreCase))
                {
                    Status = $"Файл «{safeName}» пропущен: задания должны быть .dub.";
                    continue;
                }
                string destination = Path.Combine(tempRoot,
                    index.ToString(CultureInfo.InvariantCulture) + "-" + safeName);
                await using Stream source = await file.OpenReadAsync();
                await using var target = File.Create(destination);
                byte[] buffer = new byte[81_920];
                long copied = 0;
                while (true)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(), cts.Token);
                    if (read == 0) break;
                    await target.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                    copied += read;
                    ReportCopyProgress(new AndroidCopyProgress("pick", safeName, copied, 0, index, files.Count),
                        "Чтение выбранных файлов");
                }
                tempPaths.Add(destination);
                index++;
            }
            if (tempPaths.Count == 0) return;
            var progress = new Progress<AndroidCopyProgress>(sample =>
                ReportCopyProgress(sample, "Подготовка заданий"));
            EnqueueJobsResult result = await session.AddJobsAsync(tempPaths, progress: progress,
                cancellationToken: cts.Token);
            if (!result.Succeeded)
            {
                string errors = string.Join("; ", result.Issues.Select(issue => issue.Message));
                Status = "Задания не добавлены: " + errors;
            }
            else
            {
                string scenarioText = session.Scenario == LaunchScenario.OsDubna ? "ОС Дубна" : "ОС Диспак";
                Status = result.Status == EnqueueJobsStatus.Replayed
                    ? "Команда уже принималась; возвращён прежний результат."
                    : $"В очередь {scenarioText} добавлено заданий: {result.Receipt?.JobIds.Count ?? 0}.";
            }
            ApplyOsStatus(session, session.GetStatus());
        }
        catch (OperationCanceledException)
        {
            Status = "Добавление заданий отменено.";
        }
        catch (Exception ex)
        {
            Status = "Ошибка добавления заданий: " + ex.Message;
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_osOperationCts, cts)) _osOperationCts = null;
            IsOperationInProgress = false;
            OperationProgressText = string.Empty;
            TryDeleteDirectory(tempRoot);
        }
    }

    private async Task ImportOsImagesAsync()
    {
        if (IsOperationInProgress)
        {
            Status = "Дождитесь завершения текущей операции.";
            return;
        }
        AndroidLaunchScenarioOption option = AndroidLaunchPresets.FindOption(_presetId);
        if (!AndroidOsResources.IsOsScenario(option.Scenario))
        {
            Status = "Импорт образов доступен для сценариев «ОС Дубна» и «ОС Диспак».";
            return;
        }
        IEnumerable<FileResult>? picked;
        try
        {
            picked = await FilePicker.Default.PickMultipleAsync(new PickOptions
            {
                PickerTitle = "Выберите файлы образов " +
                              (option.Scenario == LaunchScenario.OsDubna ? "ОС Дубна" : "ОС Диспак"),
            });
        }
        catch (Exception ex)
        {
            Status = "Не удалось открыть выбор файлов: " + ex.Message;
            return;
        }
        if (picked is null) return;
        List<FileResult> files = picked.ToList();
        if (files.Count == 0) return;
        string destinationDirectory = AndroidOsResources.ImagesDirectory(_installer.RootDirectory, option.Scenario);
        AndroidImportSource[] sources = files.Select(file => new AndroidImportSource(
            file.FileName ?? "image.bin",
            TryGetLength(file),
            _ => file.OpenReadAsync())).ToArray();
        var cts = new CancellationTokenSource();
        _osOperationCts = cts;
        _lastProgressPercent = -1;
        _lastProgressPostTimestamp = 0;
        IsOperationInProgress = true;
        OperationProgressText = "Импорт образов ОС…";
        try
        {
            var progress = new Progress<AndroidCopyProgress>(sample =>
                ReportCopyProgress(sample, "Импорт образов ОС"));
            AndroidImportResult result = await AndroidOsResources.ImportFilesAsync(
                destinationDirectory, sources, progress, cts.Token);
            Status = $"Импортировано файлов: {result.Files.Count} ({FormatMegabytes(result.TotalBytes)})." +
                     (HasLiveOsSession() ? " Новые образы применятся к новому сеансу ОС." : string.Empty);
        }
        catch (OperationCanceledException)
        {
            Status = "Импорт образов отменён; частичные файлы удалены.";
        }
        catch (AndroidOsResourceException ex)
        {
            Status = ex.Message;
            OsResourceStatusText = ex.Message;
        }
        catch (Exception ex)
        {
            Status = "Ошибка импорта образов: " + ex.Message;
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_osOperationCts, cts)) _osOperationCts = null;
            IsOperationInProgress = false;
            OperationProgressText = string.Empty;
            UpdateOsResourceStatus();
        }
    }

    private async Task ImportMachineJsonAsync()
    {
        if (IsOperationInProgress)
        {
            Status = "Дождитесь завершения текущей операции.";
            return;
        }
        AndroidLaunchScenarioOption option = AndroidLaunchPresets.FindOption(_presetId);
        if (!AndroidOsResources.IsOsScenario(option.Scenario))
        {
            Status = "Импорт машинного JSON доступен для сценариев «ОС Дубна» и «ОС Диспак».";
            return;
        }
        FileResult? picked;
        try
        {
            picked = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = "Выберите машинный JSON ОС (.json)",
            });
        }
        catch (Exception ex)
        {
            Status = "Не удалось открыть выбор файла: " + ex.Message;
            return;
        }
        if (picked is null) return;
        var cts = new CancellationTokenSource();
        _osOperationCts = cts;
        IsOperationInProgress = true;
        OperationProgressText = "Импорт машинного JSON…";
        try
        {
            await using Stream stream = await picked.OpenReadAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string json = await reader.ReadToEndAsync(cts.Token);
            AndroidMachineJsonImportResult result = await AndroidOsResources.ImportMachineJsonAsync(
                _installer.MachinesDirectory, json, cancellationToken: cts.Token);
            if (result.Scenario != option.Scenario)
            {
                string expected = option.Scenario == LaunchScenario.OsDubna ? "ОС Дубна" : "ОС Диспак";
                Status = $"Машинный JSON относится к «{result.Scenario}» и не подходит для «{expected}».";
            }
            else
            {
                _settingsStore.SaveMachineJsonPath(option.Scenario, result.Path);
                Status = "Машинный JSON импортирован: " + Path.GetFileName(result.Path) +
                         (HasLiveOsSession() ? " (применится к новому сеансу ОС)." : ".");
            }
        }
        catch (OperationCanceledException)
        {
            Status = "Импорт машинного JSON отменён.";
        }
        catch (AndroidOsResourceException ex)
        {
            Status = ex.Message;
        }
        catch (Exception ex)
        {
            Status = "Ошибка импорта машинного JSON: " + ex.Message;
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_osOperationCts, cts)) _osOperationCts = null;
            IsOperationInProgress = false;
            OperationProgressText = string.Empty;
            UpdateOsResourceStatus();
        }
    }

    private void CancelOsOperation()
    {
        if (_osOperationCts is { } cts)
        {
            OperationProgressText = "Отмена операции…";
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { /* operation already finished */ }
        }
    }

    private void ReportCopyProgress(AndroidCopyProgress sample, string prefix)
    {
        int percent = (int)Math.Round(sample.Fraction * 100);
        long now = Stopwatch.GetTimestamp();
        if (percent == Volatile.Read(ref _lastProgressPercent) &&
            now - Volatile.Read(ref _lastProgressPostTimestamp) < Stopwatch.Frequency / 5)
            return;
        Interlocked.Exchange(ref _lastProgressPercent, percent);
        Interlocked.Exchange(ref _lastProgressPostTimestamp, now);
        string text = sample.TotalBytes > 0
            ? $"{prefix}: {sample.FileName} — {FormatMegabytes(sample.BytesCopied)} / " +
              $"{FormatMegabytes(sample.TotalBytes)} ({percent}%)"
            : $"{prefix}: {sample.FileName} — {FormatMegabytes(sample.BytesCopied)}";
        _dispatcher.Post(() =>
        {
            if (IsOperationInProgress) OperationProgressText = text;
        });
    }

    private static long? TryGetLength(FileResult file)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(file.FullPath) && File.Exists(file.FullPath)
                ? new FileInfo(file.FullPath).Length
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string FormatMegabytes(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " МБ";

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cache cleanup is best effort.
        }
    }

    private void ToggleTheme()
    {
        _theme.Cycle();
        OnPropertyChanged(nameof(ThemeLabel));
    }

    private void RaiseStatusColor() => OnPropertyChanged(nameof(StatusColor));

    private void RaiseDebugCommands()
    {
        PauseCommand.RaiseCanExecuteChanged();
        StepCommand.RaiseCanExecuteChanged();
        ResumeCommand.RaiseCanExecuteChanged();
    }

    private void RaiseRunState()
    {
        OnPropertyChanged(nameof(CanRun));
        RunCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        RaiseDebugCommands();
    }
}
