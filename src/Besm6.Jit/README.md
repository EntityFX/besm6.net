# Besm6.Jit — opt-in side JIT infrastructure

Статус: **экспериментальный opt-in боковой проект**. По умолчанию он выключен:
`Processor.GuestJitHook == null`, интерпретатор остаётся основным и эталонным путём.
JIT включается только явно (`JitProcessorHook.Attach`, Web-флаг `jit`,
`WhetstoneJitProbe --jit`); любая неподдерживаемая инструкция, профиль или
чувствительная к таймингу граница означает безопасный возврат к эталонному
исполнителю.

## Поддержанные режимы

| Режим | JIT-исполнение | Примечание |
|---|---|---|
| Hosted Dubna, `CoreMemory` (`max`/`virtual`) | да | основной быстрый путь |
| Hosted Dubna, `CoreMemory`, `original` без покадрового таймера | да | при подключённом `HostedOriginalTiming`/наблюдателях — прозрачный fallback |
| Functional `BufferedMemoryBackend` (hosted compatibility и strict) | да | BRZ/BRS, control bits, pending writes, self-modification |
| Mapped memory, mathematical | да | RP/RZ, protection/control, panel, BRZ/BRS, prefetch |
| Supervisor/functional mapped, native | да в mathematical mode | privileged/extracode/interrupt/fault/pending IRQ границы идут через Step |
| Hosted supervisor services | да для ordinary math instructions | публикация BRZ-команд перед fetch сохранена; extracode/STOP обслуживает bridge |
| Native OS Dubna Hardware (`HardwareProcessorModel`) | да (opt-in, transactional fast path) | JIT-блок исполняется над `HardwareJitMemory` с аналитическим hardware-таймингом; state/таймлайн/буферы/MRAM-банки коммитятся только при успехе, иначе откат и эталонный `AdvanceAutomaticTo` |

### Что именно сохраняется

- **Семантика блоков**: `JitIlEmitter` + `JitRuntime` используют общие
  `AdditiveOperations`/`MultiplicativeOperations`/`LogicalArithmeticOperations`,
  C-модификацию адреса, стековую коррекцию, режимы `R`, `STOP`, самозапись и
  memory-watchpoint'ы. `ADivX` использует оптимизированный 42-шаговый `AuDivide`.
- **Память**: для `CoreMemory` оставлен прямой fast-path. Для buffered/mapped
  добавлены адаптеры `BufferedMemoryJitMemory` / `MappedMemoryJitMemory`:
  - инструкции декодируются и проверяются по side-effect-free peek источника
    команд (`ReadInstruction`), а при исполнении каждая инструкция заново
    выполняет реальный `FetchInstruction` + `PrefetchInstruction` (контроль,
    protection, admission, LRU буферов, faults);
  - operand load/store идут через реальные `Read`/`Write` backend'а (BRZ/BRS,
    control bits, mapping, panel, protection);
  - для профилей без `CoreMemory.WriteObserver` блоки валидируются по
    FNV-1a fingerprint при входе, что ловит внешние/гостевые изменения кода;
  - в hosted supervisor bridge перед fetch сохранена публикация pending BRZ
    команды через `StoreCommand`.
- **Supervisor**: hook исполняет блоки только в `SupervisorMode.Mathematical`;
  на каждой инструкции вызывается `CompletedInstruction` (watch-задержка),
  обрабатываются instruction/operand watchpoints, protection/control/arithmetic
  faults переводятся в supervisor interrupt entry с точными prefix-счётчиками,
  а внешние/периферийные прерывания, privileged/extracode команды и `STOP`
  возвращаются на Step-путь без потери pending semantics.
- **Idle-skip и события**: при `EnableDubnaIdleSkip` и в privileged-режиме
  functional supervisor блоки не обходят `FunctionalProcessorSimulation.Step`,
  поэтому idle-skip, scheduler events, тики и внешние прерывания совпадают с
  интерпретатором. В hosted bridge JIT-батч ограничен следующим событием и
  `InstructionLimit`.
- **Учёт**: `ProcessorInstructionAccounting` обновляется по фактическому
  префиксу; при supervisor fault prefix учитывается без завершения упавшей
  инструкции, в functional supervisor учитываются попытки (`FailedStepAttempts`),
  чтобы `RunInstructions` с лимитом попыток вёл себя как Step-путь.
- **Hardware fast path**: `HardwareProcessorModel.TryExecuteJitBlock` исполняет
  компилированный блок только в CPU-only окне до следующего внешнего события
  календаря, при persistent mapped BRZ/BRS, отсутствии trace/watch/accounting,
  незавершённых controller/port запросов и `STOP`/privileged-special команд.
  `HardwareJitMemory` заново считает fetch (`BufferHit` или MRAM-банк),
  control duration, чтение операнда АУ (`+1.5` цикла), `SPOP→IZOP`/arithmetic
  duration, одну или две передачи данных и публикацию BRZ с `writeVisibility`,
  накапливая записи в overlay. На успехе обновляются `Processor`, `Timeline.Now`,
  счётчики/`IssuedInstructions`/`CompletedInstructions`, банки MRAM и BRZ/BRS;
  на любом исключении восстанавливаются снимки буферов/банков и эталонный путь
  исполняет инструкцию с тем же временем и состоянием. `CompletedInstruction`
  supervisor вызывается только после коммита; границы прерываний, таймеров,
  idle-skip и pending-interrupt semantics остаются общими с эталонным циклом.
- **Fallback-only**: при `GuestJitHook == null` горячий путь интерпретатора не
  меняется; при ошибке backend'а/неподдерживаемой форме hook возвращает 0 и
  вызывающий код исполняет эталонную инструкцию.

## Архитектура

- **Контракт памяти** — `IJitMemory : IMemory` с дополнительными членами
  `ReadInstruction`, `FetchInstructionForJit`, `PrefetchInstruction`,
  `RequiresExplicitInstructionFetch`, `RequiresInstructionCompletionNotification`,
  `SupportsNativeStop`, `RequiresFingerprintValidation`.
- **Состояние** — `JitExecutionContext`: архитектурные поля, `RawInstruction`,
  `CompletedInstructionsInBlock`, `InstructionStarted`, `CodeModified`,
  `InstructionCompleted`, снимок active memory-watch.
- **Построитель/кэш** — `JitBlockBuilder`, `JitBlockCache`: прямолинейные блоки
  до терминатора/неподдерживаемой инструкции/лимита, FNV-1a fingerprint,
  инвалидация по записи, fallback-планы, trusted-negative кэш для plain Core.
- **Backend/эмиттер** — `JitIlEmitter` + `DynamicMethodEmitter` +
  `ReflectionEmitBackend` (runtime-only `AssemblyBuilder` с
  `AggressiveOptimization`). Для explicit-fetch профилей PC/right-half
  обновляются на каждой инструкции, чтобы fault'ы и supervisor return-words
  видели точное состояние; добавлены per-instruction fetch и completion
  callbacks.
- **Интеграция** — `JitProcessorHook` (`IGuestJitHook`) подключается к
  `Processor.GuestJitHook`; используется из
  `InstructionExecutor.ExecuteUnobservedBlock`, а для hosted supervisor bridge —
  через `FunctionalProcessorSimulation.TryExecuteHostedJitBatch`.

## Whetstone probe

`tools/WhetstoneJitProbe`:
- без `--jit` — интерпретаторный прогон с JSON-статистикой;
- с `--jit` — подключает `JitProcessorHook` (по умолчанию `--threshold 8192`,
  `--max-block 64`);
- `--machine-model dubna|buffered|supervisor-functional|hardware` (или
  `--buffered`, `--supervisor-functional`) выбирает профиль памяти/машины;
  `hardware` запускает native OS Dubna Hardware card job с Whetstone-колодой
  (копии канонических медиа во временном каталоге, без изменения оригиналов).

### Замеры (Release, `--speed max --limit 0`, 105 244 041 инструкция)

Hosted Dubna, plain `CoreMemory` (3 interleaved-раунда, одна сессия):

| Режим | Медиана wall, с | Медиана stats, с | Медиана host MIPS |
|---|---:|---:|---:|
| Интерпретатор | 10.15 | 10.09 | 10.43 |
| JIT | 2.61 | 2.57 | 41.03 |

Buffered memory (hosted compatibility), полный прогон:

| Режим | wall, с | stats, с | host MIPS | JIT share |
|---|---:|---:|---:|---:|
| Интерпретатор | 14.57 | 14.52 | 7.25 | — |
| JIT | 8.05 | 8.01 | 13.14 | 82.7% |

Supervisor-functional (hosted supervisor, mapped memory), первые 1 000 000
инструкций (проверка совместимости/масштаба, не полный прогон):

| Режим | stats, с | host MIPS | инструкций | JIT instructions |
|---|---:|---:|---:|---:|
| Интерпретатор | 0.79 | 1.27 | 1 000 000 | — |
| JIT | ~0.75–0.85 | ~1.2–1.3 | 1 000 000 | 82 746 |

Для hosted Dubna и buffered полный вывод, `memorySha256`
(`71D6A1C3...AFDE014`) и SHA-256 гостевого вывода
(`915A4DB5...F36E1AD`) совпадают с интерпретатором. Для
supervisor-functional на 1M инструкций совпадают `instructions`,
`memorySha256` (`2C4FAE8E...`) и финальный `K`.

Hardware-режим (native OS Dubna, `executionModel=hardware`, `speed=max`):

- Synthetic differential-тесты (`HardwareJitIntegrationTests`) сверяют точные
  `HardwareTimeline.Now`, `ProcessorSnapshot`, supervisor snapshot, физическую
  память, BRZ/BRS и счётчики для 40 ordinary/data/arithmetic/control опкодов,
  многоинструкционного цикла (48 инструкций, `JitInstructionsExecuted == 48`),
  внешнего события календаря, timer/external interrupt с входом в вектор и
  memory-control fault fallback.
- Native OS Dubna Hardware card job (`hello`) с hook: `HELLO FROM OS DUBNA`,
  `CardJobCompleted=true`, `W23`/`040489D`, drum/printer I/O и hardware timeline
  совпадают с эталоном; `HookCalls > 0`, `JitBlocksExecuted > 0`,
  `JitInstructionsExecuted > 0`. В текущем прогоне тест занимает ~22 с против
  ~41 с у эталонного hardware-пути до этой задачи (те же `FastOptions`).
- Whetstone Hardware, репрезентативный фрагмент 30 000 000 инструкций
  (`--machine-model hardware --limit 30000000 --speed max --jit --threshold 4096`):
  совпадают `instructions=30527555`, `hardwareNanoseconds=111259142495`,
  финальные `K/A/Y/R/M`, `memorySha256` и вывод; wall 42.8 с против 51.7 с у
  интерпретатора (`hostMips 0.713` против `0.590`), JIT share 43.3%
  (`13 217 202` инструкции). Полный 237M-прогон Whetstone Hardware (~7 мин у
  эталона) не повторялся; для проверки использован фрагмент.

## Тесты

```powershell
dotnet build Besm6.sln -c Release --nologo
dotnet test Besm6.sln -c Release --no-build --nologo --verbosity minimal
```

- `tests/Besm6.Jit.Tests` — 33 дифференциальных/интеграционных теста базового
  JIT (включая случайные `ADivX`-операнды и watchpoint abort).
- `tests/Besm6.Runtime.Tests/JitModesIntegrationTests.cs` — интеграционные
  differential-тесты: hosted Dubna (`original/max/virtual`), buffered hosted и
  strict, mapped mathematical (remap, protection/control fault, watchpoint),
  supervisor mapped (loop/accounting, fault prefix, arithmetic fault,
  consecutive double interrupt, external interrupt, instruction watch),
  hosted supervisor (публикация сгенерированной команды), functional и hardware
  idle-skip/timeline, а также native OS Dubna Hardware hello card job с
  подключённым hook.
- `tests/Besm6.Runtime.Tests/HardwareJitIntegrationTests.cs` — hardware JIT
  differential-тесты: поопкодное совпадение тайминга/состояния, блоковый цикл,
  внешнее событие, timer interrupt/vector и fault fallback.
- `tests/Besm6.AspNetCore.Web.Tests/WorkerTests.cs` — Web-валидация JIT для
  buffered и supervisor-functional Full-запусков.
