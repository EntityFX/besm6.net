# Besm6.Jit — opt-in side JIT infrastructure (PoC)

Статус: **экспериментальный боковой проект**. По умолчанию он выключен:
`Processor.GuestJitHook` равен `null`, интерпретатор остаётся основным и
эталонным путём. JIT включается только явно (`WhetstoneJitProbe` или
`JitProcessorHook.Attach`); любой отказ backend'а/неподдерживаемая форма
означает безопасный возврат на интерпретатор.

## Что есть

- **Контракт памяти/состояния** — `IJitMemory`, адаптер `CoreMemoryJitMemory`,
  `JitExecutionContext` с архитектурными полями `K/A/Y/M[16]/R/C/CActive/
  IsRightHalf/EffectiveAddress/StackCorrection`, учётом выполненных инструкций,
  `Stopped`, `CodeModified` и снимком активного memory-watchpoint.
- **Построитель блоков** — `JitBlockBuilder`: прямолинейный блок до
  терминатора/неподдерживаемой инструкции/лимита инструкций, ключ
  `JitBlockKey(Address, RightHalf, Profile)`, диапазон слов и FNV-1a
  `Fingerprint`. Поддерживается весь стандартный набор hosted Dubna (кроме
  `Mod/Ext/Op33/Op46/Op47/Ij` и экстракодов, перед которыми блок заканчивается
  и работает интерпретатор): `Xta/Atx/Stx/Xts/Its/Sti`, арифметика
  `APlusX/AMinusX/XMinusA/Amx/AMulX/ADivX/Avx`, логика
  `Aax/Aex/Aox/Apx/Aux/Arx/Acx/Anx`, экспоненты/сдвиги
  `EPlusX/EMinusX/EPlusN/EMinusN/Asx/Asn`, `Xtr/Rte/Yta/Ntr`, индексные
  `Ati/Ita/Mtj/JPlusM`, `Vtm/Utm/Utc/Wtc`, переходы
  `Uza/U1a/Uj/Vjm/Vzm/V1m/Op36/Vlm`, `Stop`.
- **Семантика 48-битных операций** — `JitRuntime` вызывает общие
  `AdditiveOperations`/`MultiplicativeOperations`/`LogicalArithmeticOperations`,
  сохраняет C-модификацию адреса, стековую коррекцию, правила нулевого адреса,
  режимы `R`, самозапись (`CodeModified`) и memory-watchpoint'ы. В
  `MultiplicativeOperations.AuDivide` оптимизирован 42-шаговый битовый цикл
  деления (та же таблица переходов/округления, меньше ветвлений и вызовов
  `AuBit`); добавлен случайный дифференциальный тест `ADivX` против
  интерпретатора.
- **Кэш и горячесть** — `JitBlockCache`: прямой массив на 65536 слотов
  `(address, rightHalf)`; content-addressed `Fingerprint` в `TryGetCompiled`;
  доверенный lookup после уведомлений о записи; инвалидация по 32K-битной карте
  слов + спискам на слово; negative cache для неподдерживаемых PC; защита от
  повторной компиляции «волатильных» адресов после инвалидации; статистика
  `JitCacheStats`, включая `CompileMilliseconds`.
- **Decoded fallback-план** — для «тёплых» блоков (до порога компиляции)
  `JitBlockCache` кэширует декодированный `JitBlockPlan` и регистрирует его слова
  для инвалидации. `JitProcessorHook` исполняет такой план своим интерпретатором
  блоков (через те же `JitRuntime`-helper'ы), не возвращаясь в `Processor` на
  каждой инструкции. Частичные префиксы блоков на границе batch-бюджета (256
  инструкций) также исполняются внутри hook'а; неподдерживаемые инструкции
  кэшируются как trusted-negative и быстро возвращают управление интерпретатору.
- **Безопасный runner** — `JitBlockRunner.TryRun/TryRunCompiled`: `Fallback`,
  `CodeModified` с инвалидацией, `Stopped` для `STOP`.
- **Backend/эмиттер** — `JitIlEmitter` + `IJitEmitter`/`DynamicMethodEmitter` +
  `ReflectionEmitBackend`. Backend генерирует статические методы в runtime-only
  `AssemblyBuilder` с `MethodImplAttributes.AggressiveOptimization` (без Tier-0
  `DynamicMethod` и его finalizer-ов). Эмиттер использует локальные счётчики
  выполненных инструкций с flush в `catch`, branchless вычисление
  C-модифицированного адреса, скип очистки `StackCorrection` после инструкций,
  которые не могут её изменить, и проверку `CodeModified` только после store.
- **Интеграционный hook** — `JitProcessorHook` реализует `IGuestJitHook` и
  подключается к `Processor.GuestJitHook`, который вызывается только из
  `InstructionExecutor.ExecuteUnobservedBlock`. При `null` горячий путь
  интерпретатора не содержит per-instruction проверки hook'а. Hook:
  - держит `JitExecutionContext` авторитетным между последовательными вызовами
    без `Capture/Apply` на каждой границе;
  - обновляет `ProcessorInstructionAccounting` по полному блоку O(1) через
    заранее посчитанную стоимость тактов (`ComputeCycles`/`AccountBlock`);
  - сохраняет `STOP`, исключения, `CodeModified`, watchpoint abort'ы и
    pending-контракт аккаунтинга (префикс + `Begin` текущей инструкции);
  - не вызывает `Capture/Apply` на каждую инструкцию fallback'а.
- **Дифференциальные тесты** — `tests/Besm6.Jit.Tests` (33 теста): регистры,
  память, STOP, самозапись, ветвления, стековые/индексные операции, все
  поддерживаемые арифметические/логические/сдвиговые команды, `Utc/Wtc`,
  условные переходы во всех режимах, ошибки деления/переполнения, случайные
  `ADivX`-операнды, fallback'и backend'а, интеграционные тесты hook'а (цикл и
  memory-watchpoint abort с аккаунтингом).

## Whetstone probe

`tools/WhetstoneJitProbe` — opt-in runner/замер:
- без `--jit` — обычный интерпретаторный прогон с JSON-статистикой;
- с `--jit` — подключает `JitProcessorHook` (по умолчанию `--threshold 8192`,
  `--max-block 64`; порог/лимит можно переопределить).

Probe включает `Config.MemoryWatchpointBatching` для JIT-варианта (hosted FOREX
вооружает memory-watch через E67; batching сохраняет проверки watchpoint'ов в
JIT-helper'ах), печатает JSON (`wallSeconds`, `cpuSeconds`,
`statsElapsedSeconds`, `hostMips`, `completedInstructions`, `modelCycles`,
`memorySha256`, `finalK/A/Y/R/M`, `jit.*`: `jitBlocksExecuted`,
`jitInstructionsExecuted`, `fallbackBlocksExecuted`,
`fallbackInstructionsExecuted`, `fallbackAttempts`, `warmingFallbacks`,
`unsupportedFallbacks`, `compilations`, `invalidations`, `compileMilliseconds`
и т.д.) и сохраняет полный гостевой вывод в `--output`.

```powershell
dotnet tools/WhetstoneJitProbe/bin/Release/net8.0/WhetstoneJitProbe.dll `
  --deck examples/whetstone-longbottom-forex.dub --limit 0 --speed max `
  --output whet-interp.txt

dotnet tools/WhetstoneJitProbe/bin/Release/net8.0/WhetstoneJitProbe.dll `
  --deck examples/whetstone-longbottom-forex.dub --jit --limit 0 --speed max `
  --output whet-jit.txt
```

Interleaved-замеры на текущем хосте (3 раунда, одна сессия, Release, hosted
Dubna, `--speed max --guest-clock --limit 0`, 105 244 041 инструкция):

| Режим | Медиана wall, с | Медиана stats, с | Медиана host MIPS |
|---|---:|---:|---:|
| Интерпретатор | 8.82 | 8.78 | 11.99 |
| JIT до оптимизации (commit 8898f8d) | 4.17 | 4.11 | 25.58 |
| JIT после оптимизации | 2.28 | 2.24 | 47.03 |

Ускорение нового JIT относительно прежнего JIT — около **1.83×** (по wall и
MIPS), относительно интерпретатора — около **3.9×** (абсолютные времена зависят
от фоновой нагрузки хоста). Вывод, `memorySha256`, счётчики инструкций/тактов и
финальное состояние байт-в-байт совпадают с интерпретатором.

## Семантические границы PoC

- JIT поддерживает hosted Dubna + точный `CoreMemory`; supervisor/mapped memory,
  buffered memory и hardware-режим не входят в PoC.
- Блок заканчивается на любом управляющем переходе/`STOP`; суперблоки,
  loop traces, цепочки блоков и persistable-кэш не реализованы.
- При `CodeModified` блок завершается сразу после записавшей инструкции, кэш
  инвалидируется, дальнейшее исполнение идёт через перехват/перекомпиляцию.
  Адрес, чей скомпилированный блок был инвалидирован записью, помечается
  «волатильным» и больше не компилируется (исполняется fallback-интерпретатором).
- `original`/трассировка/наблюдатели/prepared-instruction lease не
  поддерживаются hook'ом (при их наличии hook не вызывается условиями
  `CanExecuteUnobservedBlock`); JIT оптимизирован для `max`/`virtual`
  hosted-режима.
- `InstructionAccounting` обновляется по фактически выполненному префиксу блока;
  для `ProcessorInstructionAccounting` — быстрый путь через предпосчитанную
  стоимость, для произвольной сессии — `Begin/Complete`.

## Проверки

```powershell
dotnet build Besm6.sln -c Release --nologo
dotnet test tests/Besm6.Jit.Tests/Besm6.Jit.Tests.csproj -c Release
dotnet test Besm6.sln -c Release --no-build --nologo --verbosity minimal
```
