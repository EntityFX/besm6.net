using System.Globalization;
using System.Text;
using Besm6.Assembler.Disassembly;
using Besm6.Runtime;
using Besm6.Runtime.Execution;
using Besm6.Session.Hosting;
using Besm6.Session.Jobs;
using Besm6.Session.Protocol;
using Besm6.Session.Sessions;
using SharpConsoleUI.Parsing;

namespace Besm6.Tui;

/// <summary>Pure formatting helpers for the SharpConsoleUI panels and unit tests.</summary>
public static class TuiFormatting
{
    private const int MaximumOutputLines = 1500;

    public static string Escape(string? text) => MarkupParser.Escape(text ?? "");

    public static string FormatNumber(string value, int sourceBase, int bits, int targetBase)
    {
        try
        {
            ulong number = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? Convert.ToUInt64(value[2..], 16)
                : Convert.ToUInt64(value.Trim(), sourceBase);
            string text = targetBase switch
            {
                8 => Convert.ToString((long)number, 8).ToUpperInvariant(),
                16 => number.ToString("X", CultureInfo.InvariantCulture),
                _ => number.ToString(CultureInfo.InvariantCulture),
            };
            if (targetBase == 10) return text;
            int width = targetBase == 8 ? (bits + 2) / 3 : (bits + 3) / 4;
            return text.PadLeft(width, '0');
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            return value;
        }
    }

    public static List<string> FormatRegisters(TuiSnapshot snapshot, int numberBase)
    {
        if (snapshot.Registers is not { } registers)
            return ["[dim](нет снимка: загрузите задание и выполните Run / Refresh)[/]"];
        string k = FormatNumber(registers.K, 8, 15, numberBase) + (registers.RightHalf ? " R" : " L");
        var lines = new List<string>
        {
            $"[bold cyan]Регистры[/]  [dim]инструкций:[/] {registers.Instructions}",
            $"[bold]K[/] [yellow]{k}[/]   [bold]R[/] [yellow]{FormatNumber(registers.R, 8, 6, numberBase)}[/]   " +
            $"[bold]C[/] [yellow]{FormatNumber(registers.C, 8, 15, numberBase)}[/]",
            $"[bold]A[/] [yellow]{FormatNumber(registers.A, 16, 48, numberBase)}[/]",
            $"[bold]Y[/] [yellow]{FormatNumber(registers.Y, 16, 48, numberBase)}[/]",
            $"[dim]K {FormatNumber(registers.K, 8, 15, numberBase)}:[/] {TuiSyntax.HighlightDisassembly(registers.Disassembly)}",
            "",
            "[bold cyan]Индексные регистры[/]",
        };
        for (int index = 0; index < registers.M.Length; index++)
        {
            string value = FormatNumber(registers.M[index], 8, 15, numberBase);
            lines.Add($"[bold]M{index.ToString(CultureInfo.InvariantCulture)}[/] [yellow]{value}[/]");
        }
        return lines;
    }

    public static List<string> FormatMemory(TuiSnapshot snapshot, int numberBase)
    {
        if (snapshot.Memory.Length == 0) return ["[dim](память не запрошена)[/]"];
        var lines = new List<string>(snapshot.Memory.Length);
        foreach (MemoryWord word in snapshot.Memory)
        {
            string address = FormatNumber(word.Address, 8, 15, numberBase);
            string value = FormatNumber(word.Hex, 16, 48, numberBase);
            string disassembly = word.Disassembly is { Length: > 0 }
                ? "  " + TuiSyntax.HighlightDisassembly(word.Disassembly)
                : "";
            lines.Add($"[cyan]{address}[/]  [dim]{value}[/]{disassembly}");
        }
        return lines;
    }

    public static List<string> FormatMachineState(TuiSnapshot snapshot, int numberBase)
    {
        if (snapshot.MachineState is not { } state) return ["[dim](подробное состояние появится после загрузки машины)[/]"];
        var lines = new List<string>
        {
            $"[bold cyan]{Escape(state.MemoryModel)} / {Escape(state.ExecutionModel)}[/]" +
            (state.ServiceRuntime == "HostedDubna" ? " · Hosted Dubna services" : "") +
            (state.HardwareNanoseconds is { } ns ? $" · {ns} ns" : " · read buffers require hardware mode"),
            "",
        };
        if (snapshot.Registers is { } mainRegisters)
        {
            lines.Add("[bold cyan]Основные регистры (● 1 / ○ 0)[/]");
            lines.Add($"K {Bits(ParseBits(mainRegisters.K, 8), 15)}");
            lines.Add($"R {Bits(ParseBits(mainRegisters.R, 8), 6)}");
            lines.Add($"C {Bits(ParseBits(mainRegisters.C, 8), 15)}");
            lines.Add($"A {Bits(ParseBits(mainRegisters.A, 16), 48)}");
            lines.Add($"Y {Bits(ParseBits(mainRegisters.Y, 16), 48)}");
            lines.Add("");
        }
        lines.Add("[bold cyan]Буферы БРЧ / БРС / БРЗ / БАЗ / БАС[/]");
        foreach (IGrouping<string, BufferRegisterView> group in state.Buffers.GroupBy(buffer => buffer.Name))
        {
            lines.Add($"[bold]{Escape(group.Key)}[/]");
            foreach (BufferRegisterView buffer in group)
            {
                string flags = (buffer.Active is { } active ? $" active={(active ? 1 : 0)}" : "") +
                               (buffer.Ready is { } ready ? $" ready={(ready ? 1 : 0)}" : "") +
                               (buffer.PendingWrite is { } pending ? $" pendingWrite={(pending ? 1 : 0)}" : "");
                string address = buffer.Address is { } addr ? " @" + FormatNumber(addr.ToString(CultureInfo.InvariantCulture), 10, 15, numberBase) : "";
                lines.Add($"  [{buffer.Slot}] {Bits(buffer.Value, 48)}  {FormatNumber(buffer.Value.ToString(CultureInfo.InvariantCulture), 10, 48, numberBase)}{Escape(address + flags)}");
            }
        }
        if (state.ControlFlags is { } controls)
        {
            lines.Add($"М17 control flags: {FormatNumber(controls.ToString(CultureInfo.InvariantCulture), 10, 15, numberBase)}");
            lines.Add($"   {Bits(controls, 15)}");
        }
        if (state.Interrupts is { } interrupts) lines.Add($"Interrupts: {FormatNumber(interrupts.ToString(CultureInfo.InvariantCulture), 10, 48, numberBase)}");
        if (state.OperandProtection is { } protection) lines.Add($"РЗ operand protection: {FormatNumber(protection.ToString(CultureInfo.InvariantCulture), 10, 32, numberBase)}");
        if (state.ArithmeticCommands.Length > 0)
        {
            lines.Add("[bold]БАК - буфер арифметических команд[/]");
            for (int i = 0; i < state.ArithmeticCommands.Length; i++)
                lines.Add($"  БАК[{i}] {FormatNumber(state.ArithmeticCommands[i].ToString(CultureInfo.InvariantCulture), 10, 24, numberBase)}");
        }
        if (state.PageAssignment.Length > 0)
        {
            lines.Add("[bold]РП - приписа: математическая страница → физическая[/]");
            lines.Add("  " + string.Join(" ", state.PageAssignment.Select((page, index) => $"{index:X2}:{page}")));
        }
        if (state.Registers.Length > 0)
        {
            lines.Add("[bold]Специальные регистры[/]");
            foreach (var register in state.Registers.Where(r => r.Group is "Supervisor" or "Interrupts"))
                lines.Add($"  {Escape(register.Name)} = {FormatNumber(register.Value.ToString(CultureInfo.InvariantCulture), 10, register.Width, numberBase)}");
        }
        return lines;
    }

    private static ulong ParseBits(string value, int radix)
    {
        try { return Convert.ToUInt64(value, radix); }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException) { return 0; }
    }

    private static string Bits(ulong value, int width)
    {
        var builder = new StringBuilder(width * 2 + width / 4);
        for (int bit = width - 1; bit >= 0; bit--)
        {
            bool on = ((value >> bit) & 1UL) != 0;
            builder.Append(on ? "[green]●[/]" : "[dim]○[/]");
            if (bit % 8 == 0 && bit != 0) builder.Append(' ');
        }
        return builder.ToString();
    }

    /// <summary>Localized state label for the header and sidebar.</summary>
    public static string FormatState(string state) => state switch
    {
        "Idle" => "Ожидание",
        "Running" => "Выполняется",
        "Paused" => "Пауза",
        "Completed" => "Готово",
        "Ready" => "Готова",
        "Failed" => "Ошибка",
        "Halted" => "Остановлено",
        "WaitingInput" => "Ожидание ввода",
        _ => state,
    };

    /// <summary>Top-bar model cycle counter shown next to the clock.</summary>
    public static string FormatTicks(TuiSnapshot snapshot) => snapshot.Registers is { } registers
        ? "такты: " + registers.Ticks.ToString(CultureInfo.InvariantCulture)
        : "такты: —";

    /// <summary>Compact always-visible parameters block for the TUI sidebar.</summary>
    public static List<string> FormatSidebarParameters(TuiSnapshot snapshot)
    {
        string stateColor = snapshot.State is "Failed" or "Halted" ? "red" : snapshot.State == "Completed" ? "green" : "yellow";
        string profile = snapshot.PeripheralProfile is { } peripheral
            ? Escape(peripheral.Profile)
            : snapshot.JobOptions?.MachineModel is { } model ? Escape(model) : "—";
        string speed = snapshot.JobOptions?.Speed is { } jobSpeed ? Escape(jobSpeed) : "—";
        string mode = snapshot.JobOptions?.Mode is { } jobMode ? Escape(jobMode) : "—";
        string limit = snapshot.JobOptions?.InstructionLimit is { } jobLimit
            ? jobLimit.ToString(CultureInfo.InvariantCulture)
            : "—";
        var lines = new List<string>
        {
            "[bold cyan]Параметры[/]",
            $"[{stateColor}]●[/] [{stateColor}]{Escape(FormatState(snapshot.State))}[/] [dim]· профиль[/] {profile}",
            $"[dim]Темп:[/] {speed} · {mode} [dim]· лимит[/] {limit}",
            $"[dim]Файл:[/] {(snapshot.Uploaded ? Escape(snapshot.JobName) : "—")}",
        };
        if (snapshot.Error.Length > 0) lines.Add("[red]" + Escape(snapshot.Error) + "[/]");
        else if (snapshot.InputPrompt is { } prompt) lines.Add("[yellow]Ввод: " + Escape(prompt) + "[/]");
        return lines;
    }

    /// <summary>Compact always-visible register block for the TUI sidebar (Web-like left panel).</summary>
    public static List<string> FormatSidebarRegisters(TuiSnapshot snapshot, int numberBase)
    {
        if (snapshot.Registers is not { } registers)
            return ["[bold cyan]Регистры[/]", "[dim]нет снимка[/]"];
        var lines = new List<string>
        {
            $"[bold cyan]Регистры[/] [dim]· {registers.Instructions} команд[/]",
            $"K {FormatNumber(registers.K, 8, 15, numberBase)}{(registers.RightHalf ? " R" : " L")}  C {FormatNumber(registers.C, 8, 15, numberBase)}",
            $"R {FormatNumber(registers.R, 8, 6, numberBase)}  A {FormatNumber(registers.A, 16, 48, numberBase)}",
            $"Y {FormatNumber(registers.Y, 16, 48, numberBase)}",
        };
        for (int index = 0; index < registers.M.Length; index += 4)
        {
            var parts = new List<string>(4);
            for (int offset = 0; offset < 4 && index + offset < registers.M.Length; offset++)
            {
                int current = index + offset;
                parts.Add($"{current}:{FormatNumber(registers.M[current], 8, 15, numberBase)}");
            }
            lines.Add(string.Join(' ', parts));
        }
        return lines;
    }

    public static List<string> FormatOutput(TuiSnapshot snapshot, params string[] prefixes)
    {
        var matches = snapshot.Outputs
            .Where(pair => prefixes.Any(prefix => pair.Key == prefix || pair.Key.StartsWith(prefix + ":", StringComparison.Ordinal)))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
        if (matches.Length == 0) return ["[dim](вывод пока отсутствует)[/]"];
        var lines = new List<string>();
        foreach (var pair in matches)
        {
            if (matches.Length > 1) lines.Add($"[bold cyan]{Escape(pair.Key)}[/]");
            string[] sourceLines = pair.Value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            int start = Math.Max(0, sourceLines.Length - MaximumOutputLines);
            for (int i = start; i < sourceLines.Length; i++) lines.Add(Escape(sourceLines[i]));
        }
        return lines;
    }

    public static List<string> FormatPunchCards(TuiSnapshot snapshot, string format)
    {
        if (format == "braille")
        {
            string text = snapshot.Outputs.TryGetValue("punch", out string? braille) ? braille : "";
            if (text.Length == 0 && snapshot.Cards.Length == 0) return ["[dim](перфокарт пока нет)[/]"];
            return text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.None)
                .Select(Escape).ToList();
        }
        if (snapshot.Cards.Length == 0) return ["[dim](перфокарт пока нет)[/]"];
        var lines = new List<string> { $"[bold cyan]Карт: {snapshot.Cards.Length}[/]" };
        int[] labels = [12, 11, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9];
        for (int index = 0; index < snapshot.Cards.Length; index++)
        {
            PunchCardData card = snapshot.Cards[index];
            lines.Add($"Карта {index + 1}" + (card.Unit == 0 ? "" : $" · unit {card.Unit}"));
            lines.Add("    " + string.Concat(Enumerable.Range(0, 80).Select(column => (column + 1) % 10)));
            for (int row = 0; row < card.Rows.Length && row < labels.Length; row++)
            {
                string rowText = card.Rows[row].Replace('1', format == "ascii" ? 'O' : '#').Replace('0', '.');
                lines.Add($"{labels[row],2} |{rowText}|");
            }
        }
        return lines;
    }

    public static List<string> FormatPaperTape(TuiSnapshot snapshot)
    {
        var lines = new List<string>();
        if (snapshot.PeripheralProfile is { } profile)
        {
            lines.Add("[bold cyan]Считыватели перфоленты (FS1500)[/]");
            if (profile.PaperTapeReaders.Length == 0) lines.Add("  (нет)");
            foreach (int reader in profile.PaperTapeReaders) lines.Add($"  считыватель {reader}: подключён");
        }
        lines.Add("");
        lines.Add("[bold cyan]Перфоратор перфоленты (PL80)[/]");
        if (snapshot.PaperPunch.Count == 0) lines.Add("  (байтов пока нет)");
        foreach (var pair in snapshot.PaperPunch.OrderBy(pair => pair.Key))
        {
            lines.Add($"  устройство {pair.Key}: {pair.Value.Length} байт");
            lines.AddRange(FormatHex(pair.Value).Select(line => "  " + line));
        }
        return lines;
    }

    private static IEnumerable<string> FormatHex(byte[] bytes)
    {
        for (int index = 0; index < bytes.Length; index += 16)
            yield return string.Join(' ', bytes.Skip(index).Take(16).Select(value => value.ToString("X2", CultureInfo.InvariantCulture)));
    }

    public static List<string> FormatCardReaders(TuiSnapshot snapshot)
    {
        var units = new SortedSet<int>(snapshot.PeripheralProfile?.CardReaders ?? []);
        foreach (int unit in snapshot.CardReaders.Keys) units.Add(unit);
        if (units.Count == 0) return ["[dim](считыватели перфокарт не подключены)[/]"];
        var lines = new List<string>
        {
            "[bold cyan]Считыватель перфокарт (VU)[/]",
            "Уст.  Состояние             Карты  Колонка  Данные",
        };
        foreach (int unit in units)
        {
            if (!snapshot.CardReaders.TryGetValue(unit, out CardReaderData? reader))
            {
                lines.Add($"{unit,4}  Подключён");
                continue;
            }
            string state = reader.Event switch
            {
                "control" => "Управление " + Convert.ToString(reader.Command ?? 0, 8).ToUpperInvariant(),
                "column" => "Чтение",
                _ => "Подключён",
            };
            string column = reader.Column is { } columnValue && columnValue >= 0 ? columnValue.ToString(CultureInfo.InvariantCulture) : "";
            string data = reader.Register is { } register && reader.Column is { } c && c >= 0
                ? Convert.ToString((long)register, 8).PadLeft(8, '0')
                : "";
            lines.Add($"{unit,4}  {state,-20}  {reader.Cards?.ToString() ?? "",-5}  {column,-6}  {data}");
        }
        return lines;
    }

    public static List<string> FormatPlotter(TuiSnapshot snapshot)
    {
        var lines = new List<string>();
        if (snapshot.Plotter is { } plotter)
            lines.Add($"[bold cyan]Плоттер[/] · страница {Math.Max(1, plotter.Page)} · watanabe {plotter.WatanabeBytes} Б · calcomp {plotter.CalcompBytes} Б · tektronix {plotter.TektronixBytes} Б");
        foreach (string channel in new[] { "watanabe", "calcomp", "tektronix" })
        {
            if (!snapshot.Outputs.TryGetValue(channel, out string? data) || data.Length == 0) continue;
            lines.Add($"[bold]{channel}[/] ({data.Length} симв.)");
            string escaped = data.Length > 4000 ? data[^4000..] : data;
            lines.Add(Escape(escaped));
        }
        lines.Add("[bold cyan]Слова CLC плоттера[/]");
        if (snapshot.PlotterWords.Length == 0) lines.Add("  (слов пока нет)");
        foreach (PlotterWordData word in snapshot.PlotterWords.TakeLast(500))
            lines.Add($"  {(word.Move ? "Перемещение" : "Вывод")}  {word.Value.ToString("X12", CultureInfo.InvariantCulture)}");
        return lines;
    }

    public static List<string> FormatStorage(TuiSnapshot snapshot, int numberBase)
    {
        var lines = new List<string> { "[bold cyan]Смонтированные устройства[/]" };
        if (snapshot.Storage is { } storage)
        {
            if (storage.Mounts.Length == 0) lines.Add("  (нет)");
            foreach (StorageDeviceData mount in storage.Mounts)
                lines.Add($"  {mount.Kind,-5} устр. {FormatNumber(mount.Unit, 8, 6, numberBase)} · {mount.Words} слов · {(mount.ReadOnly ? "только чтение" : "чтение/запись")} · том {mount.Volume}");
            lines.Add("");
            lines.Add("[bold cyan]Файлы сессии[/]");
            foreach (SessionFileData file in storage.Files)
                lines.Add($"  {file.Name} ({file.Bytes} байт)");
        }
        else lines.Add("  (ожидание данных)");
        if (snapshot.MediaView is { } view)
        {
            lines.Add("");
            lines.Add($"[bold cyan]Образ: {Escape(view.Id)}[/] {view.Words.Length} / {view.TotalWords} слов" +
                      (view.LoadedAddress is { } loaded ? $" · загружен в {FormatNumber(loaded.ToString(CultureInfo.InvariantCulture), 10, 15, numberBase)}" : ""));
            foreach (MediaWord word in view.Words)
            {
                string offset = FormatNumber(word.Offset.ToString(CultureInfo.InvariantCulture), 10, 20, numberBase);
                string value = FormatNumber(word.Hex, 16, 48, numberBase);
                lines.Add($"{offset}  {value}  {Escape(word.Disassembly),-34}  {Escape(word.Text)}");
            }
        }
        return lines;
    }

    public static List<string> FormatStatistics(TuiSnapshot snapshot)
    {
        if (snapshot.Statistics is not { } statistics) return ["[dim](статистика не собрана: включите Statistics и выполните задание)[/]"];
        return
        [
            "[bold cyan]Статистика выполнения[/]",
            $"Выполнено команд: {statistics.CompletedInstructions}",
            $"Время выполнения: {statistics.ElapsedSeconds:F3} с",
            $"Производительность: {statistics.InstructionsPerSecond / 1_000_000.0:F3} MIPS",
            $"Модельное время: {(statistics.ModelSeconds is { } model ? model.ToString("F6", CultureInfo.InvariantCulture) + " с" : "—")}",
            $"Модельные такты: {(statistics.ModelCycles is { } cycles ? cycles.ToString(CultureInfo.InvariantCulture) : "—")}",
            $"Выделено памяти: {statistics.AllocatedBytes} байт",
            $"Сборок Gen 0: {statistics.Gen0Collections}",
            $"Режим скорости: {statistics.Speed}",
        ];
    }

    public static string FormatPeripheralSummary(TuiSnapshot snapshot)
    {
        if (snapshot.PeripheralProfile is not { } profile) return "Периферия: профиль ещё не выбран.";
        string printers = profile.Printers.Length == 0
            ? "—"
            : string.Join(", ", profile.Printers.Select(printer => $"{printer.Kind}:{printer.Unit}"));
        static string List(int[] values) => values.Length == 0 ? "—" : string.Join(",", values);
        string plotters = profile.PlotterTypes.Length == 0 ? "—" : string.Join(",", profile.PlotterTypes);
        return $"Профиль: {profile.Profile} · печать: {printers} · карты: {List(profile.CardReaders)} · " +
               $"лента: {List(profile.PaperTapeReaders)} · консоль: {List(profile.Consoles)} · " +
               $"serial: {List(profile.SerialTerminals)} · плоттер: {plotters}";
    }

    public static string FormatLiveStatus(TuiSnapshot snapshot, MachineProfile profile, string? liveProfileId)
    {
        if (!profile.OsProfile)
            return "[dim]Профиль не поддерживает гостевую ОС. Выберите OS Dubna или OS Диспак.[/]";
        if (snapshot.State == "Failed")
            return "[red]✖ ОС остановлена из-за ошибки[/] [dim]— перезапустите «▶ Запуск».[/]";
        string label = Escape(profile.ShortLabel ?? profile.Label);
        if (!string.Equals(liveProfileId, profile.Id, StringComparison.OrdinalIgnoreCase))
            return $"[yellow]○ ОС не запущена[/] [dim]({label}) — нажмите «▶ Запуск» до планировщика.[/]";
        string state = snapshot.State switch
        {
            "Running" => "выполняется",
            "Completed" => "готова",
            "Ready" => "готова к следующему заданию",
            "Paused" => "пауза",
            "Failed" => "ошибка",
            "Halted" => "остановлена",
            _ => snapshot.State,
        };
        return $"[green]● ОС работает[/] [dim]({Escape(state)}) — .dub-задания идут по одному без перезагрузки.[/]";
    }

    public static List<string> FormatLiveJobs(TuiSnapshot snapshot)
    {
        if (snapshot.NativeJobs.Length == 0) return [];
        var lines = new List<string> { "[bold cyan]Задания работающей ОС[/]" };
        foreach (NativeJobData job in snapshot.NativeJobs)
        {
            string name = Escape(string.IsNullOrWhiteSpace(job.Name) ? $"job-{job.Index + 1}" : job.Name);
            string state = job.Failed ? "[red]ошибка[/]"
                : job.Completed ? "[green]выполнено[/]"
                : job.Started ? "[yellow]выполняется[/]"
                : "[dim]в очереди[/]";
            string error = job.Failed && job.ErrorMessage is { Length: > 0 } message
                ? " [red]— " + Escape(message) + "[/]"
                : "";
            lines.Add($"  [{job.Index + 1}] {name} — {state}{error}");
        }
        return lines;
    }

    /// <summary>Localized job lifecycle label for the unified session queue.</summary>
    public static string DescribeJobStatus(JobStatus status) => status switch
    {
        JobStatus.Pending => "ожидает",
        JobStatus.Submitted => "передано ОС",
        JobStatus.Running => "выполняется",
        JobStatus.DrainingOutput => "завершение вывода",
        JobStatus.Succeeded => "выполнено",
        JobStatus.Failed => "ошибка",
        JobStatus.Cancelled => "удалено из очереди",
        JobStatus.Interrupted => "прервано (исход неизвестен)",
        _ => status.ToString(),
    };

    public static string DescribeQueueState(JobQueueState state) => state switch
    {
        JobQueueState.Running => "идёт",
        JobQueueState.Paused => "приостановлена",
        JobQueueState.Closed => "закрыта",
        _ => state.ToString(),
    };

    /// <summary>Formats the coordinator queue snapshot (revision, dispatch state, job statuses, last receipt).</summary>
    public static List<string> FormatSessionQueue(TuiSnapshot snapshot)
    {
        var lines = new List<string>();
        SessionSnapshot? session = snapshot.QueueSnapshot;
        if (session is null)
        {
            if (snapshot.Queue.Length > 0)
            {
                lines.Add($"[bold cyan]Очередь сеанса[/] [dim]— сессия ещё не запущена; подготовлено к следующей загрузке:[/] {snapshot.Queue.Length}");
                foreach (string name in snapshot.Queue)
                    lines.Add($"  [dim]•[/] {Escape(name)} — [dim]подготовлено[/]");
            }
            else
            {
                lines.Add("[dim](очередь сеанса ещё не создана)[/]");
            }
        }
        else
        {
            string stateColor = session.QueueState switch
            {
                JobQueueState.Paused => "yellow",
                JobQueueState.Closed => "dim",
                _ => "green",
            };
            lines.Add($"[bold cyan]Очередь сеанса[/] [dim]· ревизия[/] {session.Revision} [dim]· подача:[/] " +
                      $"[{stateColor}]{Escape(DescribeQueueState(session.QueueState))}[/]");
            lines.Add($"[dim]Ожидают:[/] {session.PendingCount} · [dim]активны:[/] {session.ActiveCount} · " +
                      $"[dim]выполнено:[/] {session.SucceededCount} · [dim]ошибок:[/] {session.FailedCount} · " +
                      $"[dim]удалено:[/] {session.CancelledCount} · [dim]прервано:[/] {session.InterruptedCount}");
            if (session.IsClosed) lines.Add("[dim]Сеанс закрыт для новых заданий.[/]");
            else if (session.IsClosing) lines.Add("[yellow]Сеанс закрывается — новые задания не принимаются.[/]");
            if (session.Jobs.Count == 0)
            {
                lines.Add("[dim](заданий в очереди сеанса нет)[/]");
            }
            else
            {
                foreach (JobSnapshot job in session.Jobs.OrderBy(job => job.Order))
                {
                    string symbol = job.Status switch
                    {
                        JobStatus.Pending => "[dim]•[/]",
                        JobStatus.Submitted or JobStatus.Running or JobStatus.DrainingOutput => "[yellow]▶[/]",
                        JobStatus.Succeeded => "[green]✓[/]",
                        JobStatus.Failed => "[red]✖[/]",
                        JobStatus.Cancelled => "[dim]×[/]",
                        JobStatus.Interrupted => "[red]![/]",
                        _ => "[dim]•[/]",
                    };
                    string color = job.Status switch
                    {
                        JobStatus.Succeeded => "green",
                        JobStatus.Failed or JobStatus.Interrupted => "red",
                        JobStatus.Running or JobStatus.Submitted or JobStatus.DrainingOutput => "yellow",
                        _ => "dim",
                    };
                    string interval = job.EndInstruction > 0
                        ? $" [dim]· команд {job.EndInstruction - job.StartInstruction}[/]"
                        : job.StartInstruction > 0 ? $" [dim]· с {job.StartInstruction}[/]" : "";
                    string error = job.ErrorMessage is { Length: > 0 } message
                        ? " [red]— " + Escape(message) + "[/]"
                        : "";
                    lines.Add($"  {symbol} [cyan]{Escape(job.JobId)}[/] {Escape(job.DisplayName)} — " +
                              $"[{color}]{Escape(DescribeJobStatus(job.Status))}[/]{interval}{error}");
                }
            }
        }
        if (snapshot.LastQueueReceipt is { } receipt)
        {
            string label = receipt.Status switch
            {
                EnqueueJobsStatus.Accepted => "[green]принято[/]",
                EnqueueJobsStatus.Replayed => "[cyan]повтор принятой команды[/]",
                EnqueueJobsStatus.Conflict => "[red]конфликт CommandId[/]",
                EnqueueJobsStatus.Rejected => "[red]отклонено[/]",
                _ => Escape(receipt.Status.ToString()),
            };
            string jobs = receipt.Receipt is { } accepted
                ? $" [dim]· заданий:[/] {accepted.JobIds.Count}"
                : "";
            lines.Add($"[dim]Последняя команда очереди:[/] [cyan]{Escape(receipt.CommandId)}[/] — {label}{jobs}");
            foreach (QueueIssue issue in receipt.Issues)
                lines.Add($"  [red]— {Escape(issue.Code.ToString())}: {Escape(issue.Message)}[/]");
        }
        return lines;
    }

    /// <summary>Splits a semicolon/newline separated list of paths or example IDs.</summary>
    public static IReadOnlyList<string> ParsePathList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        return text.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim().Trim('"'))
            .Where(part => part.Length > 0)
            .ToArray();
    }

    public static string FormatJobHeader(TuiSnapshot snapshot)
    {
        string job = snapshot.Uploaded ? Escape(snapshot.JobName) : "не выбрано";
        string options = snapshot.JobOptions is { } value
            ? $" · {Escape(value.Format)} · {Escape(value.MachineModel ?? "auto")} · {Escape(value.Speed ?? "auto")} · {Escape(value.Mode ?? "full")}"
            : "";
        return $"Файл: {job}{options}";
    }

    public static IReadOnlyList<InstructionOperation> Operations => InstructionEditor.Operations;

    public static List<string> DescribeInstruction(ulong value, int width, string syntax)
    {
        ulong maximum = width == 24 ? 0xFFFFFFUL : 0xFFFFFFFFFFFFUL;
        if (value > maximum) throw new ArgumentException("Value exceeds the selected bit width.");
        var lines = new List<string>
        {
            $"OCT {Convert.ToString((long)value, 8).PadLeft(width / 3, '0')}",
            $"HEX {value.ToString(width == 24 ? "X6" : "X12", CultureInfo.InvariantCulture)}",
            $"DEC {value}",
            $"BIN {Convert.ToString((long)value, 2).PadLeft(width, '0')}",
        };
        InstructionView[] halves = width == 48
            ? [InstructionEditor.Decode((uint)(value >> 24)), InstructionEditor.Decode((uint)(value & 0xFFFFFF))]
            : [InstructionEditor.Decode((uint)value)];
        for (int index = 0; index < halves.Length; index++)
        {
            InstructionView half = halves[index];
            string text = syntax switch
            {
                "bemsh" => half.Bemsh,
                "madlen" => half.Madlen,
                _ => half.Autocode,
            };
            string prefix = halves.Length == 1 ? "" : index == 0 ? "L: " : "R: ";
            lines.Add($"{prefix}{text}");
            lines.Add($"  M{half.Register} · {(half.Long ? "long" : "short")} · op {Convert.ToString(half.Opcode, 8)} · " +
                      $"address {Convert.ToString(half.Address, 8).PadLeft(5, '0')} ({half.Address} DEC) · " +
                      $"extension {(half.Extension ? 1 : 0)}");
        }
        return lines;
    }

    public static int ParseRadix(string text)
    {
        string trimmed = text.Trim();
        return trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? 16
            : trimmed.Length > 1 && trimmed[0] == '0' && trimmed.All(c => c is >= '0' and <= '7') ? 8
            : 10;
    }
}
