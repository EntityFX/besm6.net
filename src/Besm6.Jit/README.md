# Besm6.Jit — opt-in side JIT infrastructure (PoC)

Статус: **экспериментальный боковой проект**. Он не подключён к горячему пути
`Besm6.Processor`/`Besm6.Runtime` и не меняет поведение существующих сборок.
Интерпретатор остаётся основным и эталонным путём; любой отказ JIT/backend'а
означает безопасный возврат на интерпретатор.

## Что уже есть

- **Контракт памяти** — `IJitMemory : IMemory`; адаптер `CoreMemoryJitMemory`
  для существующей `CoreMemory` (`Integration/CoreMemoryJitMemory.cs`).
- **Контракт состояния** — `JitExecutionContext` с полями, соответствующими
  подмножеству `ProcessorState`: `K`, `A`, `Y`, `M[16]`, `R`, `C`, `CActive`,
  `IsRightHalf`, `EffectiveAddress`, `StackCorrection`, `InterceptCount/Address`,
  а также учёт `CompletedInstructionsInBlock`, `Stopped`, `CodeModified`.
- **Построитель блоков** — `JitBlockBuilder`:
  - ключ блока `JitBlockKey(Address, RightHalf, Profile)`;
  - прямолинейный блок до терминатора/неподдерживаемой инструкции/лимита
    инструкций (по умолчанию 32);
  - вычисляет покрываемый диапазон слов и FNV-1a `Fingerprint`.
  - узкое поддерживаемое подмножество: `XTA`, `ATX`, `VTM`, `UTM`, `UJ`, `VJM`,
    `VZM`, `V1M`, `VLM`, `NTR`, `ATI`, `ITA`, `MTJ`, `JPLUSM`, `STOP`.
- **Кэш и горячесть** — `JitBlockCache`:
  - порог `CompileThreshold` (по умолчанию 4096), лимит инструкций/блоков;
  - content-addressed проверка `Fingerprint` при каждом `TryGetCompiled`
    (ловит даже «тихие» внешние записи в память);
  - `InvalidateRange`/`InvalidateAll`/`Invalidate` для явных уведомлений о записи;
  - negative cache для неподдерживаемых PC, сбрасываемый при изменении кода;
  - перехват исключений backend'а и возврат `CompilationFailed`/`Fallback`;
  - статистика `JitCacheStats`.
- **Безопасный runner** — `JitBlockRunner.TryRun`:
  - возвращает `Fallback`, если блока нет, он невалиден, `CActive` вооружён или
    не хватает бюджета инструкций;
  - при `CodeModified` (запись затронула код текущего блока) инвалидирует
    пересекающийся диапазон и возвращает управление вызывающему коду, чтобы
    интерпретатор продолжил с актуальной памяти.
- **Эмиттер/backend** — `IJitBackend`, `IJitEmitter`, `DynamicMethodEmitter`,
  `JitIlEmitter`, `ReflectionEmitBackend` (live `DynamicMethod`, `skipVisibility`).
  Логика lowering'а отделена от backend'а, чтобы позже добавить persistable
  backend (например, Cecil или AssemblyBuilder-кэш).
- **Интеграционный мост** — `ProcessorJitBridge.Capture/ApplyPublicState`:
  показывает отображение состояния `Processor` на `JitExecutionContext`
  через публичный API. Для правой половины и незавершённой `StackCorrection`
  требуется будущий внутренний hook в `Processor` — сейчас эти случаи явно
  отклоняются, а не теряются молча.
- **Дифференциальные тесты** — `tests/Besm6.Jit.Tests`: сравнение с реальным
  `Processor.Step()` по регистрам, памяти, STOP, самозаписи, ветвлениям,
  стековым операциям, ошибкам backend'а и случайным последовательностям.

## Как устроен PoC-вызов

Сейчас JIT включается только явно кодом-потребителем (например, будущим
экспериментальным диспетчером или тестом):

```csharp
var cache = new JitBlockCache(new ReflectionEmitBackend(),
    new JitCacheOptions { CompileThreshold = 4096 });
var runner = new JitBlockRunner(cache);
var key = new JitBlockKey(cpu.K, cpu.RightInstruction, "dubna-core");
JitExecutionContext context = ProcessorJitBridge.Capture(cpu, jitMemory);

// На промахе кэша вызывающий код остаётся на интерпретаторе и учитывает горячесть:
if (!cache.TryGetCompiled(key, jitMemory, out _))
{
    cache.Observe(key, jitMemory);
    // interpreter fallback...
}
else
{
    JitRunResult result = runner.TryRun(key, context, jitMemory);
    // если result.Outcome == Fallback — выполнить обычный Processor.Step()
}
```

В существующих проектах нет ни одной ссылки на `Besm6.Jit`; горячий путь
`ExecuteUnobservedBlock` не изменён.

## Семантические границы PoC

- JIT-блок исполняется только при `CActive == false` (команды `WTC/UTC`,
  меняющие модификатор адреса, пока не входят в поддерживаемое подмножество).
- Блок заканчивается перед первой неподдерживаемой инструкцией и на любом
  управляющем переходе/`STOP`; условные переходы пока являются терминаторами
  блока (без суперблоков/трейсов).
- Запись в слово, входящее в диапазон слов текущего блока, выставляет
  `CodeModified`; блок немедленно возвращается в диспетчер, не исполняя
  оставшиеся «запечённые» инструкции. После этого запись/повторный lookup
  инвалидируют старый план, и новый блок строится по актуальным битам памяти.
- `Original`/трассировка/watchpoints/accounting/extracode-хуки в PoC не
  поддерживаются — при будущей интеграции они должны либо отключать JIT, либо
  сохранять точные наблюдательные вызовы; сейчас JIT просто не подключён к
  этим путям.
- `Profile` в ключе разделяет режимы; сейчас поддерживается только hosted
  Dubna/CoreMemory-семантика. `MappedMemoryBackend`, supervisor, buffered
  memory, hardware-модель и hardware-таймлайн не входят в PoC.

## Что осталось для следующего шага

1. Явный opt-in hook в `Processor`/`InstructionExecutor.ExecuteUnobservedBlock`
   (например, флаг/настройка, по умолчанию выключено), копирование
   `ProcessorState` в/из `JitExecutionContext` на границах блока, включая
   `IsRightHalf` и `StackCorrection`.
2. Быстрая проверка валидности кода без полного хеширования на каждом lookup:
   версия/битовая карта страниц/слов в `CoreMemory` + уведомления о записи;
   сейчас fingerprint пересчитывается при каждом `TryGetCompiled` (просто и
   надёжно для PoC).
3. Суперблоки/трейсы циклов и цепочки блоков; расширение набора инструкций
   (АЛУ через общие `Evaluate*` helper'ы, `WTC/UTC`, условные переходы внутри
   блока).
4. Учёт `InstructionAccounting`, наблюдателей и диагностики: либо отключение
   JIT при их наличии, либо точное обновление тактов/счётчиков в сгенерированном
   коде.
5. Опциональный persistable-кэш (Cecil/IL-формат) и замеры производительности
   на Dhrystone/MP-MFLOPS/ModeBenchmark; до этого JIT не должен включаться по
   умолчанию.

## Проверки

```powershell
dotnet build src/Besm6.Jit/Besm6.Jit.csproj -c Release
dotnet test tests/Besm6.Jit.Tests/Besm6.Jit.Tests.csproj -c Release
```
