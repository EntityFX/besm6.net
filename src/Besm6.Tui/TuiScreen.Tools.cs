using System.Globalization;
using Besm6.Assembler.Disassembly;
using Besm6.Session.Hosting;
using SharpConsoleUI.Builders;
using SharpConsoleUI.Controls;

namespace Besm6.Tui;

public sealed partial class TuiScreen
{
    private ListControl _exampleList = null!;
    private PromptControl _exampleFilterPrompt = null!;
    private MarkupControl _examplePreviewMarkup = null!;
    private MultilineEditControl _editor = null!;
    private DropdownControl _editorLanguageDropdown = null!;
    private string _editorLanguage = "dub";
    private string? _lastExampleSelection;
    private DropdownControl _instructionWidthDropdown = null!;
    private DropdownControl _instructionRadixDropdown = null!;
    private DropdownControl _instructionSyntaxDropdown = null!;
    private PromptControl _instructionValuePrompt = null!;
    private PromptControl _instructionOpcodePrompt = null!;
    private PromptControl _instructionRegisterPrompt = null!;
    private PromptControl _instructionAddressPrompt = null!;
    private PromptControl _instructionMnemonicPrompt = null!;
    private PromptControl _instructionHalfPrompt = null!;
    private MarkupControl _instructionOutputMarkup = null!;

    private void BuildToolControls()
    {
        var listBuilder = new ListBuilder()
            .WithTitle("Каталог")
            .MaxVisibleItems(10)
            .AutoAdjustWidth(true)
            .AddItems(_client.Examples.Entries.Select(entry => entry.Id).ToArray());
        _exampleList = listBuilder.Build();
        if (_exampleList.Items.Count > 0) _exampleList.SelectedIndex = 0;
        _exampleFilterPrompt = new PromptBuilder().WithPrompt("Фильтр: ").WithMaxLength(128).WithInputWidth(20).Build();
        _examplePreviewMarkup = Markup("[dim](выберите пример)[/]");
        _editorLanguageDropdown = new DropdownBuilder().WithPrompt("Язык: ")
            .AddItem("Авто", "auto", null)
            .AddItem("BESM-6", "dub", null)
            .AddItem("JSON", "json", null)
            .SelectedIndex(0)
            .OnSelectionChanged(new EventHandler<int>((_, _) => UpdateEditorHighlighter(force: true)))
            .Build();
        _editor = new MultilineEditControlBuilder()
            .WithContent("*assem\natx 1234\nstop\n*end file\n")
            .WithViewportHeight(18)
            .WithLineNumbers(true)
            .WithHighlightCurrentLine(true)
            .WithSyntaxHighlighter(new TuiSyntaxHighlighter("dub"))
            .OnContentChanged(new EventHandler<string>((_, _) => UpdateEditorHighlighter()))
            .WithName("editor")
            .Build();
        _instructionWidthDropdown = new DropdownBuilder().WithPrompt("Разрядность: ")
            .AddItem("24 бита — одна команда", "24", null)
            .AddItem("48 бит — две команды", "48", null)
            .SelectedIndex(0).Build();
        _instructionRadixDropdown = new DropdownBuilder().WithPrompt("Система: ")
            .AddItem("OCT", "8", null).AddItem("HEX", "16", null)
            .AddItem("DEC", "10", null).AddItem("BIN", "2", null)
            .SelectedIndex(0).Build();
        _instructionSyntaxDropdown = new DropdownBuilder().WithPrompt("Формат: ")
            .AddItem("Autocode", "autocode", null)
            .AddItem("BEMSH", "bemsh", null)
            .AddItem("Madlen", "madlen", null)
            .SelectedIndex(0).Build();
        _instructionValuePrompt = new PromptBuilder().WithPrompt("Значение: ").WithInput("00100000").WithMaxLength(64).WithInputWidth(14).Build();
        _instructionOpcodePrompt = new PromptBuilder().WithPrompt("Опкод: ").WithInput("0").WithMaxLength(8).WithInputWidth(5).Build();
        _instructionRegisterPrompt = new PromptBuilder().WithPrompt("Рег: ").WithInput("0").WithMaxLength(2).WithInputWidth(2).Build();
        _instructionAddressPrompt = new PromptBuilder().WithPrompt("Адрес OCT: ").WithInput("00000").WithMaxLength(8).WithInputWidth(6).Build();
        _instructionMnemonicPrompt = new PromptBuilder().WithPrompt("Мнемоника: ").WithMaxLength(256).WithInputWidth(22).Build();
        _instructionHalfPrompt = new PromptBuilder().WithPrompt("Половина 0/1: ").WithInput("0").WithMaxLength(1).WithInputWidth(2).Build();
        _instructionOutputMarkup = Markup("[dim](нажмите «Декодировать»)[/]");
        DecodeInstruction();
    }

    private IWindowControl ExamplesPage() => Page(
        Hint("[bold cyan]Примеры[/]", "[dim]Выберите программу: загрузить в машину, запустить или открыть в редакторе.[/]"),
        ControlsRow(_exampleFilterPrompt, Button("Найти", FilterExamples)),
        ControlsRow(
            Button("Загрузить в машину", LoadSelectedExample),
            Button("Запустить", RunSelectedExample),
            Button("В редактор", EditSelectedExample)),
        _exampleList,
        _examplePreviewMarkup);

    private IWindowControl EditorPage() => Page(
        Hint("[bold cyan]Редактор .dub / .json[/]", "[dim]Введите программу или конфигурацию машины (до 1 MB). Esc — выход из режима правки.[/]"),
        ControlsRow(
            Button("Загрузить текст", LoadEditorText),
            Button("Запустить текст", RunEditorText),
            Button("Шаблон JSON", LoadMachineTemplate)),
        ControlsRow(_editorLanguageDropdown),
        _editor);

    private IWindowControl InstructionPage() => Page(
        Hint("[bold cyan]Кодек команд[/]", "[dim]24/48-битные слова: декодирование, кодирование полей и мнемоник.[/]"),
        Section("Декодирование"),
        ControlsRow(_instructionWidthDropdown, _instructionRadixDropdown, _instructionSyntaxDropdown),
        ControlsRow(_instructionValuePrompt, _instructionHalfPrompt, Button("Декодировать", DecodeInstruction)),
        _instructionOutputMarkup,
        Section("Кодирование"),
        ControlsRow(_instructionOpcodePrompt, _instructionRegisterPrompt, _instructionAddressPrompt),
        ControlsRow(_instructionMnemonicPrompt, Button("Кодировать поля", EncodeFields), Button("Кодировать мнемонику", EncodeMnemonic)));

    private IWindowControl StatisticsPage() => Page(
        Hint("[bold cyan]Статистика[/]", "[dim]Включите галочку «Статистика» перед запуском.[/]"),
        _statisticsMarkup);

    private static IWindowControl HelpPage() => Page(
        new MarkupControl(new List<string>
        {
            "[bold cyan]BESM-6 TUI — справка[/]",
            "",
            "[bold]Быстрый старт[/]",
            "1. Сценарий (Программа Дубны, ОС Дубна, ОС Диспак, Самостоятельная машина) или «Расширенные конфигурации» и кнопки запуска находятся в шапке.",
            "2. В разделе «Запуск» выберите пример из списка или укажите свой путь.",
            "3. Проверьте «Итог плана перед запуском»: окружение, модель, память, устройства, темп, JIT, лимиты и поведение после очереди; недоступные опции показаны с причиной.",
            "4. При необходимости измените скорость, режим и лимиты, затем нажмите «▶ Запуск».",
            "5. Вывод смотрите в разделах «Принтеры», «Терминал», «Перфокарты», «Плоттер».",
            "",
            "[bold]Навигация[/]",
            "Слева — список разделов (стрелки/мышь). Ctrl+Tab / Ctrl+Shift+Tab переключает разделы.",
            "F1 — эта справка, F5 — запросить снимок, Ctrl+Q — выход. Tab — переход по полям.",
            "",
            "[bold]Запуск и отладка[/]",
            "Сценарии и расширенные профили строятся из profiles.json через общий каталог и LaunchPlanner.",
            "Отладка стартует на паузе: «Шаг» — одна команда, «▶ Продолжить» — дальше.",
            "«⏸ Пауза» останавливает выполнение; «Автошаг» повторяет шаг с задержкой.",
            "",
            "[bold]Очередь заданий обеих ОС[/]",
            "Очередь принадлежит сеансу и одинакова для Дубны и Диспака. Несколько .dub-файлов или примеров",
            "можно указать через «;» в «Очередь сеанса»: до старта ОС они готовятся к следующей загрузке,",
            "а в загруженной/удерживаемой ОС принимаются координатором во время загрузки, работы и после",
            "опустошения очереди без перезагрузки. Статусы, ревизия и подтверждения показаны в снимке очереди.",
            "«Приостановить очередь» запрещает подачу следующих заданий (текущее продолжает работу);",
            "«Продолжить очередь» возобновляет подачу; «Удалить ожидающее» удаляет только ещё не переданное",
            "задание по его ID. «Оставлять ОС загруженной» — явное удержание того же экземпляра после очереди.",
            "«Работающая ОС» сохраняет прямую отправку примера/пути в ОС; смена профиля не сбрасывает сеанс.",
            "",
            "[bold]Машина[/]",
            "«Регистры» — K/A/Y/R/C/M0..M15; «Память» — окно с дизассемблированием;",
            "«Лампы» — буферы БРЧ/БРС/БРЗ/БАЗ/БАС/БАК, РП, РЗ, специальные регистры.",
            "Счётчик модельных тактов и часы отображаются в верхней строке.",
            "",
            "[bold]Устройства[/]",
            "«Принтеры» — АЦПУ-128 (print) и ЕС-7032/7033 (esprint);",
            "«Терминал» — вывод terminal/console/serial и ввод строки;",
            "«Хранилище» — образы, монтирование, чтение и копирование в память;",
            "«Перфокарты», «Перфолента», «Карты», «Плоттер» — соответствующие потоки.",
            "",
            "[bold]Данные и инструменты[/]",
            "«Примеры» — каталог examples с подсветкой кода;",
            "«Редактор» — .dub/.json и шаблон JSON с подсветкой синтаксиса;",
            "«Кодек команд» — decode/encode 24/48 бит; «Статистика» — счётчики сессии.",
            "",
            "[dim]Сессии создаются в artifacts/tui-sessions и удаляются при выходе. Общий движок — Besm6.Session.[/]",
        }) { Wrap = true });

    private void FilterExamples()
    {
        string filter = _exampleFilterPrompt.Input.Trim();
        _exampleList.ClearItems();
        foreach (ExampleEntry entry in _client.Examples.Entries)
            if (filter.Length == 0 || entry.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                _exampleList.AddItem(entry.Id);
        if (_exampleList.Items.Count > 0) _exampleList.SelectedIndex = 0;
        _lastExampleSelection = null;
        UpdateExamplePreview();
    }

    private string? SelectedExampleId()
    {
        string? value = _exampleList.SelectedValue ?? _exampleList.SelectedItem?.Text;
        if (!string.IsNullOrWhiteSpace(value)) return value;
        int index = _exampleList.SelectedIndex;
        return index >= 0 && index < _exampleList.Items.Count ? _exampleList.Items[index].Text : null;
    }

    private void LoadSelectedExample()
    {
        if (SelectedExampleId() is not { Length: > 0 } id)
        {
            _store.MarkError("Выберите пример.");
            return;
        }
        string profileId = SelectedProfileId();
        Act(async () => await ApplyOptionsOnUi(await _client.LoadExampleAsync(id, profileId)));
    }

    private void RunSelectedExample()
    {
        if (SelectedExampleId() is not { Length: > 0 } id)
        {
            _store.MarkError("Выберите пример.");
            return;
        }
        string profileId = SelectedProfileId();
        Act(async () =>
        {
            bool osScenario = TuiLaunchPlanning.ResolveScenario(_profiles, profileId) is
                Besm6.Session.Launch.LaunchScenario.OsDubna or Besm6.Session.Launch.LaunchScenario.OsDispak;
            if (osScenario && _client.LiveOsProfileId == profileId &&
                id.EndsWith(".dub", StringComparison.OrdinalIgnoreCase))
            {
                await _client.SubmitLiveJobAsync(id);
                return;
            }
            JobOptions? options = await _client.LoadExampleAsync(id, profileId);
            await ApplyOptionsOnUi(options);
            await _windowSystem.InvokeAsync(RunJob);
        });
    }

    private void EditSelectedExample()
    {
        if (SelectedExampleId() is not { Length: > 0 } id ||
            !_client.Examples.TryGetPath(id, out string path))
        {
            _store.MarkError("Выберите пример.");
            return;
        }
        try
        {
            _editor.SetContent(File.ReadAllText(path));
            UpdateEditorHighlighter(force: true);
            _store.ClearError();
        }
        catch (Exception ex) { _store.MarkError(ex.Message); }
    }

    private const int ExamplePreviewLines = 160;

    private void UpdateExamplePreview()
    {
        string? id = SelectedExampleId();
        if (id == _lastExampleSelection) return;
        _lastExampleSelection = id;
        if (id is null || !_client.Examples.TryGetPath(id, out string path))
        {
            _examplePreviewMarkup.SetContent(["[dim](выберите пример)[/]"]);
            return;
        }
        try
        {
            string text = File.ReadAllText(path);
            int lineCount = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Length;
            var markup = new List<string> { $"[bold cyan]{TuiFormatting.Escape(id)}[/]" };
            markup.AddRange(TuiSyntax.HighlightText(text, language: null, maxLines: ExamplePreviewLines));
            if (lineCount > ExamplePreviewLines)
                markup.Add($"[dim]… показаны первые {ExamplePreviewLines} из {lineCount} строк — откройте «В редактор».[/]");
            _examplePreviewMarkup.SetContent(markup);
        }
        catch (Exception ex)
        {
            _examplePreviewMarkup.SetContent(["[red]" + TuiFormatting.Escape(ex.Message) + "[/]"]);
        }
    }

    private void UpdateEditorHighlighter(bool force = false)
    {
        if (_editor is null) return;
        string selected = SelectedValue(_editorLanguageDropdown, "auto");
        string language = selected switch
        {
            "dub" => "dub",
            "json" => "json",
            _ => TuiSyntax.DetectLanguage(_editor.GetContent()),
        };
        if (!force && language == _editorLanguage) return;
        _editorLanguage = language;
        _editor.SyntaxHighlighter = new TuiSyntaxHighlighter(language);
        _editor.RefreshSyntaxHighlighting();
    }

    private void DecodeInstruction()
    {
        try
        {
            int radix = int.Parse(SelectedValue(_instructionRadixDropdown, "8"), CultureInfo.InvariantCulture);
            int width = int.Parse(SelectedValue(_instructionWidthDropdown, "24"), CultureInfo.InvariantCulture);
            string syntax = SelectedValue(_instructionSyntaxDropdown, "autocode");
            ulong value = Convert.ToUInt64(_instructionValuePrompt.Input.Trim(), radix);
            var lines = TuiFormatting.DescribeInstruction(value, width, syntax);
            _instructionOutputMarkup.SetContent(TuiSyntax.HighlightInstructionLines(lines));
            _store.ClearError();
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            _instructionOutputMarkup.SetContent(["[red]" + TuiFormatting.Escape(ex.Message) + "[/]"]);
        }
    }

    private void EncodeFields()
    {
        try
        {
            if (!int.TryParse(_instructionRegisterPrompt.Input.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int register) ||
                register is < 0 or > 15)
                throw new ArgumentException("Register: 0..15 DEC.");
            if (!int.TryParse(_instructionOpcodePrompt.Input.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int opcode) ||
                opcode is < 0 or > 127)
                throw new ArgumentException("Opcode: octal 0..177.");
            if (!TryParseOctal(_instructionAddressPrompt.Input, out int address))
                throw new ArgumentException("Address: OCT.");
            ApplyEncodedInstruction(InstructionEditor.Encode(opcode, register, address));
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            _instructionOutputMarkup.SetContent(["[red]" + TuiFormatting.Escape(ex.Message) + "[/]"]);
        }
    }

    private void EncodeMnemonic()
    {
        try
        {
            string syntax = SelectedValue(_instructionSyntaxDropdown, "autocode");
            ApplyEncodedInstruction(InstructionEditor.EncodeText(_instructionMnemonicPrompt.Input, syntax));
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            _instructionOutputMarkup.SetContent(["[red]" + TuiFormatting.Escape(ex.Message) + "[/]"]);
        }
    }

    private void ApplyEncodedInstruction(uint encoded)
    {
        int width = int.Parse(SelectedValue(_instructionWidthDropdown, "24"), CultureInfo.InvariantCulture);
        int radix = int.Parse(SelectedValue(_instructionRadixDropdown, "8"), CultureInfo.InvariantCulture);
        ulong current;
        try { current = Convert.ToUInt64(_instructionValuePrompt.Input.Trim(), radix); }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException) { current = 0; }
        int half = width == 24 ? 0 : _instructionHalfPrompt.Input.Trim() == "1" ? 1 : 0;
        ulong combined = width == 24
            ? encoded
            : half == 0
                ? ((ulong)encoded << 24) | (current & 0xFFFFFFUL)
                : (current & 0xFFFFFFFFFF000000UL) | encoded;
        ulong maximum = width == 24 ? 0xFFFFFFUL : 0xFFFFFFFFFFFFUL;
        if (combined > maximum) throw new ArgumentException("Value exceeds the selected bit width.");
        string text = Convert.ToString((long)combined, radix).ToUpperInvariant();
        SetPromptText(_instructionValuePrompt, text);
        DecodeInstruction();
    }

    private static bool TryParseOctal(string text, out int value)
    {
        value = 0;
        string trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed.Any(character => character is < '0' or > '7')) return false;
        try
        {
            value = Convert.ToInt32(trimmed, 8);
            return value is >= 0 and <= 0x7FFF;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException) { return false; }
    }
}
