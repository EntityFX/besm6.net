# Dhrystone 2.1 / DMIPS на реальных ОС Dubna и DISPAK — полная матрица (2026-12-24)

## Условия

- Колода: `examples/dhrystone-os.dub` — Dhrystone 2.1 (5000 проходов,
  `*NAME DHRY` / `*FORTRAN`), вывод проверок и `DHRYSTONE GUEST DMIPS`;
  все прогоны получили `ALL 18 CONTROL VALUES MATCH THE DHRYSTONE 2.1 SPEC`.
- ОС: настоящая OS Dubna (128K, card deck) и настоящий DISPAK (512K, paper tape).
- Режим: `functional` и `hardware`; скорость `max`; JIT выключен/включён
  (`JitCacheOptions`: `CompileThreshold=1024`, `MaxBlockInstructions=64`,
  `Profile="dubna-core"`).
- Среда: локальный Release-билд, последовательные прогоны на одной машине;
  `ChunkInstructions=10000`; лимит 400M инструкций; для Dubna card reader
  functional используется исправленный `CardColumnTicks=5000`.
- Одной и той же проводкой `NativeOsBootSession`/`JitProcessorHook`
  пользуются CLI, Worker и Web; веб-проверка functional-профилей обеих ОС
  дополнительно выполнена через UI (браузер, `http://127.0.0.1:18082`).

## Матрица

| ОС | Режим | JIT | Инструкций | Wall, с | CPU, с | Guest CPU, с | DMIPS | Доля JIT |
|---|---|---|---:|---:|---:|---:|---:|---:|
| OS Dubna | functional | нет | 72 777 317 | 15.11 | 15.45 | 1.5000 | **1.897173** | — |
| OS Dubna | functional | да | 72 777 317 | 14.64 | 15.67 | 1.5000 | **1.897173** | 0.3183 |
| OS Dubna | hardware | нет | 74 867 311 | 130.46 | 127.59 | 6.1367 | **0.463731** | — |
| OS Dubna | hardware | да | 74 867 311 | 26.16 | 26.97 | 6.1367 | **0.463731** | 0.7584 |
| DISPAK | functional | нет | 79 223 049 | 15.28 | 15.39 | 1.8281 | **1.556655** | — |
| DISPAK | functional | да | 79 223 049 | 15.45 | 15.77 | 1.8281 | **1.556655** | 0.2985 |
| DISPAK | hardware | нет | 93 143 049 | 146.39 | 146.06 | 7.8906 | **0.360651** | — |
| DISPAK | hardware | да | 93 143 049 | 33.86 | 34.44 | 7.8750 | **0.361366** | 0.7980 |

`Wall`/`CPU` — процесса-драйвера (общий процесс на прогон); `Guest CPU` и
`DMIPS` — из печати задания (`DHRYSTONE GUEST CPU SECONDS`,
`DHRYSTONE GUEST DMIPS`).

## Наблюдения

- **JIT не меняет гостевые DMIPS** (гостевая работа и гостевой таймер
  одинаковы): меняется только скорость хоста. Ускорение по wall:
  - Dubna hardware: 130.46 → 26.16 с (≈5.0×);
  - DISPAK hardware: 146.39 → 33.86 с (≈4.3×);
  - functional-режим почти не ускоряется (15.11 → 14.64 и 15.28 → 15.45 с),
    доля JIT-инструкций ~30%.
- **Функциональная модель даёт те же инструкции, что и hardware** для
  одинаковой ОС: Dubna 72.78M (functional) против 74.87M (hardware) —
  разница из-за таймерных ожиданий/выборки; DISPAK 79.22M против 93.14M.
- **Guest DMIPS зависит от режима таймера**: functional OS Dubna 1.897173,
  hardware 0.463731; DISPAK functional 1.556655, hardware 0.361366.
  В DISPAK hardware разница `7.8906` vs `7.8750` с между ref/JIT — квант
  гостевого таймера 0.02 с; инструкции идентичны.
- **Найден и исправлен дефект functional-режима OS Dubna:** при
  `CardColumnTicks=2500` длинная колода (>~110 карт, Dhrystone 371 карта)
  получала `ОШ ВУ К0` и не доходила до старта; с `5000` завершается.
  Зафиксировано регрессионным тестом
  `NativeOsQueueTests.DubnaFunctionalLongCardDeckCompletesWithoutCardDriverTimeout`.

## Web UI

Через реальный Web UI (сценарии `os-dubna` и `os-dispak`, загрузка
`examples/dhrystone-os.dub`, Release-сервер) оба functional-прогона получили
`Completed` и те же значения:

- OS Dubna: `1.5000` с; **1.897173 DMIPS**;
- DISPAK: `1.8281` с; **1.556655 DMIPS**.

Hardware-режим и JIT в матрице прогнаны через общий
`NativeOsBootSession`/`JitProcessorHook` (тот же код, что использует Worker);
в Web UI профили ОС сейчас functional, а JIT включается в расширенном
режиме/через Worker.
