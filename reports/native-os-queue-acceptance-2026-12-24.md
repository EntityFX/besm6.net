# Приёмка живой очереди native OS Dubna / DISPAK и CLI JIT (2026-12-24)

## Hardware-очередь (несколько заданий на одной загрузке ОС)

| ОС | Задания | Режим | Скорость | Инструкций | Wall, с | Итог |
|---|---|---|---:|---:|---:|---|
| OS Dubna | 2 × `examples/decks/hello.dub` (card) | hardware | max | 26 827 275 | 46.4 | 2/2 completed, один `ПЛАНИРОВЩИК`, без reboot |
| DISPAK | 2 × `examples/decks/hello.dub` (paper tape) | hardware | max | 47 903 026 | 80.5 | 2/2 completed, один `W23`, без reboot |

CLI-команды:

```powershell
besm6 launch --preset os-dubna --job examples/decks/hello.dub --job examples/decks/hello.dub --execution hardware --speed max --limit 500000000
besm6 launch --preset dispak   --job examples/decks/hello.dub --job examples/decks/hello.dub --execution hardware --speed max --limit 500000000
```

Постоянные тесты (`tests/Besm6.Runtime.Tests/NativeOsQueueTests.cs`):

- `DubnaHardwarePrequeuedCardJobsRunSequentiallyOnOneBoot` — PASS (49 с);
- `DispakHardwarePrequeuedTapeJobsRunSequentiallyOnOneBoot` — PASS (82 с).

## Скорость `original`

| ОС | Задания | Режим | Скорость | Инструкций | Wall, с | Итог |
|---|---|---|---:|---:|---:|---|
| OS Dubna | 2 × `hello.dub` | functional | original | 26 527 275 | 5.9 | 2/2 completed |
| DISPAK | 2 × `hello.dub` | functional | original | 44 503 026 | 10.6 | 2/2 completed |

Постоянные тесты:

- `DubnaOriginalTempoPrequeuedCardJobsRunSequentiallyOnOneBoot` — PASS;
- `DispakOriginalTempoPrequeuedTapeJobsRunSequentiallyOnOneBoot` — PASS.

## Очередь Worker до `start` и live-пути UI

`WorkerSession` больше не отклоняет `enqueueJobs` до `start` с `SessionNotStarted`:
задания принимаются в координатор как pre-start очередь, а при старте native OS
сохраняются в новом координаторе и затем штатно диспатчатся после загрузки ОС
(`WorkerSession.StartAsync` + `IsNativeOsStartAsync`). Старт не-native сессии с
pending-очередью отклоняется явной ошибкой. Обновлены тесты
`CoordinatorWorkerSessionTests` и `TuiLaunchAndQueueTests`
(`EnqueueLiveJobs_BeforeNativeOsStart_QueuesPendingJob`).

- TUI e2e: `TuiLiveOsTests.LiveOs_PreStartQueueIsDispatchedAfterNativeOsStart`
  — PASS: задание, поставленное до `StartAsync`, выполняется после загрузки ОС
  на том же `ПЛАНИРОВЩИК` (без reboot).
- Web UI e2e: `Besm6.Web.UiChecks` `os-live-queue-while-running` — PASS:
  во время `Running` в очередь добавляется второе задание; оба `hello.dub`
  выполняются, `ПЛАНИРОВЩИК`/`W23` встречаются по одному разу (без reboot).

## `DrainingOutput` в runtime-адаптере Worker

`WorkerOutputBuffer.PendingCharacters` показывает объём ещё не отправленного
хосту output. `SyncNativeOsRuntimeJobs` теперь отдаёт `JobStatus.DrainingOutput`
для завершившегося задания, пока буфер вывода не опустошён, и переводит задание
в `Succeeded` после `FlushAsync` (явный flush добавлен в `RunNativeOsQueueAsync`
после `RunNativeOsBoot`). Проверка состояния — в
`tests/Besm6.Session.Tests/CoordinatorControlTests.cs` (маппинг координатора).

## CLI `--jit`

Добавлен явный флаг `--jit` для `besm6 launch` и `besm6 run`:

- `launch --explain --jit` показывает `JIT: True` и `jit=CallOverride`;
- `launch --preset os-dubna --job examples/dhrystone-os.dub --execution hardware --speed max --jit`
  — `ALL 18 CONTROL VALUES MATCH`, `DHRYSTONE GUEST CPU SECONDS: 6.1367`,
  `DHRYSTONE GUEST DMIPS: 0.463731` (совпадает с матрицей);
- `run examples/dhrystone-forex.dub --jit --speed max --limit 200000000 --guest-clock --stats`
  — `GUEST DMIPS: 2.684679`.

Тест: `LaunchCliTests.LaunchExplain_WithJit_ReportsCallOverride` — PASS.

## Полный прогон решения

`dotnet test Besm6.sln -c Release --no-build` одним процессом — **Exit=0**:
- Assembler 31/31, Architecture 42/42, BitVisualizer 57/57 (+ WinForms 19/19),
  Processor 1723/1723, Cli 64/64, Jit 33/33, Session 71/71,
  Integration 33 passed / 395 skipped, Android 41 passed / 2 skipped,
  TUI 49/49 (после добавления pre-start теста — TUI 50/50), Web 104/104,
  Runtime 1722/1722; итого **3989 passed / 397 skipped**.
- `dotnet build Besm6.sln -c Release` — 0 warnings / 0 errors.
