using System.Diagnostics;
using System.Globalization;
using Besm6.Assembler.Disassembly;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;
using Besm6.Session.Protocol;
using SharpConsoleUI;
using SharpConsoleUI.Builders;
using SharpConsoleUI.Configuration;
using SharpConsoleUI.Controls;
using SharpConsoleUI.Drivers;
using SharpConsoleUI.Layout;
using SharpConsoleUI.Panel;

namespace Besm6.Tui;

/// <summary>
/// SharpConsoleUI frontend: a tabbed job/control console, live machine views and
/// device panels backed by the shared session engine.
/// </summary>
public sealed partial class TuiScreen
{
    private readonly TuiSessionClient _client;
    private readonly TuiSessionStore _store;
    private readonly MachineProfileCatalog _profiles;
    private readonly TuiLaunchScenarioCatalog _scenarios;
    private readonly ConsoleWindowSystem _windowSystem;
    private Window _window = null!;
    private TabControl _tabs = null!;
    private ListControl _sidebar = null!;
    private ScrollablePanelControl _sidebarPanel = null!;
    private MarkupControl _sidebarParametersMarkup = null!;
    private MarkupControl _sidebarRegistersMarkup = null!;
    private MarkupControl _headerMarkup = null!;
    private MarkupControl _footerMarkup = null!;
    private readonly StatusTextElement _topTicksElement = new("такты: —  ", "ticks");
    private readonly int[] _sidebarIndexByTab = new int[16];
    private bool _syncingNavigation;

    private const int TerminalSection = 7;
    private const int HelpSection = 15;

    private static readonly string[] SectionTitles =
    [
        "Запуск", "Примеры", "Редактор", "Регистры", "Память", "Лампы",
        "Принтеры", "Терминал", "Хранилище", "Перфокарты", "Перфолента", "Карты",
        "Плоттер", "Кодек команд", "Статистика", "Справка",
    ];

    private static Color SectionColor(int section) => section switch
    {
        <= 2 => Color.Green1,
        <= 5 => Color.Cyan1,
        <= 12 => Color.Orange1,
        <= 14 => Color.Magenta1,
        _ => Color.Grey62,
    };

    private DropdownControl _profileDropdown = null!;
    private DropdownControl _speedDropdown = null!;
    private DropdownControl _modeDropdown = null!;
    private DropdownControl _numberBaseDropdown = null!;
    private PromptControl _limitPrompt = null!;
    private PromptControl _wallPrompt = null!;
    private DropdownControl _fileExampleDropdown = null!;
    private DropdownControl _queueExampleDropdown = null!;
    private PromptControl _filePathPrompt = null!;
    private PromptControl _queuePathPrompt = null!;
    private PromptControl _sessionQueueFilesPrompt = null!;
    private PromptControl _sessionQueueExamplesPrompt = null!;
    private PromptControl _removePendingPrompt = null!;
    private MarkupControl _planMarkup = null!;
    private MarkupControl _sessionQueueMarkup = null!;
    private PromptControl _memoryAddressPrompt = null!;
    private PromptControl _memoryCountPrompt = null!;
    private CheckboxControl _guestClockCheckbox = null!;
    private CheckboxControl _jitCheckbox = null!;
    private CheckboxControl _statisticsCheckbox = null!;
    private CheckboxControl _decodeMemoryCheckbox = null!;
    private CheckboxControl _autoRefreshCheckbox = null!;
    private CheckboxControl _autoStepCheckbox = null!;
    private CheckboxControl _keepOsCheckbox = null!;
    private PromptControl _stepDelayPrompt = null!;
    private MarkupControl _jobMarkup = null!;
    private MarkupControl _peripheralMarkup = null!;
    private MarkupControl _queueMarkup = null!;
    private MarkupControl _liveStatusMarkup = null!;
    private MarkupControl _liveJobsMarkup = null!;
    private string _lastLiveStatus = "";
    private string _lastLiveJobs = "";
    private MarkupControl _registersMarkup = null!;
    private MarkupControl _memoryMarkup = null!;
    private MarkupControl _panelMarkup = null!;
    private MarkupControl _statisticsMarkup = null!;

    private long _lastVersion = -1;
    private long _lastSidebarParamsVersion = -1;
    private int _numberBase = 8;
    private int _lastSidebarBase = -1;
    private string? _lastInputPrompt;
    private string _lastPlanKey = "";
    private long _lastSnapshotTimestamp;
    private long _lastAutoStepTimestamp;
    private int _stepInFlight;
    private string _activeMode = "full";
    private bool _profileEventsReady;

    public TuiScreen(TuiSessionClient client, TuiSessionStore store, MachineProfileCatalog profiles,
        IConsoleDriver? driver = null)
    {
        _client = client;
        _store = store;
        _profiles = profiles;
        _scenarios = new TuiLaunchScenarioCatalog(profiles);
        var options = ConsoleWindowSystemOptions.Default with
        {
            ShowTopPanel = true,
            ShowBottomPanel = false,
            TopPanelConfig = panel => panel
                .Left(new StatusTextElement("BESM-6 TUI", "title"))
                .Right(new object[]
                {
                    _topTicksElement,
                    new ClockElement("clock") { Format = "HH:mm:ss" },
                }),
        };
        _windowSystem = new ConsoleWindowSystem(driver ?? new NetConsoleDriver(RenderMode.Buffer), options);
    }

    public int Run()
    {
        BuildWindow();
        _windowSystem.AddWindow(_window);
        _windowSystem.Run();
        return 0;
    }

    /// <summary>Starts the dashboard on a background loop (used by headless smoke checks).</summary>
    public BackgroundSession StartBackground()
    {
        BuildWindow();
        _windowSystem.AddWindow(_window);
        return _windowSystem.RunInBackground();
    }

    private void BuildWindow()
    {
        BuildJobControls();
        BuildMachineControls();
        BuildDeviceControls();
        BuildToolControls();
        _tabs = new TabControlBuilder()
            .AddTab(SectionTitles[0], JobPage())
            .AddTab(SectionTitles[1], ExamplesPage())
            .AddTab(SectionTitles[2], EditorPage())
            .AddTab(SectionTitles[3], MachineRegistersPage())
            .AddTab(SectionTitles[4], MemoryPage())
            .AddTab(SectionTitles[5], PanelPage())
            .AddTab(SectionTitles[6], PrintersPage())
            .AddTab(SectionTitles[7], TerminalPage())
            .AddTab(SectionTitles[8], StoragePage())
            .AddTab(SectionTitles[9], PunchPage())
            .AddTab(SectionTitles[10], PaperTapePage())
            .AddTab(SectionTitles[11], CardReaderPage())
            .AddTab(SectionTitles[12], PlotterPage())
            .AddTab(SectionTitles[13], InstructionPage())
            .AddTab(SectionTitles[14], StatisticsPage())
            .AddTab(SectionTitles[15], HelpPage())
            .WithName("tabs")
            .Fill()
            .Build();
        _tabs.ShowTabHeader = false;
        var sidebarBuilder = new ListBuilder()
            .WithTitle("Разделы")
            .MaxVisibleItems(16)
            .AutoAdjustWidth(false);
        for (int section = 0; section < SectionTitles.Length; section++)
        {
            _sidebarIndexByTab[section] = section;
            sidebarBuilder.AddItem(new ListItem(SectionTitles[section], "●", SectionColor(section)) { Tag = section });
        }
        _sidebar = sidebarBuilder
            .OnSelectionChanged(new EventHandler<int>((_, index) =>
            {
                if (_syncingNavigation || index < 0 || index >= _sidebar.Items.Count) return;
                if (_sidebar.Items[index].Tag is int section) _tabs.ActiveTabIndex = section;
            }))
            .Build();
        _syncingNavigation = true;
        try
        {
            _tabs.ActiveTabIndex = 0;
            _sidebar.SelectedIndex = _sidebarIndexByTab[0];
        }
        finally { _syncingNavigation = false; }
        _headerMarkup = Markup("", "");
        var headerControls = ControlsRow(
            _profileDropdown,
            Button("▶ Запуск", RunJob),
            Button("⏸ Пауза", () => Act(_client.PauseAsync)),
            Button("▶ Продолжить", () => Act(_client.ResumeAsync)),
            Button("Шаг", () => Act(_client.StepAsync)),
            Button("■ Стоп", () => Act(_client.StopAsync)),
            Button("Сброс", () => Act(_client.ResetAsync)));
        var header = new GridBuilder()
            .Columns(GridLength.Star(1))
            .Rows(GridLength.Auto(), GridLength.Auto())
            .Place(_headerMarkup, 0, 0, 1, 1)
            .Place(headerControls, 1, 0, 1, 1)
            .Build();
        header.Dock = Dock.Top;
        header.Height = 3;
        _sidebarPanel = new ScrollablePanelBuilder()
            .WithVerticalScroll()
            .ScrollbarRight()
            .OverlayScrollbar(true)
            .AddControl(_sidebar)
            .AddControl(_sidebarParametersMarkup)
            .AddControl(_sidebarRegistersMarkup)
            .Build();
        _footerMarkup = Markup("[dim]Ctrl+Tab — разделы · F1 — справка · F5 — обновить снимок · Ctrl+Q — выход · Tab — поля[/]");
        var main = new HorizontalGridBuilder()
            .WithVerticalAlignment(VerticalAlignment.Fill)
            .Column(column => column.Width(36).Add(_sidebarPanel))
            .Column(column => column.Flex(1).Add(_tabs))
            .Build();
        main.VerticalAlignment = VerticalAlignment.Fill;
        _sidebarPanel.VerticalAlignment = VerticalAlignment.Fill;
        _tabs.VerticalAlignment = VerticalAlignment.Fill;
        _footerMarkup.Dock = Dock.Bottom;
        _footerMarkup.Height = 1;
        _window = new WindowBuilder(_windowSystem)
            .WithTitle("BESM-6 TUI — SharpConsoleUI")
            .Frameless()
            .Maximized()
            .Closable(false)
            .WithAsyncWindowThread(RefreshLoopAsync)
            .AddControl(header)
            .AddControl(_footerMarkup)
            .AddControl(main)
            .Build();
        _window.PreviewKeyPressed += (_, e) =>
        {
            if (e.KeyInfo.Key == ConsoleKey.Q && (e.KeyInfo.Modifiers & ConsoleModifiers.Control) != 0)
            {
                e.Handled = true;
                _windowSystem.Shutdown(0);
            }
            else if (e.KeyInfo.Key == ConsoleKey.F1)
            {
                e.Handled = true;
                SelectSection(HelpSection);
            }
            else if (e.KeyInfo.Key == ConsoleKey.F5)
            {
                e.Handled = true;
                RequestSnapshot();
            }
            else if (e.KeyInfo.Key == ConsoleKey.Tab && (e.KeyInfo.Modifiers & ConsoleModifiers.Control) != 0)
            {
                e.Handled = true;
                int next = (e.KeyInfo.Modifiers & ConsoleModifiers.Shift) != 0
                    ? (_tabs.ActiveTabIndex - 1 + _tabs.TabCount) % _tabs.TabCount
                    : (_tabs.ActiveTabIndex + 1) % _tabs.TabCount;
                SelectSection(next);
            }
        };
    }

    private void SelectSection(int index)
    {
        if (index < 0 || index >= _tabs.TabCount || index >= _sidebarIndexByTab.Length) return;
        _syncingNavigation = true;
        try
        {
            _tabs.ActiveTabIndex = index;
            _sidebar.SelectedIndex = _sidebarIndexByTab[index];
        }
        finally { _syncingNavigation = false; }
    }

    private static IWindowControl Page(params IWindowControl[] controls)
    {
        var builder = new ScrollablePanelBuilder()
            .WithVerticalScroll()
            .ScrollbarRight()
            .OverlayScrollbar(true);
        foreach (IWindowControl control in controls) builder.AddControl(control);
        return builder.Build();
    }

    private static MarkupControl Markup(params string[] lines) => new([.. lines]);

    /// <summary>Wrapping hint/description block: wraps instead of clipping on narrow terminals.</summary>
    private static MarkupControl Hint(params string[] lines) => new([.. lines]) { Wrap = true };

    private async Task RefreshLoopAsync(Window window, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                RefreshUi();
            }
            catch (Exception ex)
            {
                _store.MarkError(ex.Message);
            }
            try { await Task.Delay(100, cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void RefreshUi()
    {
        TuiSnapshot snapshot = _store.Capture();
        UpdateTopTicks(snapshot);
        UpdateLivePanel(snapshot);
        if (snapshot.Version != _lastVersion)
        {
            _headerMarkup.SetContent(BuildHeaderLines(snapshot));
            _jobMarkup.SetContent([TuiFormatting.FormatJobHeader(snapshot)]);
            _peripheralMarkup.SetContent([TuiFormatting.Escape(TuiFormatting.FormatPeripheralSummary(snapshot))]);
            _queueMarkup.SetContent(snapshot.Queue.Length == 0
                ? ["[dim](очередь пуста)[/]"]
                : [.. snapshot.Queue.Select((name, index) => $"{index + 1}. {TuiFormatting.Escape(name)}")]);
            _sessionQueueMarkup.SetContent(TuiFormatting.FormatSessionQueue(snapshot));
            _registersMarkup.SetContent(TuiFormatting.FormatRegisters(snapshot, _numberBase));
            _memoryMarkup.SetContent(TuiFormatting.FormatMemory(snapshot, _numberBase));
            _panelMarkup.SetContent(TuiFormatting.FormatMachineState(snapshot, _numberBase));
            _printerMarkup.SetContent(TuiFormatting.FormatOutput(snapshot, "print"));
            _esPrinterMarkup.SetContent(TuiFormatting.FormatOutput(snapshot, "esprint"));
            _terminalMarkup.SetContent(TuiFormatting.FormatOutput(snapshot, "terminal", "console", "serial"));
            _storageMarkup.SetContent(TuiFormatting.FormatStorage(snapshot, _numberBase));
            _punchMarkup.SetContent(TuiFormatting.FormatPunchCards(snapshot, _punchFormat));
            _paperTapeMarkup.SetContent(TuiFormatting.FormatPaperTape(snapshot));
            _cardReaderMarkup.SetContent(TuiFormatting.FormatCardReaders(snapshot));
            _plotterMarkup.SetContent(TuiFormatting.FormatPlotter(snapshot));
            _statisticsMarkup.SetContent(TuiFormatting.FormatStatistics(snapshot));
            UpdateMediaSummary(snapshot);
            _lastVersion = snapshot.Version;
        }
        if (snapshot.Version != _lastSidebarParamsVersion || _numberBase != _lastSidebarBase)
        {
            _sidebarParametersMarkup.SetContent(TuiFormatting.FormatSidebarParameters(snapshot));
            _sidebarRegistersMarkup.SetContent(TuiFormatting.FormatSidebarRegisters(snapshot, _numberBase));
            _lastSidebarBase = _numberBase;
            _lastSidebarParamsVersion = snapshot.Version;
        }
        UpdatePlanPreview(snapshot);
        UpdateExamplePreview();
        if (snapshot.State == "WaitingInput" && snapshot.InputPrompt != null && snapshot.InputPrompt != _lastInputPrompt)
        {
            _lastInputPrompt = snapshot.InputPrompt;
            SelectSection(TerminalSection);
            SetPromptText(_terminalInputPrompt, "");
            if (string.IsNullOrWhiteSpace(_terminalTargetPrompt.Input)) SetPromptText(_terminalTargetPrompt, "terminal");
        }
        if (snapshot.State != "WaitingInput") _lastInputPrompt = null;
        AutoRefreshTick(snapshot);
        AutoStepTick(snapshot);
    }

    private static List<string> BuildHeaderLines(TuiSnapshot snapshot)
    {
        string stateColor = snapshot.State is "Failed" or "Halted" ? "red"
            : snapshot.State == "Completed" ? "green"
            : snapshot.State == "Running" ? "cyan"
            : "yellow";
        string state = TuiFormatting.Escape(TuiFormatting.FormatState(snapshot.State));
        string file = snapshot.Uploaded
            ? "[bold]" + TuiFormatting.Escape(snapshot.JobName) + "[/]"
            : "[dim]задание не выбрано[/]";
        string profile = snapshot.PeripheralProfile is { } peripheral
            ? "  [dim]·[/]  профиль [cyan]" + TuiFormatting.Escape(peripheral.Profile) + "[/]"
            : "";
        string line1 = $"[{stateColor}]●[/] [bold {stateColor}]{state}[/]  [dim]·[/]  {file}{profile}";
        string line2;
        if (snapshot.Error.Length > 0)
            line2 = "[bold red]✖ " + TuiFormatting.Escape(snapshot.Error) + "[/]";
        else if (snapshot.InputPrompt is { } prompt)
            line2 = "[bold yellow]Ожидание ввода: " + TuiFormatting.Escape(prompt) + "[/]";
        else if (snapshot.Completion is { } result)
            line2 = $"[dim]K={Convert.ToString(result.K, 8)} · {result.Instructions} команд[/]" +
                    (result.Success
                        ? " [green]· STOP[/]"
                        : result.ErrorMessage is { Length: > 0 } error
                            ? " [red]· " + TuiFormatting.Escape(error) + "[/]"
                            : "");
        else if (snapshot.State == "Running")
            line2 = "[dim]Идёт выполнение…[/]";
        else if (snapshot.State == "Paused")
            line2 = "[dim]Пауза — «Шаг» или «▶ Продолжить».[/]";
        else if (snapshot.State == "Halted")
            line2 = "[dim]Остановлено — «Сброс» для нового запуска.[/]";
        else if (snapshot.Uploaded)
            line2 = "[dim]Задание загружено — нажмите «▶ Запуск».[/]";
        else
            line2 = "[dim]Выберите файл или пример ниже, затем нажмите «▶ Запуск».[/]";
        return [line1, line2];
    }

    private void UpdateLivePanel(TuiSnapshot snapshot)
    {
        MachineProfile profile = _profiles.Get(SelectedProfileId());
        string status = TuiFormatting.FormatLiveStatus(snapshot, profile, _client.LiveOsProfileId);
        if (status != _lastLiveStatus)
        {
            _lastLiveStatus = status;
            _liveStatusMarkup.SetContent([status]);
        }
        List<string> jobs = TuiFormatting.FormatLiveJobs(snapshot);
        string key = string.Join("\n", jobs);
        if (key != _lastLiveJobs)
        {
            _lastLiveJobs = key;
            _liveJobsMarkup.SetContent(jobs);
        }
    }

    private bool EnsureLiveOs(MachineProfile profile)
    {
        if (TuiLaunchPlanning.ResolveScenario(_profiles, profile.Id) is not (LaunchScenario.OsDubna or LaunchScenario.OsDispak))
        {
            _store.MarkError("Выбранный профиль не поддерживает гостевую ОС: выберите OS Dubna или OS Диспак.");
            return false;
        }
        if (!string.Equals(_client.LiveOsProfileId, profile.Id, StringComparison.OrdinalIgnoreCase))
        {
            _store.MarkError("ОС ещё не запущена или не удерживается: включите «Оставлять ОС загруженной» и нажмите «▶ Запуск».");
            return false;
        }
        return true;
    }

    private void SubmitSelectedExampleLive()
    {
        string id = SelectedValue(_fileExampleDropdown, "");
        if (!id.EndsWith(".dub", StringComparison.OrdinalIgnoreCase))
        {
            _store.MarkError("Для работающей ОС выберите .dub-пример в списке.");
            return;
        }
        MachineProfile profile = _profiles.Get(SelectedProfileId());
        if (!EnsureLiveOs(profile)) return;
        Act(() => _client.SubmitLiveJobAsync(id));
    }

    private void SubmitPathLive()
    {
        MachineProfile profile = _profiles.Get(SelectedProfileId());
        if (!EnsureLiveOs(profile)) return;
        string path = _filePathPrompt.Input.Trim();
        Act(() => _client.SubmitLiveJobFileAsync(path));
    }

    private void UpdateTopTicks(TuiSnapshot snapshot)
    {
        string text = TuiFormatting.FormatTicks(snapshot) + "  ";
        if (text == _topTicksElement.Text) return;
        _topTicksElement.Text = text;
        _windowSystem.TopPanel?.MarkDirty();
    }

    private void AutoRefreshTick(TuiSnapshot snapshot)
    {
        if (snapshot.State != "Running" || !_autoRefreshCheckbox.Checked) return;
        long now = Stopwatch.GetTimestamp();
        if (now - _lastSnapshotTimestamp < Stopwatch.Frequency) return;
        _lastSnapshotTimestamp = now;
        RequestSnapshot();
    }

    private void AutoStepTick(TuiSnapshot snapshot)
    {
        if (!_autoStepCheckbox.Checked || _activeMode != "debug" || snapshot.State != "Paused") return;
        if (Interlocked.CompareExchange(ref _stepInFlight, 1, 0) != 0) return;
        if (!double.TryParse(_stepDelayPrompt.Input, NumberStyles.Float, CultureInfo.InvariantCulture, out double delay) ||
            delay is < 0.01 or > 60)
        {
            _store.MarkError("Шаг задержки: от 0.01 до 60 секунд.");
            Interlocked.Exchange(ref _stepInFlight, 0);
            return;
        }
        long now = Stopwatch.GetTimestamp();
        if (now - _lastAutoStepTimestamp < delay * Stopwatch.Frequency)
        {
            Interlocked.Exchange(ref _stepInFlight, 0);
            return;
        }
        _lastAutoStepTimestamp = now;
        _ = Task.Run(async () =>
        {
            try { await _client.StepAsync(); }
            catch (Exception ex) { _store.MarkError(ex.Message); }
            finally { Interlocked.Exchange(ref _stepInFlight, 0); }
        });
    }

    private void RequestSnapshot()
    {
        bool decode = _decodeMemoryCheckbox.Checked;
        int address = -1;
        string addressText = _memoryAddressPrompt.Input.Trim();
        if (addressText.Length > 0)
        {
            if (!TryParseNumber(addressText, _numberBase, 0, 32767, out int parsed))
            {
                _store.MarkError($"Адрес памяти должен быть в диапазоне 0..32767 ({_numberBase})");
                return;
            }
            address = parsed;
        }
        int count = 32;
        if (_memoryCountPrompt.Input.Trim() is { Length: > 0 } countText &&
            (!int.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out count) || count is < 1 or > 128))
        {
            _store.MarkError("Количество слов памяти: 1..128.");
            return;
        }
        _ = ActAsync(() => _client.RequestSnapshotAsync(address, count, decode));
    }

    private void ApplyOptions(JobOptions? options)
    {
        if (options is null) return;
        if (options.Speed is { } speed) SelectByValue(_speedDropdown, speed);
        if (options.InstructionLimit is { } limit) SetPromptText(_limitPrompt, limit.ToString(CultureInfo.InvariantCulture));
        if (options.Mode is { } mode) SelectByValue(_modeDropdown, mode);
        if (options.GuestClock is { } guestClock) _guestClockCheckbox.Checked = guestClock;
        if (options.Jit is { } jit) _jitCheckbox.Checked = jit;
        if (options.Statistics is { } statistics) _statisticsCheckbox.Checked = statistics;
        if (options.AutoRefresh is { } autoRefresh) _autoRefreshCheckbox.Checked = autoRefresh;
        if (options.DecodeMemory is { } decode) _decodeMemoryCheckbox.Checked = decode;
    }

    private static void SelectByValue(DropdownControl dropdown, string value)
    {
        for (int index = 0; index < dropdown.Items.Count; index++)
        {
            if (string.Equals(dropdown.Items[index].Value ?? dropdown.Items[index].Text, value, StringComparison.OrdinalIgnoreCase))
            {
                dropdown.SelectedIndex = index;
                return;
            }
        }
    }

    private static void SetPromptText(PromptControl prompt, string text)
    {
        try { prompt.SetInput(text); }
        catch (ArgumentException) { }
    }

    private static bool TryParseNumber(string text, int radix, int min, int max, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            if (radix == 10)
            {
                if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return false;
            }
            else
            {
                ulong parsed = Convert.ToUInt64(text.Trim(), radix);
                if (parsed > int.MaxValue) return false;
                value = (int)parsed;
            }
            return value >= min && value <= max;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            return false;
        }
    }

    private string SelectedProfileId()
    {
        return _profileDropdown.SelectedItem?.Value ?? _profileDropdown.SelectedValue ?? _scenarios.DefaultProfileId;
    }

    private void Act(Func<Task> action)
    {
        _ = ActAsync(action);
    }

    private async Task ActAsync(Func<Task> action)
    {
        _store.ClearError();
        try { await Task.Run(action); }
        catch (Exception ex) { _store.MarkError(ex.Message); }
    }

    private void RunJob()
    {
        string profileId = SelectedProfileId();
        MachineProfile profile = _profiles.Get(profileId);
        string mode = SelectedValue(_modeDropdown, "full");
        string speed = SelectedValue(_speedDropdown, "max");
        if (!long.TryParse(_limitPrompt.Input.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long limit) ||
            limit is < 0 or > 1_000_000_000)
        {
            _store.MarkError("Лимит команд: 0..1,000,000,000 (0 = без лимита).");
            return;
        }
        if (!double.TryParse(_wallPrompt.Input.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double wall) ||
            wall is < 0 or > 3600)
        {
            _store.MarkError("Лимит времени: 0..3600 секунд.");
            return;
        }
        long wallMs = (long)Math.Round(wall * 1000);
        if (!_store.Uploaded)
        {
            _store.MarkError("Сначала загрузите .dub / .json, пример или текст.");
            return;
        }
        TuiLaunchPlanPreview preview = BuildPlanPreview(_store.Capture(), out _);
        if (preview.InputError is { Length: > 0 } inputError)
        {
            _store.MarkError("План запуска: " + inputError);
            return;
        }
        if (!preview.Succeeded)
        {
            LaunchIssue? error = preview.Resolution?.Errors.FirstOrDefault();
            _store.MarkError(error is null
                ? "План запуска не разрешён."
                : "План запуска: " + TuiLaunchPlanFormatting.DescribeIssue(error));
            return;
        }
        _activeMode = mode;
        bool guestClock = _guestClockCheckbox.Checked;
        bool statistics = _statisticsCheckbox.Checked;
        bool jit = _jitCheckbox.Checked;
        bool decode = _decodeMemoryCheckbox.Checked;
        bool keepOsReady = _keepOsCheckbox.Checked;
        Act(() => _client.StartAsync(profileId, mode, speed, limit, wallMs, guestClock, statistics, jit, decode,
            keepOsReady));
    }

    private TuiLaunchPlanPreview BuildPlanPreview(TuiSnapshot snapshot, out string key)
    {
        string profileId = SelectedProfileId();
        string speed = SelectedValue(_speedDropdown, "max");
        string mode = SelectedValue(_modeDropdown, "full");
        bool guestClock = _guestClockCheckbox.Checked;
        bool statistics = _statisticsCheckbox.Checked;
        bool jit = _jitCheckbox.Checked;
        bool decode = _decodeMemoryCheckbox.Checked;
        bool autoRefresh = _autoRefreshCheckbox.Checked;
        bool keepOsReady = _keepOsCheckbox.Checked;
        string limitText = _limitPrompt.Input.Trim();
        string wallText = _wallPrompt.Input.Trim();
        key = string.Join('|',
            profileId, speed, mode, limitText, wallText,
            guestClock, statistics, jit, decode, autoRefresh, keepOsReady,
            snapshot.JobName, snapshot.JobOptions?.Format,
            string.Join(';', snapshot.Queue),
            _client.StagedMachineVersion);
        if (!long.TryParse(limitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long limit) ||
            limit is < 0 or > 1_000_000_000)
            return TuiLaunchPlanPreview.Failed("Лимит команд: 0..1,000,000,000 (0 = без лимита).");
        if (!double.TryParse(wallText, NumberStyles.Float, CultureInfo.InvariantCulture, out double wall) ||
            wall is < 0 or > 3600)
            return TuiLaunchPlanPreview.Failed("Лимит времени: 0..3600 секунд.");
        long wallMs = (long)Math.Round(wall * 1000);

        LaunchScenario baseScenario = TuiLaunchPlanning.ResolveScenario(_profiles, profileId, snapshot.JobOptions);
        bool osScenario = baseScenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
        bool jsonJob = string.Equals(snapshot.JobOptions?.Format, "json", StringComparison.OrdinalIgnoreCase);
        MachineFileParameters? machineFile = null;
        if (osScenario || jsonJob)
        {
            machineFile = _client.DescribeStagedMachineFile(out string? machineError);
            if (machineError is { Length: > 0 })
                return TuiLaunchPlanPreview.Failed("Не удалось прочитать конфигурацию машины: " + machineError);
        }
        var input = new TuiLaunchPlanInput(
            profileId,
            snapshot.JobOptions,
            speed,
            mode,
            limit,
            wallMs,
            guestClock,
            statistics,
            jit,
            decode,
            autoRefresh,
            keepOsReady,
            osScenario ? snapshot.Queue : null,
            machineFile);
        try
        {
            return TuiLaunchPlanning.Preview(_profiles, input);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            return TuiLaunchPlanPreview.Failed(ex.Message);
        }
    }

    private void UpdatePlanPreview(TuiSnapshot snapshot)
    {
        try
        {
            TuiLaunchPlanPreview preview = BuildPlanPreview(snapshot, out string key);
            if (key == _lastPlanKey) return;
            _lastPlanKey = key;
            _planMarkup.SetContent(TuiLaunchPlanFormatting.FormatSummary(preview));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            _lastPlanKey = "";
            _planMarkup.SetContent(["[red]План запуска: " + TuiFormatting.Escape(ex.Message) + "[/]"]);
        }
    }

    private static string SelectedValue(DropdownControl dropdown, string fallback) =>
        dropdown.SelectedItem?.Value ?? dropdown.SelectedValue ?? fallback;

    private static MarkupControl Section(string title) => new([$"[bold cyan]▌ {title}[/]"]);

    private IWindowControl JobPage() => Page(
        Section("Источник задания"),
        ControlsRow(
            _fileExampleDropdown,
            Button("Загрузить", LoadSelectedExampleFile),
            Button("Пример профиля", LoadDefaultProfile)),
        ControlsRow(_filePathPrompt, Button("Загрузить путь", LoadFile)),
        Section("Работающая ОС (live-задания)"),
        _liveStatusMarkup,
        ControlsRow(
            Button("Отправить пример в ОС", SubmitSelectedExampleLive),
            Button("Отправить путь в ОС", SubmitPathLive)),
        _liveJobsMarkup,
        Section("Очередь сеанса (Дубна / Диспак)"),
        Hint("[dim]Единая очередь сеанса: несколько файлов или примеров через «;». До старта ОС задания готовятся к следующей загрузке; в загруженной и удерживаемой ОС принимаются координатором без перезагрузки. Приостановка очереди не останавливает CPU.[/]"),
        _sessionQueueMarkup,
        ControlsRow(_sessionQueueFilesPrompt, Button("Добавить файлы", AddSessionFiles)),
        ControlsRow(_sessionQueueExamplesPrompt, Button("Добавить примеры", AddSessionExamples)),
        ControlsRow(
            Button("⏸ Приостановить очередь", PauseQueue),
            Button("▶ Продолжить очередь", ResumeQueue),
            Button("Обновить снимок", RefreshSessionQueue)),
        ControlsRow(_removePendingPrompt, Button("Удалить ожидающее", RemovePendingJob)),
        Section("Очередь на следующую загрузку ОС"),
        Hint("[dim]Явная подготовка к следующей холодной загрузке; работающую ОС не меняет.[/]"),
        ControlsRow(_queueExampleDropdown, Button("В очередь", QueueSelectedExample)),
        ControlsRow(_queuePathPrompt, Button("По пути", QueueJob)),
        _queueMarkup,
        Section("Параметры запуска"),
        ControlsRow(_speedDropdown, _modeDropdown),
        ControlsRow(_limitPrompt, _wallPrompt),
        ControlsRow(_guestClockCheckbox, _jitCheckbox, _statisticsCheckbox),
        ControlsRow(_decodeMemoryCheckbox, _autoRefreshCheckbox, _keepOsCheckbox),
        ControlsRow(_autoStepCheckbox, _stepDelayPrompt),
        Section("Итог плана перед запуском"),
        _planMarkup,
        Section("Текущее задание"),
        _jobMarkup,
        _peripheralMarkup);

    private static IWindowControl ControlsRow(params IWindowControl[] controls)
    {
        var builder = new GridBuilder()
            .Columns(controls.Select(_ => GridLength.Auto()).ToArray())
            .Rows(GridLength.Auto())
            .ColumnGap(1);
        for (int index = 0; index < controls.Length; index++)
            builder.Place(controls[index], 0, index, 1, 1);
        return builder.Build();
    }

    private void BuildJobControls()
    {
        var profileBuilder = new DropdownBuilder().WithPrompt("Профиль: ").WithWidth(34);
        int defaultProfileIndex = 0;
        for (int index = 0; index < _scenarios.AllEntries.Count; index++)
        {
            TuiLaunchScenarioEntry entry = _scenarios.AllEntries[index];
            string label = entry.IsAdvanced ? "Расширенные: " + entry.Title : entry.Title;
            profileBuilder.AddItem(label, entry.ProfileId, null);
            if (string.Equals(entry.ProfileId, _scenarios.DefaultProfileId, StringComparison.OrdinalIgnoreCase))
                defaultProfileIndex = index;
        }
        _profileDropdown = profileBuilder.SelectedIndex(defaultProfileIndex).OnSelectionChanged(new EventHandler<int>((_, _) => OnProfileChanged())).Build();
        _speedDropdown = new DropdownBuilder().WithPrompt("Скорость: ").AddItems("max", "original", "virtual").SelectedIndex(0).Build();
        _modeDropdown = new DropdownBuilder().WithPrompt("Режим: ").AddItems("full", "debug").SelectedIndex(0).Build();
        _numberBaseDropdown = new DropdownBuilder().WithPrompt("Система: ").AddItem("OCT", "8", null)
            .AddItem("DEC", "10", null).AddItem("HEX", "16", null).SelectedIndex(0)
            .OnSelectionChanged(new EventHandler<int>((_, index) => _numberBase = index switch { 1 => 10, 2 => 16, _ => 8 }))
            .Build();
        _limitPrompt = new PromptBuilder().WithPrompt("Лимит команд: ").WithInput("20000000").WithMaxLength(12).WithInputWidth(12).Build();
        _wallPrompt = new PromptBuilder().WithPrompt("Лимит времени, с: ").WithInput("0").WithMaxLength(12).WithInputWidth(8).Build();
        IReadOnlyList<ExampleEntry> entries = _client.Examples.Entries;
        var fileExampleBuilder = new DropdownBuilder().WithPrompt("Пример: ").WithWidth(46);
        foreach (ExampleEntry entry in entries) fileExampleBuilder.AddItem(entry.Id, entry.Id, null);
        _fileExampleDropdown = fileExampleBuilder.SelectedIndex(PreferredExampleIndex(entries, "fortran.dub")).Build();
        ExampleEntry[] dubEntries = entries
            .Where(entry => entry.Id.EndsWith(".dub", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var queueExampleBuilder = new DropdownBuilder().WithPrompt("Пример ОС: ").WithWidth(46);
        foreach (ExampleEntry entry in dubEntries) queueExampleBuilder.AddItem(entry.Id, entry.Id, null);
        _queueExampleDropdown = queueExampleBuilder.SelectedIndex(PreferredExampleIndex(dubEntries, "fortran.dub")).Build();
        _filePathPrompt = new PromptBuilder().WithPrompt("Свой путь: ")
            .WithPlaceholder(".dub или .json").WithMaxLength(512).WithInputWidth(28).Build();
        _queuePathPrompt = new PromptBuilder().WithPrompt("Свой путь .dub: ")
            .WithPlaceholder("файл1.dub; файл2.dub").WithMaxLength(1024).WithInputWidth(32).Build();
        _sessionQueueFilesPrompt = new PromptBuilder().WithPrompt("Файлы .dub: ")
            .WithPlaceholder("a.dub; b.dub").WithMaxLength(1024).WithInputWidth(36).Build();
        _sessionQueueExamplesPrompt = new PromptBuilder().WithPrompt("Примеры: ")
            .WithPlaceholder("id1; id2").WithMaxLength(512).WithInputWidth(32).Build();
        _removePendingPrompt = new PromptBuilder().WithPrompt("ID задания: ")
            .WithPlaceholder("job-1").WithMaxLength(64).WithInputWidth(10).Build();
        _guestClockCheckbox = new CheckboxBuilder().WithLabel("Гостевые часы").Checked(false).Build();
        _jitCheckbox = new CheckboxBuilder().WithLabel("JIT").Checked(false).Build();
        _statisticsCheckbox = new CheckboxBuilder().WithLabel("Статистика").Checked(false).Build();
        _decodeMemoryCheckbox = new CheckboxBuilder().WithLabel("Декодировать память").Checked(true).Build();
        _autoRefreshCheckbox = new CheckboxBuilder().WithLabel("Автообновление (1 с)").Checked(false).Build();
        _autoStepCheckbox = new CheckboxBuilder().WithLabel("Автошаг (debug)").Checked(false).Build();
        _keepOsCheckbox = new CheckboxBuilder().WithLabel("Оставлять ОС загруженной").Checked(false).Build();
        _stepDelayPrompt = new PromptBuilder().WithPrompt("Задержка шага, с: ").WithInput("1").WithMaxLength(6).WithInputWidth(5).Build();
        _jobMarkup = Markup("[dim](задание не выбрано)[/]");
        _peripheralMarkup = Markup("[dim](периферия: профиль не получен)[/]");
        _queueMarkup = Markup("[dim](очередь пуста)[/]");
        _planMarkup = Hint("[dim](план запуска рассчитывается…)[/]");
        _sessionQueueMarkup = Markup("[dim](очередь сеанса ещё не создана)[/]");
        _liveStatusMarkup = Hint("[dim]Проверка готовности ОС…[/]");
        _liveJobsMarkup = Markup("");
        _sidebarParametersMarkup = Hint("[bold cyan]Параметры[/]", "[dim]ожидание сеанса[/]");
        _sidebarRegistersMarkup = Hint("[bold cyan]Регистры[/]", "[dim]нет снимка[/]");
        _profileEventsReady = true;
        ApplyProfileDefaults(_profiles.Get(SelectedProfileId()));
    }

    private static int PreferredExampleIndex(IReadOnlyList<ExampleEntry> entries, string preferredId)
    {
        for (int index = 0; index < entries.Count; index++)
            if (string.Equals(entries[index].Id, preferredId, StringComparison.OrdinalIgnoreCase)) return index;
        for (int index = 0; index < entries.Count; index++)
            if (string.Equals(entries[index].Name, preferredId, StringComparison.OrdinalIgnoreCase)) return index;
        return 0;
    }

    private void OnProfileChanged()
    {
        if (!_profileEventsReady) return;
        MachineProfile profile = _profiles.Get(SelectedProfileId());
        ApplyProfileDefaults(profile);
        // Selecting a profile only updates launch settings; loading an example is an explicit action.
    }

    private void ApplyProfileDefaults(MachineProfile profile)
    {
        SetPromptText(_limitPrompt, profile.InstructionLimit.ToString(CultureInfo.InvariantCulture));
        SetPromptText(_wallPrompt, (profile.WallClockLimitMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
        SelectByValue(_speedDropdown, profile.Speed);
        SelectByValue(_modeDropdown, profile.Mode);
        _guestClockCheckbox.Checked = profile.GuestClock;
        _jitCheckbox.Checked = profile.Jit;
        _statisticsCheckbox.Checked = profile.Statistics;
        _autoRefreshCheckbox.Checked = profile.AutoRefresh;
        _decodeMemoryCheckbox.Checked = profile.DecodeMemory;
        _keepOsCheckbox.Checked = profile.KeepOsReady ?? profile.LiveOs;
        if (profile.DefaultExample is { Length: > 0 } defaultExample)
            SelectByValue(_fileExampleDropdown, defaultExample);
    }

    private async Task ApplyOptionsOnUi(JobOptions? options)
    {
        if (options is null) return;
        await _windowSystem.InvokeAsync(() => ApplyOptions(options));
    }

    private void LoadFile()
    {
        string path = _filePathPrompt.Input.Trim();
        string profileId = SelectedProfileId();
        Act(async () => await ApplyOptionsOnUi(await _client.UploadFileAsync(path, profileId)));
    }

    private void LoadSelectedExampleFile()
    {
        string id = SelectedValue(_fileExampleDropdown, "");
        if (id.Length == 0)
        {
            _store.MarkError("Выберите пример в списке.");
            return;
        }
        string profileId = SelectedProfileId();
        Act(async () => await ApplyOptionsOnUi(await _client.LoadExampleAsync(id, profileId)));
    }

    private void QueueSelectedExample()
    {
        string id = SelectedValue(_queueExampleDropdown, "");
        if (id.Length == 0)
        {
            _store.MarkError("Выберите .dub-пример для очереди ОС.");
            return;
        }
        string profileId = SelectedProfileId();
        Act(() => _client.QueueExampleAsync(id, profileId));
    }

    private void LoadDefaultProfile()
    {
        MachineProfile profile = _profiles.Get(SelectedProfileId());
        if (profile.DefaultExample is null)
        {
            _store.MarkError("У выбранного профиля нет встроенного примера; загрузите файл.");
            return;
        }
        Act(async () => await ApplyOptionsOnUi(await _client.LoadExampleAsync(profile.DefaultExample, profile.Id)));
    }

    private void QueueJob()
    {
        IReadOnlyList<string> paths = TuiFormatting.ParsePathList(_queuePathPrompt.Input);
        if (paths.Count == 0)
        {
            _store.MarkError("Укажите путь к .dub-файлу (несколько путей — через «;»).");
            return;
        }
        string profileId = SelectedProfileId();
        Act(() => _client.QueueJobsAsync(paths, profileId));
    }

    private void AddSessionFiles()
    {
        IReadOnlyList<string> paths = TuiFormatting.ParsePathList(_sessionQueueFilesPrompt.Input);
        if (paths.Count == 0)
        {
            _store.MarkError("Укажите .dub-файлы через «;».");
            return;
        }
        string profileId = SelectedProfileId();
        Act(() => _client.AddJobsToSessionAsync(paths, profileId));
    }

    private void AddSessionExamples()
    {
        IReadOnlyList<string> ids = TuiFormatting.ParsePathList(_sessionQueueExamplesPrompt.Input);
        if (ids.Count == 0)
        {
            _store.MarkError("Укажите ID .dub-примеров через «;».");
            return;
        }
        string profileId = SelectedProfileId();
        Act(() => _client.AddExamplesToSessionAsync(ids, profileId));
    }

    private void PauseQueue() => Act(() => _client.PauseQueueAsync());

    private void ResumeQueue() => Act(() => _client.ResumeQueueAsync());

    private void RefreshSessionQueue() => Act(() => _client.RequestSessionSnapshotAsync());

    private void RemovePendingJob()
    {
        string jobId = _removePendingPrompt.Input.Trim();
        if (jobId.Length == 0)
        {
            _store.MarkError("Укажите ID ожидающего задания (например, job-1).");
            return;
        }
        Act(() => _client.RemovePendingJobAsync(jobId));
    }

    private void LoadEditorText()
    {
        string text = _editor.GetContent();
        string profileId = SelectedProfileId();
        Act(async () => await ApplyOptionsOnUi(await _client.UploadTextAsync(text, profileId)));
    }

    private void RunEditorText()
    {
        string text = _editor.GetContent();
        string profileId = SelectedProfileId();
        Act(async () =>
        {
            JobOptions? options = await _client.UploadTextAsync(text, profileId);
            await ApplyOptionsOnUi(options);
            await _windowSystem.InvokeAsync(RunJob);
        });
    }

    private void LoadMachineTemplate()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "machine-template.json");
            string text = File.Exists(path) ? File.ReadAllText(path) :
                throw new FileNotFoundException("machine-template.json не найден.");
            _editor.SetContent(text);
            UpdateEditorHighlighter(force: true);
            _store.ClearError();
        }
        catch (Exception ex) { _store.MarkError(ex.Message); }
    }

    private static ButtonControl Button(string text, Action action) =>
        new ButtonBuilder().WithText(text).OnClick(new EventHandler<ButtonControl>((_, _) => action())).Build();

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
    }
}
