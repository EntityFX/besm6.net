# Дополнительные JIT-бенчмарки native OS Dubna Hardware (2026-12-16)

Дата: 2026-12-16  
Репозиторий: `C:\projects\besm6.net`  
Связанный отчёт: `reports/extracode-timing-verification-2026-12-16.md` §11.

## 1. Условия

- машина: native OS Dubna (`dubna128k`, `executionModel=hardware`, `speed=max`);
- загрузка ОС: холодный старт с канонических образов
  `C:\projects\os-dubna\BUILD\data\base` (read-only; SHA-256 проверены до/после);
- инструмент: `tools/WhetstoneJitProbe` (тот же тракт, что и Whetstone-прогон
  в `reports/whetstone-hardware-os-evidence-2026-12-16.md` §2.4);
- колоды: адаптированные под `*FORTRAN` (Дубна Фортран) в
  `C:\Users\sysadm\AppData\Local\Temp\opencode\bench-hw-jit\`:
  `mpm1.dub` (MPMFLOPS part 1: 2 операции/слово),
  `mem1.dub` (MemSpeed part 1: копирование массива),
  `dhrystone.dub` (Dhrystone 2.1, 5000 проходов, 18 контрольных значений);
- команда: `--machine-model hardware --speed max --limit 0` и та же команда с
  `--jit` для JIT-пары;
- прогоны выполнены после исправления таймингов (единая книжная шкала 110 нс,
  вход экстракода 7 тактов). MPMFLOPS/MemSpeed/Dhrystone ref/JIT выполнялись
  последовательно на 8-ядерном хосте; часть wall time пересекалась с
  Whetstone-прогоном, поэтому для оценки ускорения используйте и CPU seconds.

## 2. Результаты

### 2.1. MPMFLOPS native, part 1

| Метрика | Эталон (interpreter) | JIT (`--jit`) |
|---|---:|---:|
| success / cardJobCompleted | true / true | true / true |
| instructions | 42 247 322 | 42 247 322 |
| hardwareNanoseconds | 186 342 624 550 | 186 342 624 550 |
| wall, с | 94.097 (вызов 96.38) | 25.981 (вызов 28.86) |
| CPU, с | 87.188 | 23.469 |
| host MIPS | 0.449 | 1.626 |
| memorySha256 | `C5F2FEB2...E19B61` | совпадает |
| listing SHA-256 | `76ed3e03...5ef21872` | совпадает |
| final K/A/Y/R | `23752 / 0 / 0 / 4` | совпадает |
| GUEST CPU SECONDS | 2.0100 | 2.0100 |
| GUEST MFLOPS | 0.268657 | 0.268657 |
| BAD CONTROL VALUES / ALL SAME | 0 / YES | 0 / YES |

JIT: `jitInstructionsExecuted=32 966 150`, `jitInstructionShare=0.7803`,
`hookCalls=2 454 674`, `exceptions=473`, `compilations=968`,
`invalidations=10 965`.

### 2.2. MemSpeed native, part 1

| Метрика | Эталон (interpreter) | JIT (`--jit`) |
|---|---:|---:|
| success / cardJobCompleted | true / true | true / true |
| instructions | 92 427 333 | 92 427 333 |
| hardwareNanoseconds | 254 085 058 950 | 254 085 058 950 |
| wall, с | 236.283 (вызов 237.82) | 34.488 (вызов 37.31) |
| CPU, с | 210.016 | 34.328 |
| host MIPS | 0.391 | 2.680 |
| memorySha256 | `30C3FD50...F1161E` | совпадает |
| listing SHA-256 | `fdf3789f...71512b` | совпадает |
| final K/A/Y/R | `2105 / 2 / 6610 / 4` | совпадает |
| GUEST CPU SECONDS | 23.2667 | 23.2667 |
| GUEST MB/S | 2.112550 | 2.112550 |
| BAD ELEMENTS / ALL VALUES MATCH | 0 / YES | 0 / YES |

JIT: `jitInstructionsExecuted=82 435 581`, `jitInstructionShare=0.8919`,
`hookCalls=3 441 847`, `exceptions=418`, `compilations=920`,
`invalidations=8 782`.

### 2.3. MPMFLOPS native, части 2 и 3

| Метрика | MPMFLOPS 8 ops (2): ref / JIT | MPMFLOPS 32 ops (3): ref / JIT |
|---|---:|---:|
| instructions | 46 017 322 / 46 017 322 | 60 717 320 / 60 717 320 |
| hardwareNanoseconds | 186 325 095 405 / совпадает | 224 425 083 175 / совпадает |
| wall, с | 134.158 / 37.909 | 175.033 / 65.112 |
| CPU, с | 118.969 / 30.031 | 156.203 / 50.562 |
| host MIPS | 0.343 / 1.214 | 0.347 / 0.933 |
| JIT share | 78.91% | 69.19% |
| memorySha256 | `E1228886...A96640` / совпадает | `75823676...7629AA` / совпадает |
| final K | 23 709 / совпадает | 693 / совпадает |
| GUEST CPU SECONDS | 3.9767 / 3.9767 | 11.6500 / 11.6500 |
| GUEST MFLOPS | 0.543168 / 0.543168 | 0.741631 / 0.741631 |
| BAD CONTROL VALUES / ALL SAME | 0 / YES | 0 / YES |

MPM part 2 JIT: `jitInstructionsExecuted=36 311 085` (share 0.7891),
`hookCalls=2 729 844`, `exceptions=473`, `compilations=989`; part 3:
`jitInstructionsExecuted=42 008 623` (share 0.6919), `hookCalls=5 235 927`,
`exceptions=473`, `compilations=1 162`.

### 2.4. MemSpeed native, части 2 и 3

| Метрика | MemSpeed add (2): ref / JIT | MemSpeed multiply-add (3): ref / JIT |
|---|---:|---:|
| instructions | 100 667 333 / 100 667 333 | 100 677 333 / 100 677 333 |
| hardwareNanoseconds | 254 118 765 615 / совпадает | 254 104 593 005 / совпадает |
| wall, с | 233.639 / 58.303 | 244.032 / 63.473 |
| CPU, с | 217.547 / 47.094 | 223.734 / 49.625 |
| host MIPS | 0.431 / 1.727 | 0.413 / 1.586 |
| JIT share | 89.76% | 89.64% |
| memorySha256 | `1C51060F...9CA86D` / совпадает | `FBE2CE9F...09082E9` / совпадает |
| final K | 23 751 / совпадает | 814 / совпадает |
| GUEST CPU SECONDS | 27.5533 / 27.5533 | 30.5200 / 30.5200 |
| GUEST MB/S | 2.675829 / 2.675829 | 2.415727 / 2.415727 |
| BAD ELEMENTS / ALL VALUES MATCH | 0 / YES | 0 / YES |

JIT share MemSpeed add/multiply-add: 0.8976 / 0.8964; полные JIT-счётчики — в
`results-timing-fix`. Все native Hardware пары parts 1–3 завершились
`cardJobCompleted=true` и совпали с эталоном по состоянию, памяти, листингу и
аппаратному времени.

### 2.5. Dhrystone 2.1 native (5000 проходов)

| Метрика | Эталон (interpreter) | JIT (`--jit`) |
|---|---:|---:|
| success / cardJobCompleted | true / true | true / true |
| instructions | 74 727 311 | 74 727 311 |
| hardwareNanoseconds | 264 516 714 025 | 264 516 714 025 |
| wall, с | 135.369 (вызов 136.89) | 27.472 (вызов 28.87) |
| CPU, с | 133.438 | 27.703 |
| host MIPS | 0.552 | 2.720 |
| memorySha256 | `015CF027...1BDF03` | совпадает |
| listing SHA-256 | `7ec9e6af...0f382c8` | совпадает |
| final K/A/Y/R | `23640 / 3 / 3 / 7` | совпадает |
| ALL 18 CONTROL VALUES MATCH | YES | YES |
| DHRYSTONE GUEST CPU SECONDS | 5.5600 | 5.5600 |
| DHRYSTONE GUEST DMIPS | 0.511827 | 0.511827 |

JIT: `jitInstructionsExecuted=56 870 802`, `jitInstructionShare=0.7610`,
`hookCalls=4 532 473`, `exceptions=508`, `compilations=1 637`,
`invalidations=42 890`.

## 3. Выводы

- В каждом из бенчмарков JIT включается только опционально (`--jit`) и даёт
  точное побитовое совпадение с эталонным интерпретатором по инструкциям,
  аппаратному времени, памяти, листингу, контрольным значениям и финальному
  состоянию (включая JIT-пару MPMFLOPS/MemSpeed/Dhrystone и Whetstone §2.4).
- Ускорение native Hardware+OS JIT на этих нагрузках (Whetstone, Dhrystone,
  MPMFLOPS 1–3, MemSpeed 1–3) составляет примерно **2.7–6.8×** по wall time
  (**3.1–6.1×** по CPU time) при доле JIT-инструкций 69–90%; это ускорение
  хоста, а не изменение гостевого модельного времени.
- Все три задачи завершаются штатно (`cardJobCompleted=true`), а их
  контрольные значения проходят. Значения `GUEST ...` относятся к новой
  аппаратной временной базе после исправления таймингов и не сравниваются
  напрямую с прежними прогонами до 2026-12-16.
