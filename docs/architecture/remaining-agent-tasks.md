# План работ для агентов: остаток unified launch / OS job queues

Дата: 2026-12-24. База: `main` после коммита `39f3064`.
Статус реализации и пробелы: раздел 15 в
`docs/architecture/unified-launch-profiles-and-os-job-queues-plan.md`.

Статус волн на 2026-12-24: **A (координатор/очередь), B (исследование DISPAK 00:xx),
C (ресурсы/квоты), D (Android), E (TUI), F (Web) завершены**. G выполнена:
`Besm6.Web.UiChecks` — 88/88 плюс новые `dhrystone-parallel-sessions` и
`os-live-queue-while-running`, Dhrystone на реальных OS Dubna и DISPAK
(functional/hardware/JIT), полный hardware-прогон очереди и `original`,
Worker pre-start `enqueueJobs`, `DrainingOutput` по pending output, CLI `--jit`,
а также единый `dotnet test Besm6.sln -c Release` одним процессом (Exit=0:
3989 passed / 397 skipped; после добавления одного TUI-теста TUI 50/50).
Остались Android APK/устройство (нет workload `maui-android`) и исследование
DISPAK 00:xx (нужен исходник/трассировка гостя); H (уборка/финальный отчёт) —
после них.

Общие правила для всех агентов:

- Не делать `git push`, не переписывать историю, не трогать пользовательские
  `docs/*.pdf`, `docs/*.pptx`, `docs/architecture/unified-launch-*.md` без явной задачи.
- Один агент — один владелец путей; не редактировать чужие файлы из других задач.
- Не менять семантику CPU/памяти/календарей/прерываний/модельного времени (U8)
  без отдельного согласования. Не ослаблять тесты/анализаторы/`NoWarn`.
- Учитывать нестабильность `testhost` в среде: тяжёлые OS-тесты и тесты с
  дочерними worker-процессами гонять по одному классу/методу, фиксировать
  точные команды и результаты; `Inconclusive` не считать приёмкой.
- Не запускать одновременно `dotnet build/test` двух агентов в одном проекте,
  если это возможно; сборку общего `Besm6.Session` делать после правок.
- Android: MAUI/Android workload на машине отсутствует. Любая задача Android
  обязана явно отметить, что APK не собран, если workload не установлен;
  установка workload — только с согласия пользователя.

## Волна 0 (уже сделано)

`39f3064`: Runtime live-очередь обеих ОС; `Besm6.Session.Launch` (контракты,
планировщик, versioned-каталог, legacy-адаптер); Worker live Dispak +
`KeepOsReady`; CLI `presets`/`launch`/`--preset`/`--keep-os`/`pause-queue`/
`resume-queue`; TUI/Web live-очередь; Android launch-мост; тесты Session 29,
CLI 63, Android 13, Web catalog 30, TUI selected 19; ручные CLI-прогоны
Дубны и Диспака с `--keep-os`.

## Волна 1 — критический путь

### A. SessionCoordinator и управление очередью (агент: general)

Зависимости: нет (кроме `39f3064`).

Владелец путей:
- `src/Besm6.Session/Sessions/**` (новые файлы)
- `src/Besm6.Session/Jobs/**` (новые файлы)
- `src/Besm6.Session/Worker/WorkerSession*.cs`
- `src/Besm6.Session/Protocol/WorkerMessage.cs`
- `tests/Besm6.Session.Tests/Coordinator*.cs` (новые файлы)

Задача:
1. Ввести модели главы 5.2/6 плана: `SessionSnapshot`, `EnqueueJobsRequest`
   (`CommandId`, упорядоченные `ClientJobId` + display name + content/resource id),
   `QueueReceipt`, `JobSnapshot`; состояния очереди `Running/Paused/Closed`,
   задания `Pending/Submitted/Running/DrainingOutput/Succeeded/Failed/Cancelled/Interrupted`.
2. Реализовать `SessionCoordinator` (или эквивалент в `Sessions/`/`Jobs/`) —
   единственную точку приёма команд: pending-очередь до передачи Runtime,
   FIFO, фиксация содержимого при приёме, `CommandId`-идемпотентность
   (тот же id + то же содержимое → прежний receipt; тот же id + другое
   содержимое → конфликт), атомарный батч (весь или ничего), удаление только
   pending, пауза/возобновление подачи (не CPU pause), сериализация
   «очередь пуста → закрытие» с приёмом (принято → удерживает сеанс; иначе
   явный `SessionClosing`/`SessionClosed`, без потери задания).
3. Связать с `WorkerSession`: приём нескольких заданий, `pauseQueue`,
   `resumeQueue`, удаление pending, сопоставление Runtime job index со
   стабильным `JobId`, отсутствие второй независимой очереди поверх
   `NativeOsBootSession.Jobs`, подача на безопасной границе исполняющего потока.
4. Сохранить `KeepOsReady`/закрытие без удержания и текущие CLI-команды
   (`add`, `pause-queue`, `resume-queue`) через адаптер/координатор.
5. Тесты (детерминированные, без `Thread.Sleep`): атомарность батча,
   идемпотентность/конфликт `CommandId`, FIFO, пауза не останавливает
   текущее задание, resume не дублирует, удаление pending vs отказ для
   submitted/running, гонка close/enqueue, состояние снимков.

Критерии приёмки:
- `dotnet build src/Besm6.Session/Besm6.Session.csproj -c Release` — 0 warnings;
- `dotnet test tests/Besm6.Session.Tests -c Release` — все зелёные;
- существующие CLI/TUI/Web-проекты компилируются (полный build после задачи);
- в отчёте — публичные сигнатуры координатора и новые команды Worker.

### B. Исследование дефекта DISPAK при часе 00:xx (агент: researcher)

Зависимости: нет; только чтение, без изменения прод-кода.

Владелец путей: отчёт в ответе (при желании — `docs/architecture/known-issues.md`,
создавать только с явной пометкой, не трогать другие файлы).

Задача:
- Разобрать `SupervisorIoController.CheckInitialSetup` (упаковка даты/времени
  в YEAR 0221 и ТР5=HHMM) и поведение гостевого DISPAK при часе 00:xx
  (печатает `BPEMЯ:00.xx.00`, не доходит до `CM1`).
- Найти причину и предложить минимальное исправление без изменения смысла
  модельного времени/календаря (или доказать, что это ограничение гостя).
- Предложить детерминированный тест через управляемый источник времени
  (без подмены `DateTime.Now` в прод-коде без согласования).

Критерии: воспроизводимая причина, вариант исправления, оценка риска U8,
без правок Runtime в этой задаче.

## Волна 2 — ресурсы и Android (после A)

### C. Рабочие копии, квоты, staging (агент: general)

Зависимости: A (контракты `EnqueueJobsRequest`/content id); файлы Worker —
только через новые API, без переписывания чужих изменений.

Владелец путей:
- `src/Besm6.Session/Hosting/**` (в т.ч. `WebExampleAssets.cs`)
- новые `src/Besm6.Session/Resources/**` (при необходимости)
- `tests/Besm6.Session.Tests/Resource*.cs`
- при необходимости новые тесты в `tests/Besm6.Runtime.Tests/Workspace*`

Задача:
- Рабочая копия на сеанс до монтирования writable-устройств; одна копия на
  уникальный исходный файл и сохранение alias-идентичности для повторных
  ссылок disk/drum в JSON; исходные образы не изменяются.
- Квоты до крупных аллокаций/записи: pending jobs, байты `.dub`, staged-вход
  на сеанс (defaults из плана, host может ужесточить; не ослаблять меньшие
  локальные пределы).
- Фиксация содержимого задания при приёме; отмена/очистка только созданных
  этой попыткой ресурсов; освобождение handles перед удалением.
- Явный режим постоянного workspace (эксклюзивное владение), без тихого
  изменения существующего поведения.
- Тесты с временными каталогами и SHA256 pristine media, отсутствие файлов/образов,
  readonly/нехватка места, отмена копирования, alias-копия, изоляция двух сеансов.

Критерии: `dotnet build Besm6.sln -c Release` (0 warnings), целевые тесты
Session/Runtime зелёные; существующие Web/TUI staging-тесты не ослаблены.

### D. Android: очередь ОС, импорт ресурсов, lifecycle (агент: general)

Зависимости: A (очередь) и C (staging/квоты) по контрактам; можно начинать
UI-каркас на `LaunchPresetService` до завершения C.

Владелец путей:
- `src/Besm6.Android/**`
- `tests/Besm6.Android.Tests/**`

Задача:
- Подключить `LaunchPresetService`/`LaunchPlanner` к `MainViewModel`/UI:
  4 сценария (Hosted по умолчанию, ОС Дубна, ОС Диспак, самостоятельная
  машина), показ плана/ограничений (JIT недоступен, hardware debug запрещён).
- Подключить локальный исполнитель к очереди обеих ОС: несколько файлов
  (системный выбор/импорт), приём до загрузки/во время/после опустошения,
  `KeepOsReady`, app-private workspace, прогресс/отмена копирования больших
  образов, квоты и ошибки нехватки места как настройка/импорт (без hosted-fallback).
- Lifecycle: уход в фон/возврат/повторное подключение/потеря процесса;
  не обещать сохранение после убийства процесса.
- Linked-source тесты обновить; сборка APK — если появится workload; иначе
  явно зафиксировать блокер (`dotnet workload list` пуст).

Критерии: `dotnet test tests/Besm6.Android.Tests -c Release` зелёные;
отчёт с результатом `dotnet build src/Besm6.Android/Besm6.Android.csproj -c Release`
(успех или точная ошибка отсутствия workload); никаких лицензионных образов
в репозитории.

## Волна 3 — Web и TUI UX (после A; могут идти параллельно)

### E. TUI: сценарии, план, единая очередь (агент: general)

Владелец путей: `src/Besm6.Tui/**`, `tests/Besm6.Tui.Tests/**`.

Задача:
- Первый уровень: 4 сценария + «Расширенные конфигурации» на основе
  `MachineProfileCatalog`/`LaunchPlanner`, без строковых legacy-ID условий в
  новой логике; старые ID читаются адаптером.
- Перед запуском показывать итог плана (ОС/hosted, модель, память/устройства,
  темп, JIT, лимиты, поведение после очереди); недоступные опции — с причиной.
- Единая очередь: множественное добавление до/во время/после drain, статусы,
  `pause-queue`/`resume-queue`, удаление pending, `KeepOsReady`; очередь
  привязана к сеансу, смена профиля не загружает пример и не сбрасывает сеанс.
- Задействовать команды/модели задачи A.
- Тесты: обновить/добавить детерминированные тесты модели TUI; тяжёлый
  `TuiLiveOsTests` прогнать отдельно, при падении testhost — зафиксировать.

Критерии: `dotnet build Besm6.sln -c Release`; `tests/Besm6.Tui.Tests` зелёные
(или точный список среды); ручной/скриптовый прогон live-flow Дубны и Диспака.

### F. Web: сценарии, план, очередь, доверенная проверка (агент: general)

Владелец путей: `src/Besm6.AspNetCore.Web/**`,
`tests/Besm6.AspNetCore.Web.Tests/**`, `tools/Besm6.Web.UiChecks/**`.

Задача:
- 4 сценария + расширенные в UI, показ итогового плана/ограничений
  (explain на доверенной стороне, не только JS).
- Единая очередь обеих ОС: множественное добавление, статусы, pause/resume,
  удаление pending, `KeepOsReady`; очередь принадлежит `SessionId`, а не
  dropdown; убрать `liveOs`/строковые ID-условия из новой логики.
- Сохранить ru/en, устройства, редактор, существующий протокол через адаптер.
- Тесты: `SessionState`/hub-маршрутизация очереди, explain, два независимых
  Web-сеанса; браузерные сценарии — по актуальной инструкции `Besm6.Web.UiChecks`.

Критерии: полный `dotnet build Besm6.sln -c Release`; Web-тесты зелёные
(учесть падения testhost — фиксировать отдельно); UI-checks отчёт.

## Волна 4 — регрессия, уборка, документация (после A–F)

### G. Регрессионная приёмка (агент: tester)

Владелец путей: только тестовые файлы
`tests/Besm6.Runtime.Tests/**`, `tests/Besm6.Tui.Tests/**`,
`tests/Besm6.AspNetCore.Web.Tests/**`, `tools/Besm6.Web.UiChecks/**`.

Задача:
- Сквозной сценарий раздела 12.3 для каждой ОС: A/B заранее, C при загрузке,
  D во время A (checkpoint), E после drain, повторное опустошение/пополнение;
  один boot, один экземпляр, монотонные счётчики, отсутствие hosted-сервисов,
  неизменность pristine media; без удержания — явный отказ поздней подаче.
- Варианты ошибок: плохая колода/лента, ошибка задания, бюджет/timeout,
  stop при активном задании, ошибка устройства; без автоповторов.
- Функциональная/аппаратная модели, `original` smoke, JIT off/on на допустимых
  путях; не требовать равенства шкал между моделями.
- Прогнать целевые и полные наборы по одному проекту, отдельно тяжёлые тесты;
  зафиксировать passed/failed/skipped/inconclusive и известную проблему testhost.

Критерии: отчёт с точными командами/результатами и списком непроверенного;
никаких ослаблений ожиданий.

### H. Уборка и финальный отчёт (агент: cleaner, затем general)

Владелец путей: только точечные правки в затронутых файлах; документация —
`README.md`, `docs/modes-and-media.md`, `docs/architecture/`.

Задача:
- Проверить отсутствие мёртвого кода/хвостов миграции, лишних `using`,
  предупреждений; `dotnet build Besm6.sln -c Release` — 0 warnings.
- Обновить раздел 15 плана/README таблицей возможностей и точными результатами.
- Убедиться, что пользовательские PDF/PPTX и `launchSettings.json` не попали
  в изменения; не делать `git push` без явной просьбы.

Критерии: чистый diff по задаче, финальный отчёт с командами, результатами,
блокерами (Android workload, testhost, DISPAK 00:xx) и способом отката.

## Быстрая очередь (quick wins)

Статус на 2026-12-24: **QW1–QW4 выполнены** (workspace/квоты для прямых upload/media-путей Web/TUI, host-tightening квот в Worker, legacy `Command("start")` через доверенный план, known issues в документации). **QW5 выполнен**: полный `Besm6.Web.UiChecks` — **88 PASS / 0 FAIL**; починены `media-mount-and-disassembly`, `dhrystone-*`, `live-updates-*`, `drop-upload-and-tabs`, `auto-refresh-toggle` (ручной `ForceSnapshot` с отдельным 1-секундным лимитом, тест в `WorkerTests`). Добавлена проверка `dhrystone-parallel-sessions` (два Dhrystone одновременно в независимых веб-сессиях). Полный `dotnet test Besm6.sln -c Release` одним процессом прошёл: Exit=0, 3989 passed / 397 skipped (плюс добавленный позже отдельный TUI-тест — 50/50).

Не требуют внешних блокеров (Android workload, исходник гостя DISPAK, тяжёлые прогоны):

- **QW1. Прямые upload-пути Web/TUI → workspace/квоты.**
  `EmulatorHub` (`SubmitLiveJob`, `QueueJob`, `UploadMedia`) и `TuiSessionClient`
  (`SubmitLiveJobFileAsync`, `UploadMedia`) сейчас пишут `media-*.bin` напрямую;
  перевести на `SessionResourceWorkspace`/квоты и фиксацию контента, не ломая
  legacy-сигнатуры. Тесты: квота `.dub`/staged, очистка только своих файлов,
  исходный файл не меняется. Зона: `src/Besm6.AspNetCore.Web/**`, `src/Besm6.Tui/**`,
  соответствующие тесты.
- **QW2. Host-tightening квот в Worker.**
  Пробросить `HostQuotaPolicy`/`SessionCoordinatorOptions.FromHostPolicy` в
  `WorkerSession` (новое поле `WorkerCommand` с дефолтом), проверить, что host
  может ужесточить, но не ослабить default-квоты; тесты в `Besm6.Session.Tests`.
  Зона: `src/Besm6.Session/Worker/**`, `Protocol/WorkerMessage.cs`, тесты.
- **QW3. Legacy `EmulatorHub.Command("start")` через доверенный путь.**
  Оставить совместимый адаптер, но провести старт через `SessionState.StartAsync`/
  объяснение плана, чтобы не было обходной клиентской сборки; тест адаптера.
  Зона: `src/Besm6.AspNetCore.Web/Hubs/EmulatorHub.cs`, `Sessions/**`, тесты Web.
- **QW4. Known issues и финальная документация.**
  Зафиксировать в README/`docs/modes-and-media.md`/разделе 15: DISPAK при часе
  хоста `00:xx` (гость; хост-упаковка корректна), Android workload-блокер,
  полный список проверок/непроверенного; актуализировать статусы G/H.
  Зона: только `README.md`, `docs/**`.
- **QW5 (запуск, не код).** Полный `Besm6.Web.UiChecks` (тяжёлые сценарии) и
  `dotnet test` по проектам в эксклюзивном запуске; зафиксировать точные
  результаты в разделе 15.

## Порядок запуска

1. Сейчас: **A** (`general`) + **B** (`researcher`) параллельно.
2. После A: **C** (`general`), затем **D** (`general`) — или D параллельно,
   если сборки не пересекаются по времени.
3. После A: **E** (`general`) и **F** (`general`) параллельно.
4. После A–F: **G** (`tester`), затем **H** (`cleaner`/`general`), финальный
   `dotnet build Besm6.sln -c Release` и `dotnet test` по проектам.
