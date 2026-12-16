# Дополнительные JIT-бенчмарки native OS Dubna Hardware (2026-12-16)

Дата: 2026-12-16  
Репозиторий: `C:\projects\besm6.net`  
Связанные отчёты: `reports/extracode-timing-verification-2026-12-16.md` §11,
`reports/physical-timing-fidelity-research-2026-12-16.md` §7.

> **Обновление после физического исправления буфера.** Таблицы ниже сняты
> заново после приведения попадания в буфер к 330 нс (ТО-IX §4.2; ранее было
> 100 нс). Из-за этого гостевые времена и рейтинги native Hardware стали
> медленнее, а число инструкций/финальное состояние ОС в некоторых прогонах
> изменились из-за тайминг-зависимых прерываний загрузки/компиляции; пары
> ref/JIT по-прежнему детерминированно совпадают между собой. Прежние числа
> до исправления буфера сохранены в истории git и непригодны для сравнения.

## 1. Условия

- машина: native OS Dubna (`dubna128k`, `executionModel=hardware`, `speed=max`,
  профиль такта `book110`, профиль устройств `transcript`);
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
- все 16 прогонов (8 бенчмарков × ref/JIT) запускались параллельно на
  8-ядерном хосте; поэтому wall/CPU time включают конкуренцию и служат только
  для оценки порядка ускорения JIT, а не как изолированный бенчмарк хоста.
  Гостевые `hardwareNanoseconds`, рейтинги, память и листинг детерминированы.

## 2. Результаты

### 2.1. Whetstone native OS Dubna (FOREX)

| Метрика | Эталон (interpreter) | JIT (`--jit`) |
|---|---:|---:|
| success / cardJobCompleted | true / true | true / true |
| instructions | 238 917 313 | 238 917 313 |
| hardwareNanoseconds | 546 443 772 410 | 546 443 772 410 |
| wall, с (параллельно с другими) | 706.874 | 202.474 |
| CPU, с | 596.391 | 138.484 |
| host MIPS | 0.338 | 1.180 |
| memorySha256 | `A6900A46...E613A7` | совпадает |
| listing SHA-256 | `a8bfcb55...2eb92` | совпадает |
| outputLength / printerLines | 16 201 / 796 | совпадает |
| final K/A/Y/R | `661 / 0 / 0 / 4` | совпадает |
| GUEST CPU SECONDS | 87.6457 | 87.6457 |
| GUEST MWIPS | 0.912766 | 0.912766 |
| GUEST MFLOPS (geomean N1/N2/N6) | 0.372783 | 0.372783 |
| BAD CONTROL VALUES / ALL 8 MATCH | 0 / YES | 0 / YES |

JIT: `jitInstructionsExecuted=196 723 054`, `jitInstructionShare=0.8234`,
`hookCalls=11 165 585`, `exceptions=453`, `compilations=2 119`,
`invalidations=64 002`, `cacheEntries=15 351`, `compileMilliseconds=1 938.187`.

### 2.2. MPMFLOPS native, части 1–3

| Метрика | MPM 2 ops (1): ref / JIT | MPM 8 ops (2): ref / JIT | MPM 32 ops (3): ref / JIT |
|---|---:|---:|---:|
| instructions | 42 327 322 / 42 327 322 | 46 107 322 / 46 107 322 | 60 807 319 / 60 807 319 |
| hardwareNanoseconds | 190 798 533 565 / совпадает | 190 795 416 385 / совпадает | 228 879 861 865 / совпадает |
| wall, с | 168.121 / 44.170 | 186.701 / 41.888 | 298.043 / 78.690 |
| CPU, с | 123.438 / 29.016 | 138.266 / 31.031 | 204.406 / 56.453 |
| host MIPS | 0.252 / 0.958 | 0.247 / 1.101 | 0.204 / 0.773 |
| JIT share | 77.69% | 78.89% | 69.09% |
| memorySha256 | `4E362488...5453E6` / совпадает | `76308092...98FEBB` / совпадает | `319DEF9B...30B247` / совпадает |
| listing SHA-256 | `fd972541...d7e16c` / совпадает | `0e7fd8eb...389ba7a` / совпадает | `b92a64ce...f08bff5b` / совпадает |
| final K/A/Y/R | `23614 / 0 / 129742372077568 / 7` | `23641 / 3 / 3 / 7` | `23624 / 244091581366272 / 0 / 7` |
| GUEST CPU SECONDS | 2.1600 / 2.1600 | 4.3033 / 4.3033 | 12.6233 / 12.6233 |
| GUEST MFLOPS | 0.250000 / 0.250000 | 0.501936 / 0.501936 | 0.684447 / 0.684447 |
| BAD CONTROL VALUES | 0 / совпадает | 0 / совпадает | 0 / совпадает |

JIT-счётчики: part 1 — `jitInstructionsExecuted=32 882 594` (share 0.7769),
`hookCalls=2 491 238`, `exceptions=488`, `compilations=995`,
`invalidations=11 206`; part 2 — `36 375 159` (0.7889),
`hookCalls=2 772 936`, `exceptions=485`, `compilations=1 005`,
`invalidations=10 947`; part 3 — `42 012 995` (0.6909),
`hookCalls=5 357 628`, `exceptions=490`, `compilations=1 210`,
`invalidations=116 536`.

### 2.3. MemSpeed native, части 1–3

| Метрика | Mem copy (1): ref / JIT | Mem add (2): ref / JIT | Mem multiply-add (3): ref / JIT |
|---|---:|---:|---:|
| instructions | 92 487 333 / 92 487 333 | 100 717 333 / 100 717 333 | 101 327 333 / 101 327 333 |
| hardwareNanoseconds | 258 302 000 565 / совпадает | 258 281 649 675 / совпадает | 296 368 258 380 / совпадает |
| wall, с | 354.572 / 54.756 | 361.585 / 73.243 | 339.505 / 79.134 |
| CPU, с | 268.609 / 42.453 | 286.781 / 50.766 | 282.297 / 52.453 |
| host MIPS | 0.261 / 1.689 | 0.279 / 1.375 | 0.298 / 1.280 |
| JIT share | 89.12% | 89.60% | 89.47% |
| memorySha256 | `B74C6BDE...F1B8290` / совпадает | `1352A30D...AA1CE7D9` / совпадает | `05BFF645...D4CC927DC` / совпадает |
| listing SHA-256 | `ec3eda3a...8a5edcf9b8` / совпадает | `74375ec2...a4ca7c` / совпадает | `b2978825...3281e134` / совпадает |
| final K/A/Y/R | `29818 / 6891 / 6891 / 4` | `767 / 1099511627776 / 1099511627776 / 7` | `2133 / 140737471972864 / 140737488355328 / 4` |
| GUEST CPU SECONDS | 25.3133 / 25.3133 | 29.8367 / 29.8367 | 32.9000 / 32.9000 |
| GUEST MB/S | 1.941743 / 1.941743 | 2.471054 / 2.471054 | 2.240973 / 2.240973 |
| BAD ELEMENTS / ALL MATCH | 0 / YES | 0 / YES | 0 / YES |

JIT-счётчики: copy — `jitInstructionsExecuted=82 420 501` (share 0.8912),
`hookCalls=3 514 461`, `exceptions=427`, `compilations=916`,
`invalidations=8 983`; add — `90 239 293` (0.8960), `hookCalls=3 857 389`,
`exceptions=427`, `compilations=922`, `invalidations=9 028`; multiply-add —
`90 653 492` (0.8947), `hookCalls=3 999 600`, `exceptions=428`,
`compilations=933`, `invalidations=8 916`.

### 2.4. Dhrystone 2.1 native (5000 проходов)

| Метрика | Эталон (interpreter) | JIT (`--jit`) |
|---|---:|---:|
| success / cardJobCompleted | true / true | true / true |
| instructions | 74 877 311 | 74 877 311 |
| hardwareNanoseconds | 270 048 985 835 | 270 048 985 835 |
| wall, с (параллельно с другими) | 257.947 | 73.394 |
| CPU, с | 210.781 | 48.875 |
| host MIPS | 0.290 | 1.020 |
| memorySha256 | `DEE6BED3...D856C4D6` | совпадает |
| listing SHA-256 | `00f8a5cb...A63523299` | совпадает |
| final K/A/Y/R | `23760 / 0 / 0 / 4` | совпадает |
| ALL 18 CONTROL VALUES MATCH | YES | YES |
| DHRYSTONE GUEST CPU SECONDS | 6.1367 | 6.1367 |
| DHRYSTONE GUEST DMIPS | 0.463731 | 0.463731 |

JIT: `jitInstructionsExecuted=56 876 836`, `jitInstructionShare=0.7596`,
`hookCalls=4 604 092`, `exceptions=503`, `compilations=1 654`,
`invalidations=44 791`.

## 3. Выводы

- После исправления буфера (330 нс) все восемь native OS Dubna Hardware
  бенчмарков завершаются `cardJobCompleted=true`, контрольные значения и
  гостевые формулы проходят; в каждой паре ref/JIT совпадают `instructions`,
  `hardwareNanoseconds`, `memorySha256`, листинг, контрольные значения и
  финальное состояние. JIT меняет только время хоста.
- На этих нагрузках opt-in JIT даёт примерно **2.0–6.5×** по CPU time и
  **2.0–4.5×** по wall time при доле JIT-инструкций 69–90% (измерено при
  параллельной фоновой нагрузке; для изолированных чисел нужен отдельный
  прогон). В `original` hosted JIT по-прежнему не исполняет блоки.
- Числа `GUEST ...` — результат аппаратной временной модели Besm6.Net с
  буфером 330 нс, а не измерение физической БЭСМ-6. Прежние результаты с
  буфером 100 нс были оптимистичнее и заменены; Whetstone native HW изменился
  с 78.8617 с / 1.014435 MWIPS до **87.6457 с / 0.912766 MWIPS**.
- Все 8 контрольных значений Whetstone, 18 Dhrystone, BAD ELEMENTS MPM/MemSpeed
  равны нулю; канонические SHA-256 образов ОС до/после не изменились.
