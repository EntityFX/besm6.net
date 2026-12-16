# Независимая проверка таймингов БЭСМ-6 в Besm6.Net (с фокусом на экстракоды)

Дата: 2026-12-16  
Репозиторий: `C:\projects\besm6.net`  
Режим работы: рабочее дерево, без коммитов; `docs/*.pdf`/`*.pptx` и канонические медиа не изменялись.  
Примечание о параллельной работе: во время проверки в рабочем дереве появилось незакоммиченное изменение `tools/WhetstoneJitProbe/Program.cs` (3 строки, не моё); оно не затрагивалось.

> **Обновление 2026-12-16:** отчёт фиксирует аудит до физических исправлений.
> Находки реализованы в `HardwareSupervisorDefaults`/`HostedOriginalTiming`:
> буфер 330 нс, hosted 4+4+8, математика 55–90 мкс, явные профили
> `book110`/`toii100` и `transcript`/`historical`, переснятая калибровка
> `0.613647/1.736145`; актуальные числа — в
> `reports/physical-timing-fidelity-research-2026-12-16.md` §7,
> `reports/historical-machine-calibration-2026-12-16.md` и
> `reports/hardware-os-benchmarks-2026-12-16.md`.

## 1. Краткий вывод

1. **`BookTimingSpecification` — точная транскрипция приложения 1 книги Салтыкова/Макаренко (1976, с. 247–249).** Все 47 опкодов таблицы (короткие и длинные команды, с учётом групповых строк) совпадают с транскрипцией по УУ, min/средн./max АУ и номеру страницы; независимые тестовые векторы `HardwareTimingTests.PublishedAuEnvelopesMatchIndependentNanosecondVectors` подтверждают пересчёт в наносекунды при такте **110 нс**. Ошибок транскрипции/единиц в самом `BookTimingSpecification` не найдено.
2. **Но единой временной шкалы в проекте нет — сосуществуют четыре несовместимые модели:**
   - физический такт ТО: **10 МГц / 100 нс** (`ТО-II` §1.1, §4.5; `ТО-I` §2.10, §5.2);
   - «машинный такт» таблиц 1976 года: **0,11 мкс = 110 нс** (`book/fortran-1976/01-besm6.md` §4; `ТО-IX` §3.1);
   - legacy-таблица `Besm6Timing`: **100 нс** и упрощённые стоимости (A+X=2, A*X=7, A/X=12 тактов), которые качественно и количественно противоречат приложению 1 (11/18/50 тактов АУ);
   - hosted `original`: `BookTimingSpecification` (110 нс) + отдельные эмпирические коэффициенты `ModelTimeFactor=0.670839`, `MathFactor=1.769005` и shadow-модель памяти/УУ/АУ; hardware: control-длительности из legacy `Besm6Timing` (100 нс), переменные АУ — из книги (110 нс), фиксированные ААХ/АОХ/АПХ/АУХ — по 100-нс циклу.
3. **Главное расхождение по экстракодам — стоимость входа экстракода.** `ТО-IX` §3.55 (строки 1848–1858) прямо задаёт для всех экстракодов 050–077: **в УУ 7 тактов, в АУ не поступает** (0,7 мкс при 100 нс или 0,77 мкс при 110 нс). В коде же:
   - `Besm6Timing.ExtracodeCycles = 50` → **5 мкс** (50 × 100 нс) для всех 24 экстракодов 050–077 и длинных 0200/0210; это же значение попадает в `HardwareSupervisorDefaults.ControlDurations` и в hardware-automatic тайминг;
   - измеренный вклад входа `*50`, `*57`, `*73` в native OS hardware — **5000 нс** (полный микропрогон `*50 0 → stop в векторе` = 7000 нс); завышение относительно ТО-IX примерно **в 7 раз** (+4,3 мкс на каждый экстракод в hardware-пути native OS).
4. **Математические экстракоды 1976 года описаны как программные процедуры ОС:** книга §6 (`01-besm6.md`, строка 215) даёт **55–90 мкс** для `√x, sin, cos, arctg, arcsin, ln, e^x` и **25 мкс** для `[x]`. В коде:
   - hosted `original` (сырые значения `HostedMathTiming`): SQRT 40, SIN/COS 50, ATAN 80, ASIN 120, LOG 80, EXP 60, FLOOR и прочие сервисы 5 мкс — **3 функции ниже диапазона, ASIN выше, FLOOR занижен в 5 раз**; после глобальной калибровки (нетто-множитель 1,1867) SQRT 47,5, SIN/COS 59,3, ATAN/LOG 94,9, ASIN 142,4, EXP 71,2, FLOOR 3,35 мкс — FLOOR по-прежнему занижен в 7,5 раза, SQRT/SIN ниже 55, ATAN/LOG/ASIN выше 90;
   - `max`/`virtual` и hardware default: все экстракоды без различия классов стоят **5 мкс (50 тактов)** — для математических функций это занижение в 11–18 раз относительно книги, для FLOOR — в 5 раз;
   - это частично признано в `docs/original-timing.md` как «допущения, не найденная таблица измерений БЭСМ-6», но **противоречие с ТО-IX по 7 тактам входа** нигде не отмечено и выглядит как явный баг/неверная оценка.
5. **Нематематические экстракоды не дифференцированы:** E57 (кроме FLOOR), E60–E77 (PRINT, TAPE/DRUM, SJ, CTX, терминал, время и т. п.), а также длинные E20/E21 получают общий тариф 5 мкс сырых (3,35 мкс в калиброванном `original`, 5 мкс в `max`/`virtual`, 5 мкс входа в hardware + гостевой код). Для FLOOR это прямо противоречит книге (25 мкс), для остальных — не подтверждено источником; в `hosted` реальные задержки этих сервисов (парсинг/форматирование E50, печать, обмен, завершение задачи) не моделируются.
6. **Мелкий баг:** в `HardwareSupervisorDefaults.ArithmeticDurations()` комментарий утверждает, что у `Aex` нет книжного envelope и добавляет fallback 400 нс, но `BookTimingSpecification` уже содержит `Aex` (2 / 2,5 / 3 такта → 275 нс), поэтому `TryAdd(Aex, 400)` — мёртвый код; фактически `Aex` = **275 нс**, а не 400.
7. **Сопутствующие расхождения (не только экстракоды):** legacy `Besm6Timing` и hardware control-длительности используют упрощённые 100-нс значения (в т.ч. A+X 2 такта/200 нс против 3 УУ + 11×110 нс АУ в книге; A*X 7/700 нс против 18×110; A/X 12/1200 нс против 50×110); отсутствующие в книге команды (`002`, `032`, `033`, `046`, `047`, `Stop`, `036`) получают fallback 2 такта/200 нс, тогда как ТО-IX §3.55/3.57/3.59/3.60/3.61 даёт другие значения (например, Stop УУ 7 тактов, ОВУ 033 УУ 3 такта + АУ 7/8/8, ЗпР 002 УУ 2 + АУ 3/3/3). Буферный доступ: `original` 220 нс, hardware `BufferHitNs=100` нс против ТО-IX §4.2 `0,33 мкс=330 нс`. Задержка обмена в functional-модели `20 ticks = 2 мкс` (при 10 МГц) против `ExchangeReadyNs=20 000` нс = **20 мкс** в hardware defaults (расхождение в 10 раз).
8. **Тесты:** все существующие наборы проходят (`Runtime.Tests` 1692/1692, `Processor.Tests` 1723/1723, `Cli.Tests` 55/55, дополнительно `Architecture` 42, `Assembler` 31, `Jit` 33; целевые timing-тесты 105/105). Но тесты фиксируют **текущие** значения (например, `HardwareSupervisorDefaultsTests` прямо проверяет 50 тактов/5000 нс для экстракодов, `OpcodeProfilerTests` — legacy-таблицу), поэтому их прохождение подтверждает соответствие коду, а не историческую точность.

---

## 2. Методология и проверенные источники

### 2.1. Что изучено в коде

- `src/Besm6.Runtime/Timing/Specifications/BookInstructionTiming.cs`
- `src/Besm6.Runtime/Profiling/Besm6Timing.cs`
- `src/Besm6.Runtime/Timing/HostedOriginalTiming.cs` (`HostedTimingCalendar`, `HostedTimingParameters`, `HostedMathTiming`)
- `src/Besm6.Runtime/Loading/HardwareSupervisorDefaults.cs`
- `src/Besm6.Runtime/Timing/Arithmetic/**` (`ArithmeticUnitStages`, `ArithmeticStageController`, `ArithmeticFixedCompletionTiming`, `DivisionControl` и др.)
- `src/Besm6.Runtime/Timing/Memory/**` (`MramReadTiming`, `MramMemoryPort`)
- `src/Besm6.Runtime/Timing/Calendar/**`, `src/Besm6.Runtime/Timing/Devices/SupervisorIoHardwareTiming.cs`
- `src/Besm6.Runtime/Modeling/HardwareProcessorModel*.cs`, `HardwareExecutionConfiguration.cs`, `HardwareBufferedMemory*.cs`
- `src/Besm6.Runtime/Execution/ExecutionLoop.cs`, `FunctionalProcessorSimulation.cs`, `ExecutionAccountingSession.cs`, `HostedSupervisorBridge.cs`
- `src/Besm6.Runtime/Extracodes/**` (`ExtracodeHandler`, `HostedMathService.Operations.cs`, `HostedStorageService.Files.cs` и др.)
- `src/Besm6.Processor/Execution/ExtracodeInstructionExecutor.cs`, `InstructionExecutor.Supervisor.cs`, `src/Besm6.Processor/Supervisor/SupervisorControl.cs`
- тесты `ExtracodeLatencyTests.cs`, `HardwareTimingTests.cs`, `HostedOriginalTimingTests.cs`, `HardwareSupervisorDefaultsTests.cs`, `OpcodeProfilerTests.cs`, `HardwareAutomaticExecutionTests.cs`, `NativeOsHardwareExecutionTests.cs` и др.

### 2.2. Документация проекта

- `docs/original-timing.md`
- `docs/extracode-latency-model-time.md`
- `docs/modes-and-media.md`
- `docs/besm6-machine.md` (§7, §9)
- `reports/whetstone-hardware-os-evidence-2026-12-16.md`
- `reports/hosted-supervisor-verification.md`
- `reports/whetstone-simh-crosscheck-2026-12-16.md`
- `book/fortran-1976/01-besm6.md`, `05-appendices.md`, `original/page-247..249.png` (сканы; транскрипция сверена с кодом)

### 2.3. Первичные источники

- Салтыков А. И., Макаренко Г. И. «Программирование на языке Фортран», 1976:
  - §1: `book/fortran-1976/01-besm6.md` строки 18, 97 (цикл МОЗУ 2 мкс, средние 1,2 / 2,0 / 5,5 / 0,5 мкс);
  - §4: строка 161 («Длительность одного машинного такта равна 0.11 микросекунды»);
  - §6: строки 203–231 (экстракоды; строка 211 — отображение `*50..*57`; строка 215 — **55–90 мкс**, `[x]` — **25 мкс**);
  - приложение 1: `book/fortran-1976/05-appendices.md` строки 11–66 (команды), 68–95 (мнемокоды экстракодов).
- ТО БЭСМ-6:
  - `book/specs/БЭСМ6-ТО-I-общее-описание-машины.md` строки 151–156, 444–456 (8 блоков МОЗУ, цикл 2 мкс, выборка 0,9 мкс, сдвиг 0,3 мкс);
  - `book/specs/БЭСМ6-ТО-II-система-элементов.md` строки 51, 299–311 (10 МГц, такт 100 нс);
  - `book/specs/БЭСМ6-ТО-III.I-часть1-устройство-управления.md` строки 47, 159 (минимальный период УУ 3 такта = 300 нс; выработка адреса экстракода через таблицу рассылок);
  - `book/specs/БЭСМ6-ТО-III.II-часть2-устройство-управления.md` строки 524–532 (выполнение экстракода: Aисп → M14, следующий адрес → №26, переход на 550–577 для 050–077 и 560/561 для 20/21);
  - `book/specs/БЭСМ6-ТО-IV-арифметическое-устройство.md` строки 812–816, 1263 (проверка делителя 2,5 такта, УДО 3 такта; 42 разряда частного), 880 (задержка 3 такта при записи/чтении БРЗ);
  - `book/specs/БЭСМ6-ТО-IX-описание-системы-команд.md` строки 203 (асинхронность и зависимость от операндов/каналов), 379 (такт 0,11 мкс), **1848–1858 (§3.55: экстракоды 050–077 — в УУ 7 тактов, в АУ не поступает)**, 1872–1875 (адреса 00550–00577), 1905 (002: УУ 2, АУ 3/3/3), 1998 (033 ОВУ: УУ 3, АУ 7/8/8), 2105 (032 ВП: УУ 7), 2153 (Ост: УУ 7), 2207 (8 блоков, цикл 2 мкс), 2213 (цикл БРЗ 0,33 мкс);
  - `book/specs/БЭСМ6-ТО-VI-управление-внешними-устройствами.md` строка 92 (обслуживание ВУ программами супервизора, задержки порядка мкс), 444 (общий канал МОЗУ, шаг 0,3 мкс).
- Примечание об OCR: в ТО-IX местами перепутаны восьмеричные коды в заголовках (например, «Код операции 053» для ОВУ при тексте про 033; «Код операции 55» для Ост; «060, 061» для Э20/Э21). Числа времени при этом согласуются с архитектурой и таблицей приложения 1.

### 2.4. Независимые измерения

Создан временный консольный стенд вне репозитория (`%TEMP%\opencode\timingprobe`), ссылающийся на Release-сборки `Besm6.Runtime/Architecture/Assembler/Processor/Jit` (без изменения product-кода):

1. **Hosted `original`**: запуск `DubnaLoader` с `ExecutionSpeed.Original`, `CollectStatistics=true`, для каждого микропрогона дважды: с `originalTimeFactor=1, originalMathFactor=1` (сырое время) и с дефолтными коэффициентами `0.670839 / 1.769005`. Времена — `Statistics.ModelSeconds` (точные наносекунды статистического календаря, без 20-мс квантования CTIME).
2. **Hardware native OS Dubna**: `MachineCore.CreateNativeDubna128K()` + `NativeDubnaBoot.PowerOn()`, `HardwareSupervisorDefaults.CreateNativeDubnaOs(...)`, программа в `0x200`, останов в векторе `0x140+opcode`; считывалось `HardwareTimeline.Now.Nanoseconds` и число завершённых инструкций.
3. **Reflection** к internal `HostedMathTiming.Nanoseconds` и `HostedTimingParameters.Default` для прямой проверки таблицы и коэффициентов.
4. **Тесты**: `dotnet test <project> -c Release --no-build --nologo -v q` для `Besm6.Runtime.Tests`, `Besm6.Processor.Tests`, `Besm6.Cli.Tests`, а также `Architecture`, `Assembler`, `Jit`.

---

## 3. Временные шкалы и где какая используется

| Шкала / источник | Значение такта | Где в коде | Что важно |
|---|---:|---|---|
| Физический такт по ТО-II/ТО-IX | **100 нс** (10 МГц) | `HardwareSupervisorDefaults` `ArithmeticCycleNs=100`, `Besm6Timing.NanosecondsPerCycle=100`, `ModelTime.TicksTo*` | ТО-II §1.1/4.5; ТО-IX §4.1/4.2 |
| «Машинный такт» таблиц 1976 г. | **110 нс** | `BookInstructionTiming.NanosecondsPerCycle=110` (`BookInstructionTiming.cs:23`); формула `averageHalfCycles*55` (`:25-26`) | Книга §4 строка 161; ТО-IX §3.1 строка 379 |
| Legacy-таблица `Besm6Timing` | 100 нс × упрощённые «такты» | `Besm6Timing.cs:17,38-115`, `ExecutionAccountingSession.cs:15-26`, `OpcodeProfiler.cs`, `HardwareSupervisorDefaults.cs:50-64` | Используется для `max`/`virtual`, профайлера, `modelCycles`, а также для control-длительностей hardware |
| Hosted `original` (статистический календарь) | нс; книга 110 нс; коэффициенты | `HostedOriginalTiming.cs` | УУ/АУ/память раздельны; `ModelTimeFactor`, `MathFactor`; fallback на `Besm6Timing×100` для отсутствующих в книге |
| Hardware timeline | нс, явные события | `HardwareProcessorModel`, `MramMemoryPort`, `SupervisorIoHardwareTiming` | Control из legacy 100 нс; АУ переменные из книги 110 нс; фиксированные АУ из 100-нс цикла; память 2000/900/1500/100 нс |
| Functional supervisor/native | 1 завершённая инструкция = 1 тик | `FunctionalProcessorSimulation.cs:21,176-215`, `ExtracodeLatencyTests` | Hosted-сервисы синхронны (Latency=0);-device delay 20 тиков = 2 мкс при 10 МГц; guest-код вектора исполняется обычными тиками |

**Вывод по шкалам:** смешение 100/110 нс не случайное, а заложено в разные классы модели, но внутри **hardware** модели оно смешано в одном расчёте: control-длительности берутся из legacy-таблицы в 100 нс (`HardwareSupervisorDefaults.cs:33,63-64`), переменные АУ — из книги в 110 нс (`:107-109`), а фиксированные `Aax/Aox/Apx/Aux` — из `ArithmeticFixedCompletionTiming` с `ArithmeticCycle=100` нс (`ArithmeticFixedCompletionTiming.cs:18-24`). Это требует явной оговорки/унификации.

---

## 4. Обычные команды: сверка с приложением 1 и кодом

### 4.1. `BookTimingSpecification` против приложения 1 (с. 247–249)

Ниже — полная сверка (такты книги → нс в `BookTimingSpecification`; «средн.» вычисляется как `halfCycles*55`). Все строки совпали с транскрипцией `book/fortran-1976/05-appendices.md:11-66` и независимыми векторами `HardwareTimingTests.cs:164-251`.

| КОП | Мнемокод | УУ, такты | АУ min/средн/max, такты | `BookTimingSpecification`, нс (УУ; АУ min/средн/max) | Страница | Совпадение |
|---:|---|---:|---|---|---|---|
| 000 | ATX | 3 | 3/3/3 | 330; 330/330/330 | 247 | да |
| 001 | STX | 6 | 5/6/6 | 660; 550/660/660 | 247 | да |
| 003 | XTS | 6 | 5/6/6 | 660; 550/660/660 | 247 | да |
| 004–007 | A+X, A−X, X−A, AMX | 3 | 5/11/280 | 330; 550/1210/30800 | 247 | да |
| 010 | XTA | 3 | 2/2,5/3 | 330; 220/275/330 | 247 | да |
| 011 | AAX | 3 | 4/4/4 | 330; 440/440/440 | 247 | да |
| 012 | AEX | 3 | 2/2,5/3 | 330; 220/275/330 | 247 | да |
| 013 | ARX | 3 | 3/6/27 | 330; 330/660/2970 | 247 | да |
| 014 | AVX | 3 | 4/5/25 | 330; 440/550/2750 | 247 | да |
| 015 | AOX | 3 | 4/4/4 | 330; 440/440/440 | 247 | да |
| 016 | A/X | 3 | 47/50/174 | 330; 5170/5500/19140 | 247 | да |
| 017 | A*X | 3 | 15/18/162 | 330; 1650/1980/17820 | 247 | да |
| 020 | APX | 3 | 53/53/53 | 330; 5830/5830/5830 | 247 | да |
| 021 | AUX | 3 | 53/53/53 | 330; 5830/5830/5830 | 247 | да |
| 022 | ACX | 3 | 54/56/78 | 330; 5940/6160/8580 | 247 | да |
| 023 | ANX | 3 | 7/32/78 | 330; 770/3520/8580 | 247 | да |
| 024–025 | E+X, E−X | 3 | 3/5/133 | 330; 330/550/14630 | 247 | да |
| 026 | ASX | 3 | 4/—/68 | 330; 440/null/7480 | 247 | да (нет среднего) |
| 027 | XTR | 3 | 2/2,5/3 | 330; 220/275/330 | 248 | да |
| 030 | RTE | 3 | 2/3/3 | 330; 220/330/330 | 248 | да |
| 031 | YTA | 3 | 3/5/133 | 330; 330/550/14630 | 248 | да |
| 034–035 | E+N, E−N | 3 | 3/5/133 | 330; 330/550/14630 | 248 | да |
| 036 | ASN | 3 | 4/—/68 | 330; 440/null/7480 | 248 | да (нет среднего) |
| 037 | NTR | 3 | 2/2,5/3 | 330; 220/275/330 | 248 | да |
| 040 | ATI | 14 | 3/3/3 | 1540; 330/330/330 | 248 | да |
| 041 | STI | 14 | 3/3/3 | 1540; 330/330/330 | 248 | да |
| 042 | ITA | 6 | 3/3/3 | 660; 330/330/330 | 248 | да |
| 043 | ITS | 9 | 5/6/6 | 990; 550/660/660 | 248 | да |
| 044 | MTJ | 6 | — | 660; — | 248 | да |
| 045 | J+M | 6 | — | 660; — | 248 | да |
| 22 | UTC | 4 | — | 440; — | 248 | да |
| 23 | WTC | 13 | 3/3/3 | 1430; 330/330/330 | 248 | да |
| 24 | VTM | 4 | — | 440; — | 249 | да |
| 25 | UTM | 4 | — | 440; — | 249 | да |
| 26 | UZA | 15; 12 | 3/3/3 | 1650; 1320; 330/330/330 | 249 | да (обе альтернативы) |
| 27 | U1A | 15; 12 | 3/3/3 | 1650; 1320; 330/330/330 | 249 | да |
| 30 | UJ | 7 | — | 770; — | 249 | да |
| 31 | VJM | 7 | — | 770; — | 249 | да |
| 34 | VZM | 7; 4 | — | 770; 440; — | 249 | да |
| 35 | V1M | 7; 4 | — | 770; 440; — | 249 | да |
| 37 | VLM | 7; 4 | — | 770; 440; — | 249 | да |
| 32 | IJ | 7 | — | 770; — | 249 | да |

### 4.2. Legacy `Besm6Timing` против книги и hardware defaults

`Besm6Timing` (100 нс) — это отдельная упрощённая таблица из `book/03-instruction-set.md` §3.7; она **не совпадает** с приложением 1:

| Команда | Книга, АУ средн. (110 нс) | `BookTimingSpecification` (нс) | `Besm6Timing` (тактов × 100 нс) | Hardware `ControlDurations` (нс) / `ArithmeticDurations` (нс) | Комментарий |
|---|---:|---:|---:|---|---|
| ATX | 3 такта | 330 | 2 / 200 | 200 / 330 (ключ есть, но ATX — memory-команда) | legacy недобирает УУ |
| XTA | 2,5 такта | 275 | 2 / 200 | 200 / 275 | ok по количеству, другая шкала |
| A+X | 11 тактов | 1210 | 2 / 200 | 200 / 1210 | книжное среднее 1210; legacy 200 — в 6 раз меньше |
| A*X | 18 тактов | 1980 | 7 / 700 | 700 / 1980 | legacy 700 — в 2,8 раза меньше |
| A/X | 50 тактов | 5500 | 12 / 1200 | 1200 / 5500 | legacy 1200 — в 4,6 раза меньше |
| AAX/AOX | 4 такта | 440 | 1 / 100 | 100 / фикс. 400 | legacy 100/фикс. 400; книга 440 (110 нс) |
| APX/AUX | 53 такта | 5830 | 2 / 200 | 200 / фикс. 5300 | legacy 200/фикс. 5300; книга 5830 |
| AEX | 2,5 такта | 275 | 1 / 100 | 100 / 275 (не 400!) | мёртвый `TryAdd(Aex,400)` |
| ASX/ASN | 4/—/68 | 440/null/7480 | 2 / 200 | 200 / 7480 (max) | `original` ASX=max 68×110, ASN=формула `4+|n|` |
| UJ/VJM/IJ | 7 тактов | 770 | 2 / 200 | 200 / — | legacy 200 против 770 |
| UZA/U1A | 15;12 тактов | 1650;1320 | 2 / 200 | 200 / 330 | в `original` выбор по исходу ветви |
| ATI/STI | 14 тактов УУ | 1540 | 1 / 100 | 100 / — | legacy 100 против 1540 |
| WTC | 13 тактов УУ | 1430 | 1 / 100 | 100 / 330 | legacy 100 против 1430 |
| VTM/UTM | 4 такта | 440 | 1 / 100 | 100 / — | legacy 100 против 440 |

Примечания:
- `Besm6Timing` используется для `max`/`virtual` CTIME (`ExecutionLoop.cs:94-103`, `ExecutionAccountingSession.cs:15-26`) и для profile/Dhrystone/Whetstone (`OpcodeProfiler.cs`), где уже в `docs/besm6-machine.md` §9.1/§7.1 задокументировано расхождение. Важно: **то же самое legacy-значение формирует hardware `ControlDurations`** (`HardwareSupervisorDefaults.cs:50-64`), что не является реконструкцией УУ по приложению 1.
- В `HostedOriginalTiming.Complete` для неизвестных книге опкодов (включая `Stop`, `Mod`, `Ext`, `Op33`, `Op46`, `Op47`, `Op36`) выполняется fallback `Besm6Timing.CyclesOf(opcode)*100` (`HostedOriginalTiming.cs:113-119`); для совсем неизвестных opcode `DefaultCycles=2` → 200 нс. Это противоречит комментарию `BookTimingSpecification` «Unknown opcodes have no invented default» — дефолт есть в потребителе.
- Ветвления: `BookTimingSpecification` хранит оба значения УУ (`15;12` для UZA/U1A, `7;4` для VZM/V1M/VLM), `HostedOriginalTiming.Taken` выбирает max для взятого перехода и min для невзятого (`HostedOriginalTiming.cs:55-68,120-122`). В книге соответствие исходу не указано; это явно описанное допущение (`docs/original-timing.md:31-36`).
- ASN/ASX: в `original` ASN считается как `(4 + |n|) * 110` нс, ASX — верхняя граница `68*110=7480` нс (`HostedOriginalTiming.cs:129-135`); в книге среднего нет, max 68 тактов. В hardware `ArithmeticDurations` для обеих берётся max 7480 нс без зависимости от сдвига (`HardwareSupervisorDefaults.cs:107-109`).
- Отсутствующие в приложении 1 команды:

| КОП | Документировано в ТО-IX | В коде (`Besm6Timing`/hardware control) | В `BookTimingSpecification` | Комментарий |
|---|---|---|---|---|
| 002 `Mod` | §3.57 стр.1905: УУ 2; АУ 3/3/3 такта | 2×100=200 нс; АУ не моделируется | нет | в hardware/`original` fallback 200 нс; при 110 нс книга дала бы 220 нс УУ |
| 032 `Ext` | §3.62 стр.2171–2175: неиспользованный код; в супервизоре как ОВУ(035) | 2×100=200 нс | нет | fallback |
| 033 `Op33` (ОВУ) | §3.59 стр.1998: УУ 3; АУ 7/8/8 тактов | 2×100=200 нс; АУ отдельно не задано; I/O hardware timing отдельно | нет | занижение control (200 vs 330/300 нс) и нет AU-составляющей |
| 046/047 | §3.63–3.64: неиспользованные, в супервизоре меняют индекс-регистр | 2×100=200 нс | нет | fallback |
| 036 | §3.65: как 034 (И0) | 2×100=200 нс | нет | fallback |
| Stop (`0330`/enum `0xD8`) | §3.61 стр.2153: УУ 7 тактов, АУ нет | 2×100=200 нс | нет | занижение в 3,5 раза по числу тактов (200 vs 700/770 нс) |

---

## 5. Экстракоды: полная матрица классов

### 5.1. Вход экстракода как инструкции (все 050–077 и длинные 0200/0210)

| Утверждение | Документированное значение | Что в коде | Статус | Источник |
|---|---|---|---|---|
| Время выполнения экстракода в УУ (050–077) | **7 тактов**; АУ не участвует. При 0,1 мкс = 0,7 мкс; при 0,11 мкс = 0,77 мкс | `Besm6Timing.ExtracodeCycles = 50`; `CyclesOf` для `0x28..0x3F,0x80,0x88` возвращает 50; ×100 нс = **5000 нс**. `HardwareSupervisorDefaults.ControlDurations()` добавляет числовые ключи `0x28..0x3F,0x80,0x88` со значением 5000 нс. В hardware `StartAutomaticStages` retirement = `Now + ControlDuration(opcode)` → вход в вектор стоит 5000 нс | **расхождение ~7×** (50 тактов против 7; +4,3 мкс на экстракод) | `book/specs/БЭСМ6-ТО-IX-...md:1848-1858`; `src/Besm6.Runtime/Profiling/Besm6Timing.cs:19-20,38-42,118-123`; `src/Besm6.Runtime/Loading/HardwareSupervisorDefaults.cs:50-64`; `src/Besm6.Runtime/Modeling/HardwareProcessorModel.AutomaticExecution.cs:99-108` |
| Маршрутизация входа | 050–077 → адреса 00550–00577 (в реализации 0x140+opcode); длинные 0200/0210 → 0560/0561; M14 получает Aисп, №26 — следующий адрес | `SupervisorControl.EnterExtracode`: `0x140+opcode`, `0x80→0x170`, `0x88→0x171`; `ExtracodeInstructionExecutor` пишет M[14] | семантика совпадает; тайминг входа — 5 мкс | `book/specs/БЭСМ6-ТО-III.II-...md:524-532`; `book/specs/БЭСМ6-ТО-IX-...md:1860-1875`; `SupervisorControl.cs:185-202`; `ExtracodeInstructionExecutor.cs:19-48` |
| Длинные 0200/0210 (`E20/E21`) | В ТО-III.II/ТО-IX описаны как экстракоды 20/21, переходят на 560/561; ТО-IX §5.26 (OCR) «выполняются как экстракоды 060, 061»; `docs/besm6-sdd.md:530` — «Э20/Э21 = Э060/Э061» | `IsExtracode` включает `0x80/0x88` → 50 тактов/5 мкс; `HostedMathTiming` для них default 5 мкс; `ExtracodeHandler` E20/E21 — no-op true | тайминг обобщён, отдельной оценки нет; семантика no-op | `ExtracodeHandler.cs:121-124`; `ExtracodeId.cs`/`Extracode.cs`; `HostedOriginalTiming.cs:286-306` |
| Поведение в functional hosted | Hosted-сервис синхронен, `ExtracodeHandler.Latency` = 0 тиков; сама инструкция сдвигает `ModelTicks` на 1 тик (`FunctionalProcessorSimulation.Step`), т.е. 0,1 мкс при 10 МГц | `ExtracodeHandler.Handle` finally: `end-start` тиков; `FunctionalProcessorSimulation` +1 тик за завершённую инструкцию | соответствует документации модели, не книге | `docs/extracode-latency-model-time.md:11-24,35-55`; `ExtracodeHandler.cs:52-133`; `FunctionalProcessorSimulation.cs:176-215`; `ExtracodeLatencyTests.cs:59-73` |
| Поведение в functional guest (native supervisor) | Экстракод входит в гостевой вектор; устройство завершается через 20 тиков (`CompletionDelayTicks`); в `docs/extracode-latency-model-time.md` это 2,0 мкс при 10 МГц | `*70` → 0x178 и т. д.; `SupervisorIoController.CompletionDelayTicks=20`; тест проверяет 20 тиков | тики — не физическое время; но см. п. 7: hardware `ExchangeReadyNs=20 000` нс = 20 мкс (в 10 раз больше) | `ExtracodeLatencyTests.cs:22-57`; `docs/extracode-latency-model-time.md:35-55`; `SupervisorIoController.cs:57`; `HardwareSupervisorDefaults.cs:84-86` |

### 5.2. Математические экстракоды `*50..*57` (нулевой исполнительный адрес и алиасы)

Документировано (книга, §6): функции `√x, sin x, cos x, arctg x, arcsin x, ln x, e^x` — **55–90 мкс**, `[x]` — **25 мкс** (`book/fortran-1976/01-besm6.md:203-215`). В коде hosted `original` использует `HostedMathTiming.Nanoseconds` (`HostedOriginalTiming.cs:282-307`), затем `Service(duration > 5000 ? duration*MathFactor : duration)` (`:107-111`), а на выходе всё время умножается на `ModelTimeFactor` (`:40-41`). Дефолты: `MathFactor=1.769005`, `ModelTimeFactor=0.670839`, нетто для математики >5 мкс: **1,769005 × 0,670839 = 1,1867175**.

Отображение в коде (совпадает с алиасами reference-модели `HostedMathService.Operations.cs:13-101,106-165`, а не буквально только с §6 книги):
- `*50 0` → SQRT (0), `*50 1` → SIN, `*50 2` → COS, `*50 3` → ATAN, `*50 4` → ASIN, `*50 5` → LOG, `*50 6` → EXP, `*50 7` → FLOOR;
- `*51 0` → SIN, `*51 1` → COS; `*52 0` → COS; `*53 0` → ATAN; `*54 0` → ASIN; `*55 0` → LOG; `*56 0` → EXP; `*57 0` → FLOOR.

| Функция / опкод (алиасы) | Документировано (книга §6) | Hosted `original`, сырое (`MathFactor=1,tf=1`) | Hosted `original`, дефолт (×1,1867) | `max`/`virtual` CTIME и hardware default control | Совпадение / отклонение | Источник |
|---|---:|---:|---:|---:|---|---|
| Вход экстракода (отдельно) | 7 тактов УУ (0,7/0,77 мкс) | не выделен отдельно (сервис + fetch/overlap) | — | 50 тактов ×100 нс = **5 мкс** (5000 нс) | **расхождение ~7×** в hardware control | ТО-IX §3.55; `Besm6Timing.cs:19-20`; `HardwareSupervisorDefaults.cs:56-59` |
| SQRT `*50 0` | 55–90 мкс | **40 000 нс (40 мкс)** | 47,47 мкс | 5 мкс | сырое ниже диапазона на 15 мкс; калиброванное ниже 55 на 7,5 мкс | `HostedOriginalTiming.cs:299`; книга §6 |
| SIN `*51 0`, алиас `*50 1` | 55–90 мкс | **50 000 нс** | 59,34 мкс | 5 мкс | сырое ниже 55 на 5 мкс; калиброванное в диапазоне | `:300`; `HostedMathService.Operations.cs:112-116` |
| COS `*52 0`, алиасы `*51 1`, `*50 2` | 55–90 мкс | **50 000 нс** | 59,34 мкс | 5 мкс | то же, что SIN | `:300`; `HostedOriginalTimingTests.cs:142-145` |
| ATAN `*53 0`, алиас `*50 3` | 55–90 мкс | **80 000 нс** | 94,94 мкс | 5 мкс | сырое в диапазоне; калиброванное выше 90 на 4,9 мкс | `:301` |
| ASIN `*54 0`, алиас `*50 4` | 55–90 мкс | **120 000 нс** | 142,41 мкс | 5 мкс | сырое выше 90 на 30 мкс; калиброванное выше на 52,4 мкс | `:302` |
| LOG `*55 0`, алиас `*50 5` | 55–90 мкс | **80 000 нс** | 94,94 мкс | 5 мкс | сырое в диапазоне; калиброванное выше 90 | `:303` |
| EXP `*56 0`, алиас `*50 6` | 55–90 мкс | **60 000 нс** | 71,20 мкс | 5 мкс | сырое и калиброванное в диапазоне | `:304` |
| FLOOR `[x]`: `*57 0`, алиас `*50 7` | **25 мкс** | **5 000 нс (5 мкс)** | 3,35 мкс (MathFactor не применяется: `duration > 5000` ложно) | 5 мкс | **занижено в 5 раз** (сырое) / **в 7,5 раза** (калиброванное) | `:305`; `HostedStorageService.Files.cs:24-27`; `HostedOriginalTiming.cs:110` |
| Прочие E50-сервисы (014 parse, 017 format, 066 plotter page, 070xxx DATE/CTIME, и т. п.) | книга §6 не задаёт время; зависит от данных/ОС | **5 000 нс** (default) | 3,35 мкс | 5 мкс control (+ гостевой код в hardware) | не оценено; явное допущение 5 мкс | `HostedMathService.Operations.cs:44-99`; `HostedOriginalTiming.cs:305` |
| E57 и прочие нематематические сервисы, E60–E77, E20/E21 | книга §6/1A даёт мнемокоды, но не время (кроме FLOOR 25 мкс); зависит от ОС/УВУ/печати | **5 000 нс** (default) | 3,35 мкс | 5 мкс | нет отдельной модели; FLOOR ошибочен | `HostedOriginalTiming.cs:286-306`; `docs/original-timing.md:55-74` |

**Проверка микропрогонами hosted `original`** (программа `xta 20, <instr>` + `stop`, сырые коэффициенты=1): базовый `xta 20, vtm 0(0)` = **1375 нс**; с `*50 0` = 41 375 нс (разница ровно **40 000**); `*51 0`/`*52 0` = 51 375 (50 000); `*53 0`/`*55 0` = 81 375 (80 000); `*54 0` = 121 375 (120 000); `*56 0` = 61 375 (60 000); `*57 0`, `*73 0`, `*64 0` = 6 375 (5 000). Это полностью подтверждает таблицу `HostedMathTiming`. В `max`/`virtual` для программы `xta+*50+stop` `ModelCycles=54 = 2+50+2`, т. е. **все** экстракоды одинаково 50 тактов=5 мкс по 100 нс.

**Калибровка `original`:** `docs/original-timing.md:124-148` прямо указывает, что `ModelTimeFactor=0.670839` и `MathFactor=1.769005` подобраны по Whetstone 2017 (0.809 MWIPS / сумма N5+N8), это не независимая историческая валидация. Поэтому отклонения калиброванных значений от 55–90/25 мкс допустимы как свойство фита, но **сырые константы** и особенно FLOOR 5 мкс против 25 мкс — это выбор, не подтверждённый книгой.

**Классы нематематических экстракодов (все коды 050–077 по приложению 1A и §6 книги):**

| Код (восьм.) | Мнемоника/назначение по книге §6/1A | Документированное время | Что в коде (тайминг) | Статус |
|---:|---|---|---|---|
| 050–057 | FUN/математика: `√, sin, cos, arctg, arcsin, ln, e^x, [x]` (нулевой адрес) | 55–90 мкс; `[x]` 25 мкс | HostedMathTiming 40/50/50/80/120/80/60/5 мкс; max/virtual/hardware entry 5 мкс | частичное расхождение/калибровка |
| 050 (ненулевые адреса) | в реализации — сервисы E50 (parse/format/дата/CTIME и др.) | не документировано книгой §6 | 5 мкс (кроме алиасов 0..7) | допущение |
| 057 | в книге `[x]`; в коде также tape/file/mount сервисы | `[x]` 25 мкс; остальное нет | 5 мкс для всех | FLOOR занижен; tape/file не оценены |
| 060–063 | в книге перечислены `*60..*63` (в т.ч. `*63` — чтение памяти по физ. адресу) | не задано | 5 мкс generic; в hosted часть не реализована (`E60/E62` → false) | не оценено |
| 064 PRINT | печать (`PRINT`, `*64`) | не задано (зависит от АЦПУ/формата) | 5 мкс generic | не оценено |
| 065–067 | `*66 LIB`, `*67` и др. | не задано | 5 мкс generic; E65/E67 — системные сервисы | не оценено |
| 070–073 | `TAPE`/`DRUM`/`*71`..`*73` — обмен, терминал, системные | не задано (зависит от УВУ/ОС) | 5 мкс generic (в hardware + guest/OS) | не оценено |
| 074 SJ | конец задачи | не задано | 5 мкс generic; `ExtracodeHandler.E74` завершает (ProcessorException("")) | не оценено |
| 075 CTX | запись слова с контрольными разрядами | не задано | 5 мкс generic | не оценено |
| 076–077 | `*76`, `*77` (резерв/расширения) | не задано | 5 мкс generic | не оценено |
| 0200/0210 | длинные экстракоды 20/21 (в документации — через 560/561; «как 060/061») | не задано | 50 тактов/5 мкс generic; обработчики no-op | не оценено |

**Про «подмену суммарного времени»:** в `HostedOriginalTiming` сервисное время экстракода добавляется к календарю после `WaitForArithmetic()` и сбрасывает shadow-буферы (`HostedOriginalTiming.cs:107-111,247-256`), т.е. это не двойной счёт, а осознанная последовательная граница. В hardware `ControlDuration` 5000 нс добавляется к `Timeline.Now` на входе, а затем реальный гостевой обработчик исполняется отдельными инструкциями; таким образом для нативной ОС суммарное время экстракода = 5 мкс входа + время кода обработчика, и оно **не** равно ни 55–90 мкс книги, ни 7 тактам ТО-IX; это систематическая добавка +4,3 мкс к каждому вызову. В functional `ModelTicks` сервисный hosted-вызов стоит 0 дополнительных тиков, а вся инструкция — 1 тик; это другая модель, не связанная с микросекундами без явного масштаба `ModelTime`.

---

## 6. Hardware-модель и functional-модель: что именно моделируется

### 6.1. Hardware (`HardwareProcessorModel` + `HardwareSupervisorDefaults`)

- `ControlDuration(opcode)` — минимальная задержка выхода инструкции из УУ; в `HardwareSupervisorDefaults.Create/CreateNativeDubnaOs` строится из **legacy** `Besm6Timing.CyclesOf(opcode) * 100` нс (`HardwareSupervisorDefaults.cs:16-64`), включая numeric-ключи экстракодов `0x28..0x3F,0x80,0x88` = 50×100 = 5000 нс (`:54-59`). Исключений для 7 тактов ТО-IX нет.
- `ArithmeticDuration(opcode)` — для `CreateNativeDubnaOs` берётся из `BookTimingSpecification` **среднее** (или **максимум**, если среднего нет: ASX/ASN) в 110 нс (`HardwareSupervisorDefaults.cs:101-109`), кроме `Aax/Aox/Apx/Aux`, для которых действует `ArithmeticFixedCompletionTiming` (4 такта и 53 такта) с `ArithmeticCycleNs=100` нс (`HardwareSupervisorDefaults.cs:33,106`; `ArithmeticFixedCompletionTiming.cs:18-24`). `Aex` фактически 275 нс, т.к. `BookTimingSpecification` уже содержит Aex; `TryAdd(...,400)` (`HardwareSupervisorDefaults.cs:111-112`) мёртв.
- В `HardwareProcessorModel.AutomaticExecution.StartAutomaticStages` retirement планируется на `Now + ControlDuration(opcode)` (`:103`), переменная АУ привязывается к `ArithmeticDuration(opcode)` (`:105,121-125`), а `ArithmeticStageController` завершает операцию через `logicalCompletionDelay` после `StartPreparedOperation` (`ArithmeticStageController.cs:267-286`). Для деления есть отдельные события проверки делителя `2,5` и `3` такта (`ArithmeticUnitStages.cs:133-141`) и 42-итерационный цикл (`DivisionControl.cs`/`DivisionQuotientParts.cs`), что согласуется с ТО-IV §3.28/3.14.
- Память hardware: `MramReadTiming` — банк-цикл 2000 нс, чтение 900 нс (ТО-I §2.10/§5.2, ТО-IX §4.1) (`MramReadTiming.cs:13-21`); `WriteVisibilityNs=1500`, `BufferHitNs=100`, `Banking=logicalLowThreeBits` для dubna128k — явные выбранные приближения (`HardwareSupervisorDefaults.cs:27-31,67`), не из ТО. Для классического 32K — `documentedClassical` (младшие 3 бита). ТО-IX §4.2 даёт цикл БРЗ `0,33 мкс=330 нс`, т.е. 100 нс hardware и 220 нс hosted `original` — обе приближения/калибровки, не буквальные 330 нс.
- Устройства native OS: `TimerPeriodNs=12_400_000` (12,4 мс), `CardColumnNs=2_500_000` (2,5 мс на 2 колонки), `PrinterCharacterNs=1_400_000` (1,4 мс), `PrinterZeroNs=1_000_000` (1 мс), `SerialPeriodNs=3_333_000` (3,333 мс; 300 Гц), `ExchangeReadyNs=20_000` (20 мкс), `ConsoleReplyNs=20_000`, `ConsoleTypingNs=12_500_000`, `PrinterSlowStartNs=100_000_000`, `PrinterFastStartNs=1_000_000` (`HardwareSupervisorDefaults.cs:66-96`). По `reports/whetstone-hardware-os-evidence-2026-12-16.md:23-31,104-123`: АЦПУ 1,4/1,0 мс подтверждены ТО-IX §9.77; таймер 12,4 мс — эмпирическая калибровка (в ТО-IX есть 250 Гц/4 мс); карточный интервал 2,5 мс медленнее паспорта ВУ-700 (700 карт/мин ≈2,14 мс на пару колонок); serial 300 Гц при наличии в ТО-IX 250 Гц для телетайпного генератора — отдельная оговорка.

**Измерения hardware (Native OS Dubna defaults, один микропрогон, `Timeline.Now`):**

| Программа | Итог timeline, нс | Инструкций | Что видно |
|---|---:|---:|---|
| `stop, stop` | 1100 | 1 | fetch 900 + control Stop 200 (legacy 2 такта ×100) |
| `xta 214, stop` | 2100 | 2 | +1000 нс на чтение операнда/слот |
| `a+x 214, stop` | 3460 | 2 | АУ среднее 1210 нс + память/control |
| `a*x 214, stop` | 4230 | 2 | АУ среднее 1980 нс |
| `aax 214, stop` | 2650 | 2 | fixed 4×100=400 нс (не 440 по книге) |
| `apx 214, stop` | 7550 | 2 | fixed 53×100=5300 нс (не 5830) |
| `wtc 214, stop` | 2100 | 2 | legacy control 100 нс, книга 1430 нс |
| `*50 0, stop` (вектор 0x168 = stop) | 7000 | 2 | fetch 900 + control экстракода **5000** + fetch вектора 900 + stop 200 |
| `*57 0, stop` (вектор 0x16F = stop) | 7000 | 2 | то же, 5000 нс входа |
| `*73 0, stop` (вектор 0x17B = stop) | 7000 | 2 | то же; все классы экстракодов одинаковы |

Примечание: `a/x` в этом минимальном стенде без доп. инициализации дал `ProcessorException: Double interrupt` (побочный эффект окружения/арифметического проверки, не тайминга); длительность `ADivX` в конфиге — 5500 нс (среднее книги 50×110), и это подтверждается конфигурацией (`HardwareSupervisorDefaults.cs:101-109`).

### 6.2. Functional (hosted reference / supervisor)

- `FunctionalProcessorSimulation.Step`: одна завершённая инструкция = 1 тик `ModelTicks`; прерванные/не завершившиеся не считаются (`FunctionalProcessorSimulation.cs:176-215`). `ExtracodeHandler.Latency` измеряет только сервис вокруг `Handle` и даёт 0 тиков для синхронных hosted-экстракодов (`ExtracodeLatencyTests.cs:59-73`); при этом сама инструкция экстракода всё равно двигает `ModelTicks` на 1 тик через общий Step.
- Guest-путь native supervisor: экстракод входит в вектор 0x140+opcode (тест `*50` → 0x168), после чего исполняется код обработчика; устройство/обмен завершается через 20 тиков (`ExtracodeLatencyTests.cs:22-57`). В `docs/extracode-latency-model-time.md:35-55` 20 тиков при 10 МГц трактуются как 2,0 мкс; в hardware defaults то же событие обмена задано как **20 000 нс (20 мкс)** (`HardwareSupervisorDefaults.cs:38,84-86`), а `ConsoleReplyNs` — 20 000 нс против 700 нс в общем дефолте (`:39` vs `Create` `:34-46`). Это отдельная несогласованность масштаба между functional-тиками и hardware-наносекундами, которую стоит явно документировать/перепроверить при калибровке.
- `ExecutionLoop.ReadGuestTimeSeconds`: для `original` и `max` CTIME квантуется по 20 мс (`(Nanoseconds / 20_000_000) * 0.02` или `(TotalCycles / 200_000) * 0.02`), что соответствует документированному минимуму `STIME` 0,02 с (`book/fortran-1976/02-fortran-dubna.md`, `reports/whetstone-hardware-os-evidence-2026-12-16.md:109`); `modelCycles` в `original` — это **не** 100-нс счётчик исходной модели (`docs/original-timing.md:90-94`).

---

## 7. Сводная матрица «утверждение → документ → код → статус → источник»

| Утверждение / параметр | Документировано | В коде | Статус | Источник |
|---|---|---|---|---|
| Такт машины 10 МГц / 100 нс | ТО-II §1.1, §4.5; ТО-I | `ArithmeticCycleNs=100`; `Besm6Timing.NanosecondsPerCycle=100` | подтверждено | `БЭСМ6-ТО-II:51,307-311`; `БЭСМ6-ТО-I:444-456` |
| Такт таблиц команд 0,11 мкс | книга §4; ТО-IX §3.1 | `BookInstructionTiming.NanosecondsPerCycle=110` | подтверждено для книги; смешано с 100 нс в hardware | `01-besm6.md:161`; `БЭСМ6-ТО-IX:379` |
| Книжная таблица УУ/АУ (с.247–249) | приложение 1 | `BookTimingSpecification` все 47 опкодов (группы покрыты в таблице выше) | **точное совпадение** | `05-appendices.md:11-66`; `BookInstructionTiming.cs:28-61`; `HardwareTimingTests.cs:164-251` |
| Legacy-таблица `Besm6Timing` как «документированные такты» | Modern `book/03-instruction-set.md` §3.7 (не первоисточник) | 100 нс; A+X=2, A*X=7, A/X=12; все extracode=50 | расхождение с приложением 1; уже отмечено в `docs/besm6-machine.md` | `Besm6Timing.cs:38-115`; `docs/besm6-machine.md:411-435`; `OpcodeProfilerTests.cs:19-39` |
| Экстракод 050–077: УУ 7 тактов, АУ нет | ТО-IX §3.55 | 50 тактов ×100 = 5000 нс (`Besm6Timing.ExtracodeCycles=50`; `HardwareSupervisorDefaults.ControlDurations`) | **расхождение ~7×** | `БЭСМ6-ТО-IX:1848-1858`; `Besm6Timing.cs:19-20,40-42`; `HardwareSupervisorDefaults.cs:54-64` |
| Математические функции 55–90 мкс, `[x]` 25 мкс | книга §6 | hosted `original`: 40/50/50/80/120/80/60/5 мкс; max/virtual/hardware entry 5 мкс; калибровка 0,670839/1,769005 | сырые значения — допущения; FLOOR занижен; после калибровки часть вне диапазона | `01-besm6.md:211-215`; `HostedOriginalTiming.cs:107-111,282-307`; `docs/original-timing.md:55-74,124-148` |
| Все нематематические экстракоды — 5 мкс generic | не документировано (кроме FLOOR 25 мкс) | 5 мкс default; E57 floor тоже 5 мкс | отсутствует дифференцированная модель; FLOOR ошибка | `HostedOriginalTiming.cs:305`; `HostedStorageService.Files.cs:24-27` |
| Ветвления: 15/12 и 7/4 тактов | приложение 1 (без привязки к исходу) | max для взятой, min для невзятой; условие по R/A | допущение, задокументировано | `HostedOriginalTiming.cs:55-68,120-122`; `docs/original-timing.md:31-36` |
| ASN/ASX | 4/—/68 тактов | ASN `(4+|n|)*110`, ASX `68*110` в original; в hardware обе max 7480 | приближение/допущение | `HostedOriginalTiming.cs:129-135`; `HardwareSupervisorDefaults.cs:107-109` |
| Команды вне книги (`002,032,033,046,047,Stop,036`) | ТО-IX даёт УУ/АУ (002: 2;3/3/3; 033: 3;7/8/8; Stop: 7; 032 ВП:7) | fallback 2 такта×100=200 нс, АУ нет | расхождение/неполнота | `HostedOriginalTiming.cs:113-119`; `HardwareSupervisorDefaults.cs:50-64`; ТО-IX:1905,1998,2105,2153,2171-2201 |
| Буферный доступ / память | ТО-IX §4.1 2 мкс/0,9 мкс; §4.2 БРЗ 0,33 мкс | original: банк 2000/900, hit 220; hardware: 2000/900/1500, hit 100; functional иначе | частичное; 220/100/330 — разные оценки | `MramReadTiming.cs`; `HostedOriginalTiming.cs:153-234`; `HardwareSupervisorDefaults.cs:27-33`; ТО-IX:2207,2213 |
| Устройства native OS: АЦПУ 1,4/1,0 мс; таймер 12,4 мс; карта 2,5 мс; serial 3,333 мс | ТО-IX §9.77 (АЦПУ), §9.87 (250 Гц); ВУ-700 700 карт/мин | 1,4/1,0 мс; 12,4 мс; 2,5 мс; 3,333 мс | АЦПУ подтверждено; остальное калибровка/отклонение | `HardwareSupervisorDefaults.cs:66-96`; `reports/whetstone-hardware-os-evidence-2026-12-16.md:23-31,104-123` |
| Functional hosted latency 0 тиков; guest device 20 тиков | docs/extracode-latency-model-time | 0; 20 тиков=2 мкс (10 МГц) | соответствует functional-модели; но hardware exchange 20 мкс | `ExtracodeLatencyTests.cs:22-73`; `SupervisorIoController.cs:57`; `HardwareSupervisorDefaults.cs:84-86` |
| `Aex` fallback 400 нс | книги: AEX 2/2,5/3 такта = 220/275/330 | `ArithmeticDurations` уже содержит 275; `TryAdd(400)` не срабатывает | **мёртвый код/неверный комментарий** | `HardwareSupervisorDefaults.cs:111-112`; `BookInstructionTiming.cs:35` |

---

## 8. Результаты тестов и независимых проверок

### 8.1. Тесты (`Release`, `--no-build`, 2026-12-16)

| Набор | Результат | Длительность |
|---|---:|---:|
| `tests/Besm6.Runtime.Tests` (полный) | **1692 passed, 0 failed, 0 skipped** | 1 м 47 с |
| `tests/Besm6.Processor.Tests` (полный) | **1723 passed, 0 failed, 0 skipped** | 5 с |
| `tests/Besm6.Cli.Tests` (полный) | **55 passed, 0 failed, 0 skipped** | 5 с |
| `tests/Besm6.Architecture.Tests` | **42 passed** | 96 мс |
| `tests/Besm6.Assembler.Tests` | **31 passed** | 112 мс |
| `tests/Besm6.Jit.Tests` | **33 passed** | 394 мс |
| Целевой фильтр `ExtracodeLatencyTests|HardwareTimingTests|HostedOriginalTimingTests|HardwareSupervisorDefaultsTests|OpcodeProfilerTests|NativeOsHardwareExecutionTests` | **105 passed** | 1 с |

Команды:
```powershell
dotnet test tests/Besm6.Runtime.Tests/Besm6.Runtime.Tests.csproj -c Release --no-build --nologo -v q
dotnet test tests/Besm6.Processor.Tests/Besm6.Processor.Tests.csproj -c Release --no-build --nologo -v q
dotnet test tests/Besm6.Cli.Tests/Besm6.Cli.Tests.csproj -c Release --no-build --nologo -v q
```

Важно: существующие тесты не проверяют соответствие экстракодного тайминга книге/ТО-IX; наоборот, `HardwareSupervisorDefaultsTests.SupervisorHardwareDefaultsConfigureEveryExtracodeDuration` (`:13-34`) требует 50 тактов/5000 нс для всех экстракодов, а `OpcodeProfilerTests.CyclesOf_AnyExtracode_UsesExtracodeCost` (`:31-39`) — `ExtracodeCycles=50`. Поэтому после исправления эти тесты нужно будет обновить.

### 8.2. Hosted `original` микропрогоны (сырое время, нс)

| Программа | `ModelSeconds` ×1e9 (raw) | 20-мс `ModelCycles` | Примечание |
|---|---:|---:|---|
| `stop, stop` | 200 | 2 | fetch скрыт overlap 900 нс; fallback Stop 2×100 |
| `xta 20, stop` | 1375 | 4 | |
| `xta 20, vtm 0(0)` | 1375 | 5 | база для вычитания сервиса |
| `xta 20, a+x 20` | 2585 | 6 | АУ среднее 1210 + память/control |
| `xta 20, a*x 20` | 3355 | 11 | АУ среднее 1980 |
| `xta 20, a/x 20` | 6875 | 16 | АУ среднее 5500 |
| `xta 20, aax 20` | 1815 | 5 | АУ 440 (фикс. 4 такта×110) |
| `xta 20, atx 20` | 1925 | 6 | |
| `xta 20, *50 0` (SQRT) | 41 375 | 54 | +40 000 к базе |
| `xta 20, *50 1` / `*51 0` (SIN) | 51 375 | 54 | +50 000 |
| `xta 20, *52 0` (COS) | 51 375 | 54 | +50 000 |
| `xta 20, *53 0` / `*55 0` (ATAN/LOG) | 81 375 | 54 | +80 000 |
| `xta 20, *54 0` (ASIN) | 121 375 | 54 | +120 000 |
| `xta 20, *56 0` (EXP) | 61 375 | 54 | +60 000 |
| `xta 20, *57 0` (FLOOR) | 6 375 | 54 | +5 000 |
| `xta 20, *73 0` / `*64 0` (сервисы) | 6 375 | 54 | +5 000 |
| `xta 20, *50 0` (дефолтные коэффициенты) | 48 391 | 54 | `(1375+40000×1.769005)×0.670839` |
| `xta 20, *54 0` (дефолтные коэффициенты) | 143 329 | 54 | |
| `xta 20, *57 0` (дефолтные коэффициенты) | 4 277 | 54 | `(1375+5000)×0.670839` |

---

## 9. Рекомендации

1. **Разделить «вход экстракода» и «сервис экстракода».** Ввести отдельную константу входа по ТО-IX §3.55 — **7 тактов УУ** (0,7 мкс по 100 нс; при желании 0,77 мкс по 110 нс), а не 50 тактов. Обновить:
   - `Besm6Timing` (`ExtracodeCycles`/`CyclesOf` — либо явно `ExtracodeEntryCycles=7` и отдельную таблицу сервисов);
   - `HardwareSupervisorDefaults.ControlDurations` (numeric keys 0x28..0x3F,0x80,0x88 → 700/770 нс вместо 5000 нс);
   - `HardwareSupervisorDefaultsTests` и `OpcodeProfilerTests`, а также перекалибровать hardware native OS/Whetstone после изменения (потому что каждый вызов экстракода в ОС Дубна станет быстрее на ~4,3 мкс; это заметно повлияет на MWIPS и метки времени, их придётся заново сверить с эталоном).
2. **Привести `HostedMathTiming` к документированным значениям или явно отделить «историческую» таблицу от калибровочной.** Как минимум:
   - FLOOR `[x]` = **25 000 нс**, а не 5 000 (и решить, применять ли к нему `MathFactor` — сейчас условие `duration > 5000` его исключает; для 25 000 оно начнёт применяться, что надо осознанно зафиксировать);
   - SQRT 40 → в диапазоне 55–90 (например, 55–60); SIN/COS 50 → ≥55; ASIN 120 → ≤90; либо сохранить текущие константы, но явно писать «не соответствует книге 55–90/25; это предположения для фита Whetstone», как уже частично сделано в `docs/original-timing.md`.
   - Проверить, что `MathFactor` применяется к осмысленному набору функций (сейчас `>5000` — случайный порог, не выражающий класс).
3. **Дифференцировать нематематические экстракоды или задокументировать их единый тариф.** Сейчас E50 parse/format/CTIME, E64 print, E70/E71 I/O, E74 SJ, E75 CTX, E57 tape/file и длинные E20/E21 все стоят 5 мкс; для FLOOR это ошибка, для остальных — непроверенное допущение. Минимум — таблица классов в `docs/original-timing.md` с явным «не оценивалось» и отказ от утверждения, что 5 мкс — стоимость «сервиса»; для печати/обмена учитывать device timing или явно исключить их из CPU-модели.
4. **Устранить смешение 100/110 нс внутри hardware.** В `HardwareSupervisorDefaults` control-длительности берутся из legacy 100-нс таблицы, переменные АУ — из книги 110 нс, фиксированные — из 100-нс цикла. Нужно либо единое решение (например, все компоненты по книге в 110 нс с оговоркой, что это не физический такт ТО; либо пересчёт книги в 100 нс с явным коэффициентом 110/100 и фиксацией в docs), либо отдельные поля «book-такты»/«физ. нс» без смешения. Заменить legacy-таблицу control-длительностей на книжные УУ-значения (или явно назвать её legacy-приближением и не использовать в hardware native OS).
5. **Исправить мелкий баг с `Aex`:** убрать мёртвый `durations.TryAdd(nameof(Opcode.Aex), 400)` и неверный комментарий (`HardwareSupervisorDefaults.cs:111-112`); фактическое значение 275 нс уже приходит из книги. Если 400 нс было осознанным выбором, задать его явно после цикла, но тогда это надо обосновать, т.к. книга даёт 2,5 такта = 275 нс.
6. **Добавить недостающие команды по ТО-IX или явно пометить fallback:** `002` (УУ 2, АУ 3/3/3), `033` ОВУ (УУ 3, АУ 7/8/8), `Stop` (УУ 7), `032` ВП (УУ 7) — сейчас все получают 200 нс legacy-fallback; как минимум документировать это в `docs/besm6-machine.md`/`docs/original-timing.md`.
7. **Согласовать/документировать память и устройства:** `original` hit 220 нс, hardware hit 100 нс против ТО-IX 0,33 мкс; functional exchange 20 тиков = 2 мкс против hardware `ExchangeReadyNs=20 000` нс = 20 мкс. Если 20 мкс — намеренная калибровка по транскрипту, назвать это явно рядом с `20 ticks = 2 µs`, иначе это выглядит как ошибка масштаба в 10 раз.
8. **Добавить регрессионные тесты на первоисточник:** тест «вход экстракода = 7 тактов УО по ТО-IX», тест «FLOOR = 25 мкс по книге», тест «`Aex` = 275 нс из книги, а не 400», тест на отсутствие смешения шкал в `HardwareSupervisorDefaults` (например, проверить, что все control-длительности соответствуют выбранной книжной таблице, а не legacy `Besm6Timing`).

Примечание: патчи в product-код не вносились (по условию — только отчёт и рекомендации). Предлагаемые изменения требуют отдельного согласования и перекалибровки эталонных прогонов Whetstone/native OS.

---

## 10. Список ключевых файлов/строк для быстрой проверки

- `src/Besm6.Runtime/Timing/Specifications/BookInstructionTiming.cs:16-64` — 110 нс, точная таблица книги, среднее `halfCycles*55`
- `src/Besm6.Runtime/Profiling/Besm6Timing.cs:14-123` — 100 нс, `ExtracodeCycles=50`, legacy-таблица, `IsExtracode`
- `src/Besm6.Runtime/Timing/HostedOriginalTiming.cs:40-53,70-139,150-307` — hosted `original`, math-таблица, коэффициенты, память
- `src/Besm6.Runtime/Loading/HardwareSupervisorDefaults.cs:25-114` — hardware defaults, 5000 нс экстракоды, книжные средние АУ, 100-нс фиксированные, мёртвый Aex fallback
- `src/Besm6.Runtime/Modeling/HardwareExecutionConfiguration.cs:46-50` и `HardwareProcessorModel.AutomaticExecution.cs:95-136` — расчёт длительностей/retirement
- `src/Besm6.Runtime/Timing/Arithmetic/ArithmeticFixedCompletionTiming.cs:6-25` — фиксированные 4/53 такта
- `src/Besm6.Runtime/Timing/Arithmetic/ArithmeticStageController.cs:93-115,256-289` — привязка/завершение АУ
- `src/Besm6.Runtime/Extracodes/HostedMathService.Operations.cs:8-165` — фактические E50..E56 и алиасы
- `src/Besm6.Runtime/Extracodes/HostedStorageService.Files.cs:9-49` — E57/FLOOR
- `src/Besm6.Runtime/Execution/ExecutionLoop.cs:93-103,131-147` — CTIME 20 мс, выбор `original`
- `tests/Besm6.Runtime.Tests/ExtracodeLatencyTests.cs:22-148` — functional latencies
- `tests/Besm6.Runtime.Tests/HardwareTimingTests.cs:164-264` — независимые ns-векторы по книге
- `tests/Besm6.Runtime.Tests/HostedOriginalTimingTests.cs:140-192` — math aliases и калибровки
- `tests/Besm6.Runtime.Tests/HardwareSupervisorDefaultsTests.cs:13-34` — тест фиксирует 50 тактов для экстракодов
- `book/specs/БЭСМ6-ТО-IX-описание-системы-команд.md:1848-1858` — 7 тактов в УУ для 050–077
- `book/fortran-1976/01-besm6.md:161,203-215` — 0,11 мкс; 55–90/25 мкс
- `book/fortran-1976/05-appendices.md:11-66` — таблица времени команд
- `docs/original-timing.md:10-74,124-148` — допущения/калибровка original
- `docs/extracode-latency-model-time.md:11-55` — functional timing и 20 тиков
- `reports/whetstone-hardware-os-evidence-2026-12-16.md:23-31,104-134` — калибровки native OS и 100/110 нс
- `reports/hosted-supervisor-verification.md:99-105` — история 5000 нс для hardware-экстракодов

---

## 11. Статус исправлений (2026-12-16)

Рекомендации §9 внедрены в рабочем дереве; пользовательские `docs/*.pdf`/`*.pptx`
и канонические образы `C:\projects\os-dubna\BUILD\data\base` не изменялись.

1. **Вход экстракода отделён от сервиса.** Добавлен `ToIxTimingSpecification`
   (`src/Besm6.Runtime/Timing/Specifications/ToIxInstructionTiming.cs`), где
   зафиксирован вход по ТО-IX §3.55 — **7 тактов УУ**, без АУ. В
   `Besm6Timing` введён `ExtracodeEntryCycles = 7` (совместимый псевдоним
   `ExtracodeCycles`), `CyclesOf` для 050–077 и длинных 0200/0210 возвращает 7.
   В `HardwareSupervisorDefaults` числовые ключи экстракодов теперь **770 нс**
   (7 × 110 нс единой книжной шкалы).
2. **Устранено смешение 100/110 нс в hardware default.** `HardwareSupervisorDefaults`
   использует единый `ArithmeticCycleNs = BookTimingSpecification.NanosecondsPerCycle`
   (110 нс): control-длительности берутся из приложения 1 (старшая из двух
   альтернатив ветвлений), АУ — средние/максимумы книги, фиксированные
   Aax/Aox = 4 × 110 = 440 нс и Apx/Aux = 53 × 110 = 5830 нс. Legacy-таблица
   `Besm6Timing` больше не формирует аппаратные control-длительности.
3. **Добавлены отсутствующие в книге команды по ТО-IX.** 002 (`Mod`) — УУ 2,
   АУ 3/3/3; 032/033 (`Ext`/`Op33`, ОВУ) — УУ 3, АУ 7/8/8; `Stop` — УУ 7;
   036 (`Op36`) — как 034 (ПИО), УУ 7/4. Для 046/047, время которых не задано
   ни книгой, ни ТО-IX, оставлен и явно помечен fallback 2 такта (220 нс на
   шкале 110 нс). Те же значения учтены в legacy-модели для 002/032/033/Stop/036.
4. **Исправлен `HostedOriginalTiming`/`HostedMathTiming`.**
   - `*57 0` и `*50 7` (FLOOR) теперь возвращают документированные **25 000 нс**
     вместо 5 000 нс;
   - `MathFactor` применяется по явному классу трансцендентных функций
     SQRT/SIN/COS/ATAN/ASIN/LOG/EXP, а не по случайному порогу `> 5 мкс`;
     FLOOR и нематематические сервисы его не получают;
   - сырые значения SQRT 40, SIN/COS 50, ATAN 80, ASIN 120, LOG 80, EXP 60 мкс
     явно задокументированы как калибровочные допущения (часть вне книги
     55–90 мкс), а не исторические значения; общий тариф 5 мкс для прочих
     hosted-сервисов помечен как неоценённый;
   - fallback команд вне книги переведён на явные значения ТО-IX по той же
     шкале 110 нс; для 046/047/неизвестных — явные 2 такта (220 нс).
5. **Удалён мёртвый `Aex = 400`.** `Aex` приходит из книги (2,5 такта = 275 нс);
   тест проверяет 275 нс и отсутствие подмены.
6. **Документация:** обновлены `docs/original-timing.md`,
   `docs/besm6-machine.md`, `docs/modes-and-media.md`,
   `docs/extracode-latency-model-time.md`; явно разведены:
   - книжная шкала 110 нс против физического такта ТО-II 100 нс;
   - hosted `original` 220 нс / hardware 100 нс / ТО-IX БРЗ 330 нс;
   - functional 20 тиков = 2,0 мкс (10 МГц) против аппаратной калибровки
     `ExchangeReadyNs`/`ConsoleReplyNs = 20 000` нс (20 мкс).
7. **Регрессионные тесты:** добавлены проверки входа экстракода = 7 тактов
   (включая 770 нс в hardware defaults и 3340 нс для микропрогона
   `*70; stop`), FLOOR = 25 мкс без MathFactor, `Aex` = 275 нс, отсутствия
   смешения шкал в `HardwareSupervisorDefaults`, TO-IX fallback в hosted
   `original` и явных значений legacy-таблицы. Обновлены тесты, ранее
   фиксировавшие 50 тактов/5000 нс и Stop = 2 такта.

### 11.1. Проверки после исправлений

- `Besm6.Runtime.Tests`: **1697 passed, 0 failed, 0 skipped** (финальный полный прогон после `ca80260`).
- `Besm6.Processor.Tests`: **1723 passed, 0 failed, 0 skipped**.
- `Besm6.Cli.Tests`: **55 passed, 0 failed, 0 skipped**.
- `Besm6.Architecture.Tests`: **42 passed**; `Besm6.Assembler.Tests`: **31 passed**;
  `Besm6.Jit.Tests`: **33 passed**.
- Дополнительно: `Besm6.AspNetCore.Web.Tests` **70 passed**,
  `Besm6.Tui.Tests` **44 passed**, `Besm6.Android.Tests` **11 passed**,
  `Besm6.Integration.Tests` **33 passed / 395 skipped**,
  `Besm6.BitVisualizer.Tests` **57 passed**, WinForms **19 passed**;
  Python `tools/tests` **89 passed**. Полный `dotnet test Besm6.sln -c Release
  --no-build`: 0 failed. Целевой timing-фильтр (включая Native OS hardware):
  **109 passed**.
- Сборка `Besm6.sln` Release: 0 warnings, 0 errors.

### 11.2. Влияние на эталонные прогоны

Исправление меняет аппаратный таймлайн native OS (единая книжная шкала УУ/АУ
110 нс и вход экстракода 7 тактов). Полный native OS Dubna Hardware Whetstone
повторён (интерпретатор и opt-in JIT), результаты подробно приведены в
`reports/whetstone-hardware-os-evidence-2026-12-16.md` §2.4:

| Метрика | Эталон | JIT |
|---|---:|---:|
| instructions | 238 147 315 | 238 147 315 |
| hardwareNanoseconds | 503 645 522 580 | 503 645 522 580 |
| memorySha256 | `A184EC0F...4E0AAC` | совпадает |
| GUEST CPU SECONDS | 78.8617 | 78.8617 |
| GUEST MWIPS | 1.014435 | 1.014435 |
| GUEST MFLOPS | 0.413090 | 0.413090 |
| BAD CONTROL VALUES / ALL 8 MATCH | 0 / YES | 0 / YES |

Относительно прежнего прогона (§2) счётное время выросло с 60.7850 до
78.8617 с, MWIPS снизился с 1.316114 до 1.014435: на единой книжной шкале
УУ/АУ инструкции в среднем дороже прежней смешанной legacy-модели, хотя вход
экстракода подешевел с 5000 до 770 нс. JIT и интерпретатор совпали побитово по
состоянию, памяти, выводу и таймлайну. Повторные MPMFLOPS/MemSpeed/Dhrystone
native Hardware+OS прогоны и их JIT-пары приведены в
`reports/hardware-os-benchmarks-2026-12-16.md`.
