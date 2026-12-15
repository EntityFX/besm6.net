# Besm6.Jit — opt-in side JIT infrastructure (PoC)

Статус: **экспериментальный боковой проект**. По умолчанию он выключен:
`Processor.GuestJitHook` равен `null`, интерпретатор остаётся основным и
эталонным путём. JIT включается только явно (например, `WhetstoneJitProbe`
или собственным кодом через `JitProcessorHook.Attach`); любой отказ
backend'а/неподдерживаемая форма означает безопасный возврат на интерпретатор.

## Что уже есть

- **Контракт памяти** — `IJitMemory : IMemory`; адаптер `CoreMemoryJitMemory`
  для существующей `CoreMemory`.
- **Контракт состояния** — `JitExecutionContext` с полями, соответствующими
  `ProcessorState` (`K`, `A`, `Y`, `M[16]`, `R`, `C`, `CActive`, `IsRightHalf`,
  `EffectiveAddress`, `StackCorrection`, `InterceptCount/Address`), плюс
  книппинг блока, учёт выполненных инструкций, `Stopped`, `CodeModified` и
  снимок активного memory-watchpoint.
- **Построитель блоков** — `JitBlockBuilder`:
  - ключ блока `JitBlockKey(Address, RightHalf, Profile)`;
  - прямолинейный блок до терминатора/неподдерживаемой инструкции/лимита
    инструкций (по умолчанию 32);
  - диапазон слов кода и FNV-1a `Fingerprint`;
  - поддерживается весь стандартный набор hosted Dubna (кроме
    привилегированных/нелегальных `Mod/Ext/Op33/Op46/Op47/Ij` и экстракодов,
    перед которыми блок заканчивается и работает интерпретатор):
    `Xta/Atx/Stx/Xts/Its/Sti`, арифметика `APlusX/AMinusX/XMinusA/Amx/AMulX/ADivX/Avx`,
    логика `Aax/Aex/Aox/Apx/Aux/Arx/Acx/Anx`, экспоненты/сдвиги
    `EPlusX/EMinusX/EPlusN/EMinusN/Asx/Asn`, `Xtr/Rte/Yta/Ntr`,
    индексные `Ati/Ita/Mtj/JPlusM`, `Vtm/Utm/Utc/Wtc`, переходы
    `Uza/U1a/Uj/Vjm/Vzm/V1m/Op36/Vlm`, `Stop`.
- **Общие helper’ы семантики** — `JitRuntime` использует существующие
  `AdditiveOperations`/`MultiplicativeOperations`/`LogicalArithmeticOperations`
  для точной арифметики, сохраняет `C`-модификацию адреса, стековую коррекцию,
  правила нулевого адреса, режимы `R`, самозапись (`CodeModified`) и активные
  memory-watchpoint’ы (при `MemoryWatchpointBatchingEnabled`).
- **Кэш и горячесть** — `JitBlockCache`:
  - порог `CompileThreshold` (по умолчанию 4096), лимит инструкций/блоков;
  - прямое индексирование по `(address, rightHalf)` (65536 слотов) для
    быстрого lookup и горячести; для нестандартного `Profile` — словарь;
  - content-addressed проверка `Fingerprint` в `TryGetCompiled` (ловит «тихие»
    внешние записи);
  - `TryGetCompiledTrusted` для пути с уведомлениями о записи;
  - инвалидация по 32K-битной карте слов + спискам блоков на слово
    (`InvalidateRange`, `InvalidateAll`, `Invalidate`);
  - negative cache для неподдерживаемых PC, сбрасываемый при изменении кода;
  - перехват исключений backend’а и возврат `CompilationFailed`/`Fallback`;
  - статистика `JitCacheStats`, включая `CompileMilliseconds`.
- **Безопасный runner** — `JitBlockRunner.TryRun/TryRunCompiled`:
  - `Fallback` при отсутствии валидного блока/несовпадении ключа/бюджета;
  - `CodeModified` при записи в код текущего блока с немедленным возвратом
    в диспетчер и инвалидацией пересекающегося диапазона;
  - `Stopped` для `STOP`.
- **Эмиттер/backend** — `IJitBackend`, `IJitEmitter`, `DynamicMethodEmitter`,
  `JitIlEmitter`, `ReflectionEmitBackend` (live `DynamicMethod`,
  `skipVisibility`). Логика lowering’а отделена от backend’а, чтобы позже
  добавить persistable backend (Cecil/AssemblyBuilder-кэш).
- **Интеграционный hook** — `JitProcessorHook` реализует
  `IGuestJitHook` и подключается к необязательному
  `Processor.GuestJitHook`, который вызывается только из
  `InstructionExecutor.ExecuteUnobservedBlock`. При `null` (по умолчанию)
  горячий путь интерпретатора не содержит проверки hook’а на каждой
  инструкции. Hook синхронизирует `ProcessorState` на границе блока, обновляет
  `InstructionAccounting` (такты/инструкции) по фактически выполненному префиксу
  блока, сохраняет `STOP`, исключения, `CodeModified` и memory-watchpoint
  abort’ы; при исключении/abort’е аккаунтинг оставляет тот же pending-контракт,
  что и интерпретатор.
- **Дифференциальные тесты** — `tests/Besm6.Jit.Tests` (32 теста): сравнение
  с реальным `Processor` по регистрам, памяти, STOP, самозаписи, ветвлениям,
  стековым/индексным операциям, всем новым арифметическим/логическим/сдвиговым
  командам, `Utc/Wtc`, условным переходам `Uza/U1a` во всех режимах, ошибкам
  деления/переполнения, fallback’ам backend’а, а также интеграционные тесты
  `JitProcessorHook` (цикл и memory-watchpoint abort с аккаунтингом).

## Whetstone probe

Добавлен отдельный инструмент `tools/WhetstoneJitProbe` (opt-in):

```powershell
# Интерпретатор (эталон)
dotnet tools/WhetstoneJitProbe/bin/Release/net8.0/WhetstoneJitProbe.dll `
  --deck examples/whetstone-longbottom-forex.dub --limit 0 --speed max `
  --output scratch/whet-interp.txt

# JIT (opt-in; threshold подобран на Whetstone, см. ниже)
dotnet tools/WhetstoneJitProbe/bin/Release/net8.0/WhetstoneJitProbe.dll `
  --deck examples/whetstone-longbottom-forex.dub --jit --threshold 16384 `
  --limit 0 --speed max --output scratch/whet-jit.txt
```

Probe включает `Config.MemoryWatchpointBatching` для JIT-варианта (hosted
FOREX вооружает memory-watch через E67; batching сохраняет проверки watch’ей в
JIT-helper’ах), печатает JSON со статистикой (`wallSeconds`,
`completedInstructions`, `modelCycles`, `memorySha256`, `jit.*`:
`jitBlocksExecuted`, `jitInstructionsExecuted`, `fallbackAttempts`,
`compilations`, `invalidations`, `compileMilliseconds` и т. д.) и сохраняет
полный гостевой вывод в `--output`.

Примерные результаты на текущем хосте (Release, полный
`whetstone-longbottom-forex.dub`, 105 244 041 инструкция, `--speed max`,
`--guest-clock`): интерпретатор ~9.6 с (стат. время), JIT с порогом 16384 —
~5.0 с, то есть ~1.9× ускорение при совпадающих выводе, `modelCycles`,
`memorySha256` и финальном состоянии. Порог сильно влияет на результат:
слишком низкий порог компилирует холодный код FOREX и замедляет прогон
(см. отчёт).

## Семантические границы PoC

- JIT поддерживает hosted Dubna + точный `CoreMemory`; supervisor/mapped
  memory, buffered memory и hardware-режим не входят в PoC.
- Блок заканчивается на любом управляющем переходе/`STOP`; суперблоки,
  loop traces, цепочки блоков и persistable-кэш ещё не реализованы.
- Пока поддерживается прямолинейное исполнение блоков; при `CodeModified`
  блок завершается сразу после записавшей инструкции, кэш инвалидируется,
  дальнейшее исполнение продолжается через перехват/перекомпиляцию.
- `original`/трассировка/наблюдатели/prepared-instruction lease не
  поддерживаются hook’ом (при их наличии hook не вызывается существующим
  `CanExecuteUnobservedBlock`/условиями пути); JIT оптимизирован для `max`/
  `virtual` hosted-режима.
- `InstructionAccounting` обновляется по фактически выполненному префиксу
  блока; для `ProcessorInstructionAccounting` используется быстрый путь
  `AccountInstructions`, для произвольной сессии — `Begin/Complete`.

## Проверки

```powershell
dotnet build Besm6.sln -c Release
dotnet test tests/Besm6.Jit.Tests/Besm6.Jit.Tests.csproj -c Release
dotnet test Besm6.sln -c Release --no-build
```
