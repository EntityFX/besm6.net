# Бенчмарки с учётом JIT (2026-12-16)

Дата: 2026-12-16  
Репозиторий: `C:\projects\besm6.net` (после исправления таймингов `6f4be71` и
физического аудита 2026-12-16: буфер 330 нс, hosted 4+4+8, математика
55–90 мкс; таблица `original` переснята, native Hardware — в
`reports/hardware-os-benchmarks-2026-12-16.md`).
Инструмент: `tools/WhetstoneJitProbe`, `threshold=1024`, `max-block=64`,
`--machine-model dubna` для hosted-режимов, `--machine-model hardware` для
native OS Dubna Hardware. Колоды — штатные `examples/*-forex.dub` (для частей
2/3 заменено `data kpart/1/` на нужную часть). JIT включается только флагом
`--jit`; при отсутствии флага `Processor.GuestJitHook == null`.

## 1. Hosted Dubna, `max`: один и тот же гостевой результат, разное время хоста

Для `max` JIT не меняет гостевые секунды/рейтинги (в таблице один общий
результат), но меняет время хоста:

| Бенчмарк | Гостевой результат | Wall ref / JIT, с | CPU ref / JIT, с | Ускорение CPU | JIT share |
|---|---:|---:|---:|---:|---:|
| Whetstone | 17.9660 с; 4.452855 MWIPS; 1.254043 MFLOPS | 9.625 / 3.072 | 9.688 / 3.359 | 2.88× | 89.2% |
| Dhrystone 2.1 (5000) | 1.0600 с; 2.684679 DMIPS | 2.265 / 2.063 | 2.359 / 2.141 | 1.10× | 44.2% |
| MemSpeed copy (1) | 3.2800 с; 14.985366 MB/s | 2.025 / 0.960 | 2.125 / 1.078 | 1.97× | 88.0% |
| MemSpeed add (2) | 4.1000 с; 17.982439 MB/s | 3.252 / 1.057 | 3.297 / 1.219 | 2.71× | 89.4% |
| MemSpeed multiply-add (3) | 6.9800 с; 10.562751 MB/s | 2.802 / 1.039 | 2.875 / 1.172 | 2.45× | 90.4% |
| MP-MFLOPS 2 ops (1) | 0.4400 с; 1.227273 MFLOPS | 0.921 / 0.727 | 1.000 / 0.750 | 1.33× | 55.1% |
| MP-MFLOPS 8 ops (2) | 1.1400 с; 1.894737 MFLOPS | 1.118 / 0.928 | 1.219 / 0.953 | 1.28× | 64.4% |
| MP-MFLOPS 32 ops (3) | 3.9400 с; 2.192893 MFLOPS | 2.219 / 1.193 | 2.313 / 1.375 | 1.68× | 73.5% |

Инструкций во всех запусках `max` ref/JIT одинаково от 6 893 149 до
105 244 042 (различаются только несколько счётчиков из-за отладочного
FOREX-окружения, не влияя на результат); `memorySha256` и листинг совпадают.

## 2. Hosted Dubna, `virtual`: гостевой рейтинг считается по часам хоста

В `virtual` гостевой `CTIME` намеренно читает host elapsed, поэтому JIT
ускоряет и рейтинг. Абсолютные значения зависят от хоста и кванта 20 мс
(особенно MP-MFLOPS 2 ops: 40 мс — два кванта).

| Бенчмарк | Ref: время, с / рейтинг | JIT: время, с / рейтинг | Wall ref / JIT, с | JIT share |
|---|---:|---:|---:|---:|
| Whetstone | 7.9200 / 10.101010 MWIPS | 2.2480 / 35.587189 MWIPS | 9.494 / 4.074 | 89.2% |
| Dhrystone 2.1 | 0.5800 / 4.906482 DMIPS | 0.4800 / 5.928666 DMIPS | 2.525 / 2.069 | 44.2% |
| MemSpeed copy (1) | 1.5600 / 31.507692 MB/s | 0.2800 / 175.542857 MB/s | 2.399 / 0.961 | 88.0% |
| MemSpeed add (2) | 1.6800 / 43.885714 MB/s | 0.3200 / 230.400000 MB/s | 2.523 / 0.965 | 89.4% |
| MemSpeed multiply-add (3) | 2.1000 / 35.108571 MB/s | 0.5600 / 131.657143 MB/s | 3.016 / 1.325 | 90.4% |
| MP-MFLOPS 2 ops (1) | 0.1200 / 4.500000 MFLOPS | 0.0400 / 13.500000 MFLOPS | 1.010 / 0.751 | 55.1% |
| MP-MFLOPS 8 ops (2) | 0.3600 / 6.000000 MFLOPS | 0.1800 / 12.000000 MFLOPS | 1.295 / 1.212 | 64.4% |
| MP-MFLOPS 32 ops (3) | 1.1600 / 7.448276 MFLOPS | 0.5200 / 16.615385 MFLOPS | 1.970 / 1.211 | 73.5% |

MFLOPS Whetstone `virtual`: ref 3.311550, JIT 9.621966.

## 3. Hosted Dubna, `original`: JIT сейчас не исполняет блоки

При `--speed original` `HostedOriginalTiming` подписывается на
`TraceInstruction`/`InstructionExecuted`, поэтому hook не получает быстрый
путь: `jitInstructionsExecuted = 0`, `jitInstructionShare = 0`, время хоста и
гостевые результаты совпадают с интерпретатором (плюс pacing):

| Бенчмарк | Guest CPU seconds | Рейтинг original |
|---|---:|---:|
| Whetstone | 98.8600 | 0.809225 MWIPS (0.375028 MFLOPS) |
| Dhrystone 2.1 | 4.1000 | 0.694088 DMIPS |
| MemSpeed copy (1) | 7.9400 | 6.190428 MB/s |
| MemSpeed add (2) | 15.3200 | 4.812533 MB/s |
| MemSpeed multiply-add (3) | 16.1400 | 4.568030 MB/s |
| MP-MFLOPS 2 ops (1) | 1.0000 | 0.540000 MFLOPS |
| MP-MFLOPS 8 ops (2) | 3.2600 | 0.662577 MFLOPS |
| MP-MFLOPS 32 ops (3) | 12.4400 | 0.694534 MFLOPS |

Значения пересняты после исправления физических допущений (буфер 330 нс,
теневые буферы 4+4+8, математика 55–90 мкс) и переснятой калибровки
`originalTimeFactor=0.613647`, `originalMathFactor=1.736145`; точный
непрерывный итог Whetstone 98.85496 с / 0.809266 MWIPS, расхождение с гостевым
20-мс выводом — квантование CTIME. Остальные рейтинги изменились вслед за
общим `ModelTimeFactor`, поскольку подгонка по-прежнему выполнена только по
Whetstone. Wall ref/JIT для `original` практически одинаков; JIT-хук в этом
режиме является no-op/fallback, а не ускорением (в `original` блоки JIT не
исполняются: `jitInstructionsExecuted=0`, `jitInstructionShare=0`).

### 3.1. Buffered Dubna (`--machine-model buffered`, `max`)

Все 8 бенчмарков, гостевой результат ref = JIT:

| Бенчмарк | Гостевой результат | Wall ref / JIT, с | CPU ref / JIT, с | JIT share |
|---|---:|---:|---:|---:|
| Whetstone | 17.9660 с; 4.452855 MWIPS | 11.954 / 9.783 | 11.969 / 9.703 | 89.5% |
| Dhrystone 2.1 | 1.0600 с; 2.684679 DMIPS | 2.978 / 3.792 | 3.109 / 4.063 | 46.2% |
| MemSpeed copy (1) | 3.2800 с; 14.985366 MB/s | 2.741 / 2.005 | 2.719 / 2.188 | 88.8% |
| MemSpeed add (2) | 4.1000 с; 17.982439 MB/s | 2.803 / 2.252 | 2.906 / 2.438 | 90.1% |
| MemSpeed multiply-add (3) | 6.9800 с; 10.562751 MB/s | 3.833 / 2.426 | 3.859 / 2.594 | 91.0% |
| MP-MFLOPS 2 ops (1) | 0.4400 с; 1.227273 MFLOPS | 1.210 / 1.659 | 1.281 / 1.719 | 57.9% |
| MP-MFLOPS 8 ops (2) | 1.1400 с; 1.894737 MFLOPS | 1.756 / 1.617 | 1.813 / 1.703 | 66.5% |
| MP-MFLOPS 32 ops (3) | 3.9400 с; 2.192893 MFLOPS | 2.614 / 2.628 | 2.719 / 2.875 | 74.6% |

На коротких задачах (Dhrystone, MP-MFLOPS 2 ops) JIT в buffered-профиле
медленнее интерпретатора из-за накладных расходов адаптера/компиляции; это
ожидаемое свойство opt-in JIT, а не ошибка тайминга.

### 3.2. Supervisor-functional (hosted supervisor, mapped memory), Whetstone `max`

Полный Whetstone на том же хосте: ref 26.024 с (CPU 25.938 с), JIT 18.016 с
(CPU 17.844 с), ускорение CPU 1.45×, JIT share 89.5%; гостевой результат и
`memorySha256 = 6037B6E0...E124E5B088` совпадают: 17.9660 с / 4.452855 MWIPS /
1.254043 MFLOPS. Полная матрица всех 8 бенчмарков для supervisor-functional
не снималась.

### 4.1. Native OS Dubna Functional + JIT (`--machine-model native-functional`, `max`)

Для всех завершившихся задач гостевой результат, `memorySha256`, листинг и
финальное состояние ref/JIT совпадают:

| Бенчмарк | Гостевой результат (ref = JIT) | Wall ref / JIT, с | CPU ref / JIT, с | JIT share |
|---|---:|---:|---:|---:|
| Whetstone | 19.1247 с; 4.183079 MWIPS; 1.936679 MFLOPS | 49.229 / 38.551 | 49.063 / 39.891 | 65.2% |
| MemSpeed copy (1) | 6.0133 с; 8.173836 MB/s | 50.894 / 41.158 | 31.172 / 24.000 | 65.7% |
| MemSpeed add (2) | 6.8733 с; 10.726673 MB/s | 52.071 / 44.028 | 33.828 / 26.375 | 67.7% |
| MemSpeed multiply-add (3) | 6.8733 с; 10.726673 MB/s | 53.499 / 43.650 | 33.766 / 26.563 | 67.7% |
| MP-MFLOPS 2 ops (1) | 0.4533 с; 1.191176 MFLOPS | 29.419 / 30.841 | 15.281 / 15.250 | 20.7% |
| MP-MFLOPS 8 ops (2) | 0.8500 с; 2.541176 MFLOPS | 33.466 / 30.348 | 16.578 / 16.031 | 25.9% |
| MP-MFLOPS 32 ops (3) | 2.3200 с; 3.724138 MFLOPS | 39.545 / 38.220 | 22.203 / 19.922 | 36.0% |

Dhrystone 2.1 в native-functional не завершился за 600 млн инструкций
(card job timeout в функциональном владельце; ref и JIT шли одинаково до
лимита) — это ограничение native-functional тракта, а не расхождение JIT.
JIT здесь ускоряет только часть блоков (share 20–68%), поэтому на коротких
MP-MFLOPS выигрыш мал.

## 4. Native OS Dubna Hardware: JIT даёт точное совпадение с эталоном

Для native Hardware измерены JIT/ref пары (полные данные —
`reports/whetstone-hardware-os-evidence-2026-12-16.md` §2.4–2.5,
`reports/hardware-os-benchmarks-2026-12-16.md`, артефакты
`results-physical-fix`): Whetstone, Dhrystone, MP-MFLOPS parts 1–3, MemSpeed
parts 1–3. Во всех парах совпадают `instructions`, `hardwareNanoseconds`,
`memorySha256`, листинг, контрольные значения и финальное состояние; JIT
меняет только wall/CPU хоста. После исправления буфера 330 нс Whetstone native
Hardware даёт 87.6457 с / 0.912766 MWIPS / 0.372783 MFLOPS (ref=JIT).

## 5. Ограничения

- Hosted `max` использует legacy-модель тактов (`Besm6Timing`), hosted
  `original` — статистическую книжную модель, native Hardware — независимую
  аппаратную шкалу 110 нс; это разные временные базы, их рейтинги нельзя
  смешивать как одну «скорость БЭСМ-6».
- `virtual` зависит от хоста и кванта таймера; сравнение ref/JIT в этой таблице
  сделано на одном хосте и одном запуске, а не как медиана.
- JIT share 44–55% на Dhrystone/MP-MFLOPS 2 ops означает, что заметная часть
  коротких вычислений приходится на fallback/неподдерживаемые участки и
  накладные расходы компиляции/вызовов hook, поэтому ускорение там меньше.
