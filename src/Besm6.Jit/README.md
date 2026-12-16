# Besm6.Jit — opt-in side JIT infrastructure

Подробное описание устройства: [Устройство JIT БЭСМ-6](../../docs/besm6-jit.md).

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
| Native OS Dubna Hardware (`HardwareProcessorModel`) | да (opt-in, transactional fast path) | цепочка блоков до 128 исполняется над `HardwareJitMemory` с аналитическим hardware-таймингом; state/таймлайн/буферы/MRAM-банки/special-регистры коммитятся только при успехе, иначе полный откат и эталонный `AdvanceAutomaticTo` |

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
- **Hardware fast path**: `HardwareProcessorModel.TryExecuteJitBlock` запускает
  `JitProcessorHook.TryExecuteHardwareChain`, которая в одной hardware-транзакции
  исполняет до 128 последовательных блоков (скомпилированных или decoded
  fallback-планов) в CPU-only окне до следующего внешнего события календаря.
  `HardwareJitMemory` заново считает fetch (`BufferHit` или MRAM-банк), control
  duration, чтение операнда АУ (`+1.5` цикла), `SPOP→IZOP`/arithmetic duration,
  одну или две передачи данных и публикацию BRZ с `writeVisibility`, накапливая
  записи в overlay. Перед каждой цепочкой снимаются только изменяемые части:
  состояние CPU в `JitExecutionContext`, адресные буферы (`AddressBuffer`),
  доступность MRAM-банков и supervisor special-регистры (23/26/27). На успехе
  обновляются `Processor`, `Timeline.Now`, счётчики/`IssuedInstructions`/
  `CompletedInstructions`, банки MRAM и BRZ/BRS; на любом исключении/abort
  транзакция откатывается целиком, а эталонный путь исполняет инструкции с тем же
  временем и состоянием. При exception/abort включается cooldown на 256
  одноблочных цепочек, чтобы не повторять дорогие fault-откаты.
- **Supervisor special-модификаторы**: в privileged-режиме JIT поддерживает
  `Ati`/`Ita`/`Mtj`/`JPlusM`/`Sti`/`Its` для регистров `<16` и обращений к
  специальным модификаторам 16 (`C`), 17 (`Status`), 23 (`SavedFlags`), 26/27.
  Запись `Status` и `Vtm/Utm reg0` выставляют `BlockEnded`, чтобы следующий
  fetch прошёл через точную проверку внешних прерываний/адресного контроля.
  Неподдерживаемые цели (28/29, illegal write-only чтения) и legal reads 18–22
  завершают блок через `AbortBlock` без exception-потока и уходят в reference
  fallback с откатом всего prefix.
- **Decoded fallback-план**: до достижения `CompileThreshold` блок исполняется
  тем же транзакционным hardware-путём по decoded `JitBlockPlan` (без native
  компиляции). Такие fallback-планы не регистрируются в write-invalidation
  bitmap, а проверяются FNV-1a fingerprint'ом; это убрало основную долю
  fallback-инструкций и hook-вызовов без изменения таймингов.
- **Fallback-only**: при `GuestJitHook == null` горячий путь интерпретатора не
  меняется; при ошибке backend'а/неподдерживаемой форме hook возвращает 0 и
  вызывающий код исполняет эталонную инструкцию. Idle-return detector для Dubna
  вынесен в `HardwareProcessorModel.IsDubnaIdleReturn` и общий для эталонного
  цикла и предиката остановки цепочки; он срабатывает только на фактическом
  idle-return (`Vlm` в idle-точке или `U1a` на idle-цикле), а не на каждом
  `Vlm`/`U1a`.

## Архитектура

- **Контракты** — `src/Besm6.Jit/Contracts/`, namespace `Besm6.Jit.Contracts`:
  `IJitMemory` (`ReadInstruction`, `FetchInstructionForJit`, `PrefetchInstruction`,
  `RequiresExplicitInstructionFetch`, `RequiresInstructionCompletionNotification`,
  `SupportsNativeStop`, `RequiresFingerprintValidation`), `IHardwareJitMemory`
  (callback завершения инструкции, supervisor address-control/status/special
  modifier hooks), `IJitBackend` + `CompiledJitBlock`, `IJitEmitter` + opaque
  `JitLocal`/`JitLabel`, `JitBlockDelegate`.
- **Контракт CPU для JIT** — `src/Besm6.Processor/Contracts/IGuestJitHook.cs`,
  namespace `Besm6.Processor.Contracts`; Processor не зависит от `Besm6.Jit`.
- **Эмиссия** — `src/Besm6.Jit/Emit/`, namespace `Besm6.Jit.Emit`:
  `JitIlEmitter`, `DynamicMethodEmitter`, `ReflectionEmitBackend` (runtime-only
  `AssemblyBuilder` с `AggressiveOptimization`). Для explicit-fetch профилей
  PC/right-half обновляются на каждой инструкции, чтобы fault'ы и supervisor
  return-words видели точное состояние; добавлены per-instruction fetch и
  completion callbacks, а также исходы `Aborted`/`BlockEnded`.
- **Адаптеры памяти** — `src/Besm6.Jit/Memory/`, namespace `Besm6.Jit.Memory`:
  `CoreMemoryJitMemory`, `BufferedMemoryJitMemory`, `MappedMemoryJitMemory`,
  `ProcessorMemoryJitMemory`.
- **Интеграция** — `src/Besm6.Jit/Integration/`, namespace
  `Besm6.Jit.Integration`: `JitProcessorHook` (`IGuestJitHook`) подключается к
  `Processor.GuestJitHook`; используется из
  `InstructionExecutor.ExecuteUnobservedBlock`, для hosted supervisor bridge —
  через `FunctionalProcessorSimulation.TryExecuteHostedJitBatch`, для hardware —
  через `HardwareProcessorModel.TryExecuteJitBlock`. `JitBlockCache`
  (`CompileThreshold = 1024` по умолчанию, конфигурируется в `JitConfig`,
  `besm6.json`, `WhetstoneJitProbe --threshold`) хранит компилированные блоки и
  decoded fallback-планы, инвалидирует по записи и использует экспоненциальный
  backoff (`MaxInvalidationPenalty = 3`) вместо постоянного отключения слота, чтобы
  self-modifying код не вызывал compile storm.
- **Состояние** — `JitExecutionContext`: архитектурные поля, `RawInstruction`,
  `CompletedInstructionsInBlock`, `InstructionStarted`, `CodeModified`,
  `Aborted`/`BlockEnded`, `SupervisorPrivileged`, `InstructionCompleted`, снимок
  active memory-watch.
- **Runtime modeling** — `src/Besm6.Runtime/Modeling/HardwareJitMemory.cs`
  содержит `HardwareJitMemory` и `HardwareJitFallbackException`; сам
  `HardwareProcessorModel` владеет plan cache, снимками/откатом, idle predicate
  и вызовом цепочки. Зависимости направлены `Runtime → {Processor, Jit,
  Architecture}`, `Jit → {Processor, Architecture}`, `Processor → Architecture`
  (циклов нет).

### Span/Memory в горячем пути

Span применён только там, где есть измеримый выигрыш на копированиях/снимках, и
не протаскивается в per-instruction интерфейсы или виртуальные вызовы:

- `JitProcessorHook.Capture/Apply` копирует 16 регистров `M` через
  `state.M.AsSpan(...).CopyTo(context.M)` / `context.M.AsSpan().CopyTo(state.M)`;
- `MappedMemoryBackend.AddressBuffer.CopyFixed` использует `AsSpan().CopyTo`
  для ссылочных/struct-массивов (entries, slots, registers, versions, dirty);
  для `bool[]` оставлен ручной цикл, так как в микробенче `Span<bool>` медленнее;
- `MramReadTiming.SnapshotAvailability/RestoreAvailability` копируют доступность
  банков через `AsSpan().CopyTo`;
- `stackalloc`/`ReadOnlySpan` уже использовались в I/O-путях устройств
  (`Attach*Image`, `DksLineInput` и т.п.) и не менялись.

Микробенч на 8-элементных struct-массивах показал ~20–30% ускорения копирования
через `Span`/`CopyTo` против ручного цикла (295–237 мс против 379–333 мс на
30 млн итераций). На полном 30M hardware-прогоне эффект Span находится в
пределах шума измерений (до применения — ~13.35 с, после — 13.06–15.0 с в
зависимости от нагрузки хоста), при этом точные тайминги/хэши не изменились.
`Memory<T>` в синхронном CPU-пути не добавлялся.

## Whetstone probe

`tools/WhetstoneJitProbe`:
- без `--jit` — интерпретаторный прогон с JSON-статистикой;
- с `--jit` — подключает `JitProcessorHook` (по умолчанию `--threshold 1024`,
  `--max-block 64`);
- `--machine-model dubna|buffered|supervisor-functional|hardware|native-functional`
  (или `--buffered`, `--supervisor-functional`) выбирает профиль памяти/машины;
  `hardware` и `native-functional` запускают native OS Dubna card job с
  Whetstone-колодой (копии канонических медиа во временном каталоге, без
  изменения оригиналов). Native-functional Whetstone: ref 49.229 с /
  JIT 38.551 с, JIT share 65.2%, гостевой результат 19.1247 с /
  4.183079 MWIPS и SHA-256 памяти/листинга совпадают.

### Замеры (Release, `--speed max --limit 0`, 105 244 041 инструкция)

Актуальный прогон 2026-12-16 после исправления таймингов (`6f4be71`),
Whetstone FOREX, `--machine-model dubna --speed max`:

| Режим | wall, с | CPU, с | host MIPS | JIT share |
|---|---:|---:|---:|---:|
| Интерпретатор | 9.625 | 9.688 | 10.987 | — |
| JIT | 3.072 | 3.359 | 34.892 | 89.2% |

Полная матрица всех 8 бенчмарков ref/JIT для hosted `max`, `virtual`,
`original`, а также buffered/supervisor-замеры приведена в
`reports/hosted-jit-benchmarks-2026-12-16.md`. В `hosted original` JIT
сейчас не исполняет блоки: `HostedOriginalTiming` подписывается на
`TraceInstruction`/`InstructionExecuted`, поэтому
`jitInstructionsExecuted=0`, `jitInstructionShare=0`, а результаты и время
хоста совпадают с интерпретатором.

Buffered Dubna (`--machine-model buffered`, `max`, Whetstone): ref 11.954 с /
CPU 11.969 с, JIT 9.783 с / CPU 9.703 с, JIT share 89.5%; гостевой результат
17.9660 с / 4.452855 MWIPS одинаков. Supervisor-functional (Whetstone `max`):
ref 26.024 с / CPU 25.938 с, JIT 18.016 с / CPU 17.844 с, JIT share 89.5%.
Полная матрица всех 8 бенчмарков для buffered и hosted `original`/`max`/`virtual`
— в `reports/hosted-jit-benchmarks-2026-12-16.md`; там же отмечено, что на
коротких buffered-задачах (Dhrystone, MP-MFLOPS 2 ops) JIT медленнее
интерпретатора из-за накладных расходов. Прежние исторические замеры до
исправления таймингов: hosted Dubna 10.15 / 2.61 с; buffered 14.57 / 8.05 с;
supervisor-functional 1M инструкций 0.79 / ~0.75–0.85 с.

### Native OS Dubna Hardware: полный Whetstone

Команда полного прогона:
`dotnet run --project tools/WhetstoneJitProbe/WhetstoneJitProbe.csproj -c Release --no-build -- --machine-model hardware --speed max --limit 0 --jit`
(плюс `--output <file>` для гостевого вывода).

Прогон 2026-12-16 после исправления таймингов (единая книжная шкала 110 нс,
вход экстракода 7 тактов; эталон и JIT выполнялись при фоновой нагрузке, поэтому
wall включает конкуренцию — см. `reports/whetstone-hardware-os-evidence-2026-12-16.md` §2.4):

| Показатель | Эталон (interpreter) | JIT (`--jit`) |
|---|---:|---:|
| wall, с | 588.411 | 111.930 |
| CPU, с | 533.922 | 102.156 |
| host MIPS | 0.405 | 2.128 |
| instructions | 238 147 315 | 238 147 315 |
| hardwareNanoseconds | 503 645 522 580 | 503 645 522 580 |
| memorySha256 | `A184EC0FBA18334E3FCBC8D57DCA9721447ACB1945CA206C9237ED58964E0AAC` | совпадает |
| outputLength / printerLines | 16 201 / 796 | 16 201 / 796 |
| финальные `K/A/Y/R` | `23614 / 14 / 103 / 7`, `half=false` | совпадает |
| финальный `M[0..15]` | `0,14,24181,32762,24010,24012,32766,182,2,25,0,3,0,23642,23554,23834` | совпадает |
| GUEST CPU SECONDS | 78.8617 | 78.8617 |
| GUEST MWIPS | 1.014435 | 1.014435 |
| GUEST MFLOPS | 0.413090 | 0.413090 |
| BAD CONTROL VALUES / ALL 8 MATCH | 0 / YES | 0 / YES |

JIT-статистика полного прогона (`threshold=1024`, `max-block=64`):
`hookCalls=10 793 986`, `jitBlocksExecuted=34 040 925`,
`jitInstructionsExecuted=195 866 075`, `fallbackBlocksExecuted=6 469 214`,
`fallbackInstructionsExecuted=35 189 572`, `jitInstructionShare=0.8225`,
`exceptions=454`, `privilegedFallbacks=0`, `observations=12 111 595`,
`compilations=2 097`, `invalidations=60 007`, `compileMilliseconds=1 122.574`,
`cacheEntries=15 164`, `codeModifiedExits=78`.

Короткий 30M-фрагмент (`--limit 30000000`) после исправления таймингов отдельно
не переснимался; совпадение эталона и JIT по `instructions`,
`hardwareNanoseconds`, `memorySha256` и состоянию покрывается
differential-тестами `HardwareJitIntegrationTests` и полным прогоном выше.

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
  внешнее событие, timer interrupt/vector, fault fallback, decoded fallback-план
  против compiled/reference, supervisor privileged index/special-модификаторы
  (`ati/ita/mtj/j+m/sti/its/vtm/utm` для target<16 и 16/17/23/26/27),
  неподдерживаемые privileged target с fallback/rollback prefix и `Vtm0`,
  снимающий блокировку внешнего прерывания на следующем fetch.
- `tests/Besm6.AspNetCore.Web.Tests/WorkerTests.cs` — Web-валидация JIT для
  buffered и supervisor-functional Full-запусков.

Полный `dotnet test Besm6.sln -c Release --no-build` проходит с 0 failed
(включая 395 ожидаемо skipped).
