using System.Globalization;
using Besm6.Session.Hosting;
using Besm6.Session.Protocol;
using SharpConsoleUI.Builders;
using SharpConsoleUI.Controls;

namespace Besm6.Tui;

public sealed partial class TuiScreen
{
    private MarkupControl _printerMarkup = null!;
    private MarkupControl _esPrinterMarkup = null!;
    private MarkupControl _terminalMarkup = null!;
    private MarkupControl _storageMarkup = null!;
    private MarkupControl _mediaSummaryMarkup = null!;
    private MarkupControl _punchMarkup = null!;
    private MarkupControl _paperTapeMarkup = null!;
    private MarkupControl _cardReaderMarkup = null!;
    private MarkupControl _plotterMarkup = null!;
    private PromptControl _terminalInputPrompt = null!;
    private PromptControl _terminalTargetPrompt = null!;
    private PromptControl _mediaIdPrompt = null!;
    private PromptControl _mediaKindPrompt = null!;
    private PromptControl _mediaUnitPrompt = null!;
    private PromptControl _mediaVolumePrompt = null!;
    private PromptControl _mediaOffsetPrompt = null!;
    private PromptControl _mediaCountPrompt = null!;
    private PromptControl _mediaAddressPrompt = null!;
    private PromptControl _mediaFilePathPrompt = null!;
    private CheckboxControl _mediaReadOnlyCheckbox = null!;
    private CheckboxControl _mediaReplaceCheckbox = null!;
    private DropdownControl _punchFormatDropdown = null!;
    private string _punchFormat = "braille";
    private string _lastMediaSignature = "";

    private void BuildMachineControls()
    {
        _registersMarkup = Markup("[dim](снимок ещё не получен)[/]");
        _memoryMarkup = Markup("[dim](память не запрошена)[/]");
        _panelMarkup = Markup("[dim](подробное состояние ещё не получено)[/]");
        _statisticsMarkup = Markup("[dim](статистика не собрана)[/]");
        _memoryAddressPrompt = new PromptBuilder().WithPrompt("Адрес памяти: ").WithPlaceholder("пусто = K")
            .WithMaxLength(16).WithInputWidth(10).Build();
        _memoryCountPrompt = new PromptBuilder().WithPrompt("Слов: ").WithInput("32").WithMaxLength(4).WithInputWidth(4).Build();
    }

    private IWindowControl MachineRegistersPage() => Page(
        Hint("[bold cyan]Регистры[/]", "[dim]K, A, Y, R, C, M0..M15 и команда по K. Система счисления — ниже.[/]"),
        ControlsRow(_numberBaseDropdown, Button("Обновить (F5)", RequestSnapshot)),
        _registersMarkup);

    private IWindowControl MemoryPage() => Page(
        Hint("[bold cyan]Память[/]", "[dim]Адрес и число слов (1–128), затем «Показать». Пустой адрес — окно вокруг K.[/]"),
        ControlsRow(_memoryAddressPrompt, _memoryCountPrompt, Button("Показать", RequestSnapshot)),
        _memoryMarkup);

    private IWindowControl PanelPage() => Page(
        Hint("[bold cyan]Лампы регистров[/]", "[dim]● 1 · ○ 0. БРЧ, БРС, БРЗ/БАЗ, БАС, БАК, РП, РЗ и специальные регистры.[/]"),
        ControlsRow(Button("Обновить (F5)", RequestSnapshot)),
        _panelMarkup);

    private IWindowControl PrintersPage() => Page(
        Section("АЦПУ-128 · print"),
        _printerMarkup,
        Markup(""),
        Section("ЕС-7032 / ЕС-7033 · esprint"),
        _esPrinterMarkup);

    private IWindowControl TerminalPage() => Page(
        Section("Вывод terminal / console / serial"),
        _terminalMarkup,
        Markup(""),
        Section("Ввод"),
        ControlsRow(_terminalTargetPrompt, _terminalInputPrompt, Button("Отправить", SendTerminalInput)));

    private IWindowControl StoragePage() => Page(
        Section("Образы"),
        _mediaSummaryMarkup,
        ControlsRow(_mediaFilePathPrompt, Button("Загрузить образ", UploadMedia)),
        Section("Монтирование"),
        ControlsRow(_mediaIdPrompt, _mediaKindPrompt),
        ControlsRow(_mediaUnitPrompt, _mediaVolumePrompt),
        ControlsRow(_mediaReadOnlyCheckbox, _mediaReplaceCheckbox),
        ActionsRow(("Смонтировать", MountMedia), ("Размонтировать", UnmountMedia)),
        Section("Чтение и копирование в память"),
        ControlsRow(_mediaOffsetPrompt, _mediaCountPrompt, _mediaAddressPrompt),
        ActionsRow(("Читать", ReadMedia), ("В память", MediaToMemory)),
        _storageMarkup);

    private IWindowControl PunchPage() => Page(
        Hint("[bold cyan]Перфокарты[/]", "[dim]Выберите формат отображения: braille, ascii или grid 80×12.[/]"),
        ControlsRow(_punchFormatDropdown),
        _punchMarkup);

    private IWindowControl PaperTapePage() => Page(
        Hint("[bold cyan]Перфолента[/]", "[dim]Считыватели FS1500 и перфоратор PL80.[/]"),
        _paperTapeMarkup);

    private IWindowControl CardReaderPage() => Page(
        Hint("[bold cyan]Считыватель перфокарт (VU)[/]", "[dim]Состояние, число карт, колонка и регистр данных.[/]"),
        _cardReaderMarkup);

    private IWindowControl PlotterPage() => Page(
        Hint("[bold cyan]Плоттер[/]", "[dim]Каналы watanabe / calcomp / tektronix и слова CLC.[/]"),
        _plotterMarkup);

    private static IWindowControl ActionsRow(params (string Text, Action Action)[] buttons) =>
        ControlsRow(buttons.Select(item => (IWindowControl)Button(item.Text, item.Action)).ToArray());

    private void BuildDeviceControls()
    {
        _printerMarkup = Markup("[dim](вывод принтера отсутствует)[/]");
        _esPrinterMarkup = Markup("[dim](вывод ЕС-принтера отсутствует)[/]");
        _terminalMarkup = Markup("[dim](вывод терминала отсутствует)[/]");
        _storageMarkup = Markup("[dim](данные хранилища ещё не получены)[/]");
        _mediaSummaryMarkup = Markup("[dim](медиа: ...)[/]");
        _punchMarkup = Markup("[dim](перфокарт пока нет)[/]");
        _paperTapeMarkup = Markup("[dim](перфолента: данных нет)[/]");
        _cardReaderMarkup = Markup("[dim](считыватель карт не активен)[/]");
        _plotterMarkup = Markup("[dim](данных плоттера нет)[/]");
        _terminalInputPrompt = new PromptBuilder().WithPrompt("Строка ввода: ").WithMaxLength(4096).WithInputWidth(40)
            .UnfocusOnEnter(false)
            .OnEntered(new EventHandler<string>((_, _) => SendTerminalInput())).Build();
        _terminalTargetPrompt = new PromptBuilder().WithPrompt("Цель ввода: ").WithInput("terminal").WithMaxLength(64).WithInputWidth(12)
            .WithPlaceholder("terminal / console:0 / serial:1 / teletype").Build();
        _mediaIdPrompt = new PromptBuilder().WithPrompt("ID образа: ").WithInput("builtin:monsys.9").WithMaxLength(128).WithInputWidth(22).Build();
        _mediaKindPrompt = new PromptBuilder().WithPrompt("Тип: ").WithInput("Disk").WithMaxLength(8).WithInputWidth(6).Build();
        _mediaUnitPrompt = new PromptBuilder().WithPrompt("Устройство: ").WithInput("30").WithMaxLength(8).WithInputWidth(5).Build();
        _mediaVolumePrompt = new PromptBuilder().WithPrompt("Том HEX: ").WithInput("0").WithMaxLength(12).WithInputWidth(12).Build();
        _mediaOffsetPrompt = new PromptBuilder().WithPrompt("Смещение: ").WithInput("0").WithMaxLength(16).WithInputWidth(8).Build();
        _mediaCountPrompt = new PromptBuilder().WithPrompt("Слов: ").WithInput("32").WithMaxLength(4).WithInputWidth(4).Build();
        _mediaAddressPrompt = new PromptBuilder().WithPrompt("В память: ").WithInput("1000").WithMaxLength(16).WithInputWidth(8).Build();
        _mediaFilePathPrompt = new PromptBuilder().WithPrompt("Файл образа: ").WithMaxLength(512).WithInputWidth(32).Build();
        _mediaReadOnlyCheckbox = new CheckboxBuilder().WithLabel("Только чтение").Checked(true).Build();
        _mediaReplaceCheckbox = new CheckboxBuilder().WithLabel("Заменить").Checked(false).Build();
        _punchFormatDropdown = new DropdownBuilder().WithPrompt("Формат: ").AddItems("braille", "ascii", "grid")
            .SelectedIndex(0)
            .OnSelectionChanged(new EventHandler<int>((_, index) => _punchFormat = index switch { 1 => "ascii", 2 => "grid", _ => "braille" }))
            .Build();
    }

    private void UpdateMediaSummary(TuiSnapshot snapshot)
    {
        var entries = _client.MediaEntries;
        string signature = string.Join("|", entries.Select(entry => entry.Id)) + "|" +
                           string.Join("|", snapshot.Cards.Length) + "|" + snapshot.Storage?.Mounts.Length.ToString(CultureInfo.InvariantCulture);
        if (signature == _lastMediaSignature) return;
        _lastMediaSignature = signature;
        var lines = new List<string> { "[bold cyan]Доступные образы[/]" };
        foreach (MediaEntry entry in entries.Take(200))
            lines.Add($"  {TuiFormatting.Escape(entry.Id)}  {TuiFormatting.Escape(entry.Name)}  {entry.Words} слов  том {entry.Volume}");
        if (entries.Count > 200) lines.Add($"  ... ещё {entries.Count - 200}");
        if (entries.Count == 0) lines.Add("  [dim](нет загруженных образов)[/]");
        _mediaSummaryMarkup.SetContent(lines);
    }

    private void SendTerminalInput()
    {
        string text = _terminalInputPrompt.Input.TrimEnd('\r', '\n');
        string target = _terminalTargetPrompt.Input.Trim();
        Act(async () =>
        {
            await _client.InputAsync(text, target.Length == 0 ? "terminal" : target);
            await _windowSystem.InvokeAsync(() => SetPromptText(_terminalInputPrompt, ""));
        });
    }

    private void UploadMedia()
    {
        string path = _mediaFilePathPrompt.Input.Trim();
        Act(async () =>
        {
            MediaEntry entry = await _client.UploadMediaAsync(path);
            await _windowSystem.InvokeAsync(() => SetPromptText(_mediaIdPrompt, entry.Id));
        });
    }

    private (string MediaId, string Kind, int Unit, string Volume) ReadMediaFields()
    {
        string mediaId = _mediaIdPrompt.Input.Trim();
        if (mediaId.Length == 0) throw new ArgumentException("Укажите ID образа.");
        string kind = _mediaKindPrompt.Input.Trim();
        if (kind is not ("Disk" or "Tape" or "Drum")) throw new ArgumentException("Тип: Disk, Tape или Drum.");
        if (!TryParseNumber(_mediaUnitPrompt.Input, _numberBase, 0, 255, out int unit))
            throw new ArgumentException("Unit должен быть числом в выбранной системе счисления.");
        if (_mediaVolumePrompt.Input.Trim() is not { Length: > 0 } volume ||
            !ulong.TryParse(volume, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong _))
            throw new ArgumentException("Идентификатор тома должен быть 48-битным HEX.");
        return (mediaId, kind, unit, _mediaVolumePrompt.Input.Trim());
    }

    private void MountMedia()
    {
        Act(async () =>
        {
            var fields = ReadMediaFields();
            await _client.MountAsync(fields.MediaId, fields.Kind, fields.Unit, fields.Volume,
                _mediaReadOnlyCheckbox.Checked, _mediaReplaceCheckbox.Checked);
        });
    }

    private void UnmountMedia()
    {
        Act(async () =>
        {
            string kind = _mediaKindPrompt.Input.Trim();
            if (kind is not ("Disk" or "Tape" or "Drum")) throw new ArgumentException("Тип: Disk, Tape или Drum.");
            if (!TryParseNumber(_mediaUnitPrompt.Input, _numberBase, 0, 255, out int unit))
                throw new ArgumentException("Устройство должно быть числом в выбранной системе счисления.");
            await _client.UnmountAsync(kind, unit);
        });
    }

    private void ReadMedia()
    {
        Act(async () =>
        {
            var fields = ReadMediaFields();
            int count = ParseCount();
            int offset = ParseAddress(_mediaOffsetPrompt, "Смещение");
            await _client.ReadMediaAsync(fields.MediaId, offset, count);
        });
    }

    private void MediaToMemory()
    {
        Act(async () =>
        {
            var fields = ReadMediaFields();
            int count = ParseCount();
            int offset = ParseAddress(_mediaOffsetPrompt, "Смещение");
            int address = ParseAddress(_mediaAddressPrompt, "Адрес памяти");
            await _client.MediaToMemoryAsync(fields.MediaId, offset, count, address);
        });
    }

    private int ParseCount()
    {
        if (!int.TryParse(_mediaCountPrompt.Input.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) ||
            count is < 1 or > 128)
            throw new ArgumentException("Количество слов: 1..128.");
        return count;
    }

    private int ParseAddress(PromptControl prompt, string name)
    {
        if (!TryParseNumber(prompt.Input, _numberBase, 0, 32767, out int value))
            throw new ArgumentException($"{name}: введите число 0..32767 в выбранной системе счисления.");
        return value;
    }
}
