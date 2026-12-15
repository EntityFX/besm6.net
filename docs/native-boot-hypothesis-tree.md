# Native Dubna boot/card — дерево гипотез и статистика

Рабочий леджер диагностики полной карты. Снимок: 2026-12-14, HEAD `8bab781`
+ независимые фазы 4–5 (device conformance). Обновлять при каждом
закрытии/открытии ветки; мёртвые ветки **не переоткрывать** без новых данных.

## Статус: ✅ КАРТА ДОСТИГНУТА (2026-12-14, `2fff81a`)

Полная нативная загрузка ОС Dubna в супервизорском режиме с нативным
`SupervisorIoController` и карточной задачей работает на чистых медиа:

```text
ПЛАНИРОВЩИК
А1Р
01В
Ш01:НЕLLО
0400-КШ01-00.00.18-НЕLLО
*NAME HELLO
```

- no-card: exit 0, Planner, plannerReached=true.
- card (probe): 1221 card/vu-событий, printer 77 строк (`*NAME HELLO`).
- card (CLI): exit 0, cardJobCompleted=true, листинг 88 строк (`*NAME HELLO`).
- tests: Processor 1676 / Runtime 1565 / Web 60 / CLI 52, 0 failed, 0 skipped.

Последние причины: `42dce75` `CONS_READY[0]/[1]` в `READY2`; `16a7854` tag-0 =
non-command с читаемыми операндами (промежуточный `efe8449` делал payload disk9
зоны 34 operand-invalid → ретрай/`МДСТОП30`); `2fff81a` ожидание job-end/листинга.
Плюс закрытые known-gaps `ad2a3e1` GRP_RAM_CHECK, `3a011bf` iintr, `f1531c0`
panel-exemption, `0e80df9` corr_stack, `db34625` AVOST, `efe8449`→`16a7854` tag-0,
`4f4b115` RMR.

## Фазы 1–5: закрытие остаточных пробелов (2026-12-14)

- ✅ **P8 / SPSW**: отчёт сравнения ошибался; эталон для right-half operand fault
  сохраняет `0x300` (`RIGHT|NEXT_RK`) + IRET `start+1` (right-half resume),
  left-half — `0x200` (left resume). C# совпадал; добавлен явный left-half
  регресс (`ba13983`, `8bab781`).
- ✅ **Деление/округление**: точный `au_divide` (42 итерации,
  right-normalization, overflow/underflow/RAU/векторы), `8bab781`.
- ✅ **ES-принтер (АЦПУ ЕС-7032/7033)**: KUS/state/ДРП/ДРМ, 128-символьная
  автопечать, reset, disconnected=NOT_READY; conformance-тесты.
- ✅ **Перфолента / перфокарты**: FS1500 reader (binary/text virtual cards,
  ENDA3, EOF detach, unknown commands ignored); PI card punch (2 units,
  control/write/read, READY2, PRP, 12-line phases, 3-card FIFO, output event);
  PL80 tape punch (2 units, READY2/PRP/busy/output bytes); отсутствующие
  устройства = not ready/no-op как в эталоне.
- ✅ **Serial/VIDI**: побитовый приём/передача по эталонному кадру (инвертированные
  7 бит, чётность, стоп); `MGRP |= GRP_SERIAL` при старте кадра; модельно-
  временная частота 300 Гц (`3333 µs` = 26,664 функциональных тика =
  3,333,000 ns hardware). Идле-коалесинг эталона с 250 Гц часов упрощён;
  консольный текст/карта не изменились.
- ✅ **CLC / ОСА / DKS / МГ**: CLC register output/move/status/PRP/MPRP-
  unmask; ОСА регистры (disabled default, enabled faults как в эталоне); DKS
  RAM/канал/статус/дверной звонок + selectable opcode 032 (`Ext32Enabled`);
  МГ3–МГ6 и ES-5017: standard-format tape transport (native 8+1024×50-bit
  zones, ES packed 6-byte short/long, TMK/moves/WTM/rewind/unload, read-only
  failure, ES error/count, MG6 format modes 2 erase-runoff / 3 synchrotrack and
  pending-zone write), media `kind:"tape"` unit 0..31. DKS: полный ring/
  BUFH/BUFS/system-request/terminal-area протокол, connect/disconnect, ввод/
  эхо/вывод через host API, `mux_clear` DKS semantics; сокеты/TMGU-транспорт
  не открываются. Физические gap/erase и прочие форматы лент не моделируются.
- ✅ **Чистые медиа**: SHA256 disk9/disk11/dubdrum1/dubdrum2 совпадают;
  `Use-CleanMedia.ps1 -VerifyOnly` OK.
- Проверено (ветка фаз 4–5, MG-транспорт, MG-форматирование и DKS ring):
  Processor 1723 / Runtime 1595 / Web 66 / CLI 55,
  0 skipped; functional no-card exit 0 Planner; functional card exit 0
  (`Ш01:HELLO`, `0400-КШ01-00.00.18-НЕLLО`, 77 printer entries, `*NAME HELLO`);
  hardware no-card/card exit 0 (timestamp `.04`/`.18`, 77 entries,
  `*NAME HELLO`); ModeBenchmark hardware max 1.09 MIPS (solo run); Web worker e2e
  `supervisor-hardware`/`native` success (19,997,385 инструкций).
- ✅ **Фаза 3**: hardware timestamp `.19`→`.18` закрыт калибровкой таймера
  native hardware (`TimerPeriodNs = 12,400,000`, 4/6.2 ms давали `.19`,
  8 ms `.19`, 12.4–20 ms `.18`; serial bit `3,333,000 ns`, card column
  `2,500,000 ns`). Functional хвост `.04`/`.18` не изменился.

Ниже — исторический леджер; «открытые» ветки на момент снимка `28efc35`
закрыты/переклассифицированы в ходе финального этапа.

## Цель / приёмка

- no-card: cold boot доходит до `ПЛАНИРОВЩИК`, exit 0;
- card: `033 0150` → `CardControl` → `Ш01:HELLO` → `0400-КШ01-…` → непустой листинг;
- Processor/Runtime/Web/CLI зелёные; без хардкода адресов/значений.

## Легенда

| статус | смысл |
|---|---|
| ✅ | подтверждено / исправлено и проверено |
| 🟡 | частично: фикс реален, но карту не двигает, либо остаётся открытый хвост |
| ❌ | **опровергнуто** — мёртвая ветка, не возвращаться |
| 🔎 | открыто — текущий фронт |

## Статистика

| статус | кол-во |
|---|---:|
| ✅ подтверждено/исправлено | 17 |
| 🟡 частично | 8 |
| ❌ опровергнуто (мертво) | 17 |
| 🔎 открыто | 3 |
| **всего гипотез** | **45** |

## Методология: эталонная модель недетерминирована под инструментацией

Драматический вывод раунда: при разных способах логирования эталонная модель **даёт разные
drum‑адреса на одной и той же чистой загрузке**:

```text
разреженный [wst] хук:      0o17054, 0o17146, 0o17237
per-instruction [insn] trace: 0o13300, 0o15773, 0o10411
```

Причина: планировщик событий привязан к симулированным часам, а stderr‑логи
сдвигают точку завершения drum‑обмена. Эталон **стартует с любым из этих значений** →
точное значение drum‑адреса **не является критерием корректности**; критерий —
инвариантность/устойчивость поведения, а не совпадение конкретного слова.

Практическое правило: эталонные трассы снимать **разреженным** хуком, не per‑instruction
stderr; сравнивать инварианты (направление/формула), а не отдельные значения там,
где timing‑чувствительно.

**Усиление (6 прогонов, идентичный setup):** даже при одном и том же бинаре,
инструментации и чистой медиа фаза (A на 37‑м `0o3311`) различается **run‑to‑run**:
`0o40000` / `0o20` / `0o40`, при полностью идентичных `GRP/MGRP/PRP/RZ`. Причина —
часы калибруются по wall‑clock, поэтому drum‑completion
ложится в wall‑clock‑зависимую точку. **Вывод: byte‑exact alignment на `0o3311`
недействителен как оракул**; фаза — шум, а не баг.

## Фронт «первого расхождения» (как он двигался)

```text
0701 / 02031 / 02032         ❌ совпадают на task-end
RP0=17 vs 0                  ❌ разные вхождения / представление
page-map 0o11420 vs 0o10004  ❌ изоляция не разблокировала
RZ «потерян»                 ❌ устаревшая сборка, путь работает
bit-44 MGRP                  ❌ совпадает с эталоном
CHAN3_FREE                   ❌ сравнение PEND (маскированный) с GRP (сырой)
half/RUU 0o253               ❌ пост-инструкционный флаг
drum free-bit timing         ❌ не причина
console input bytes          ❌ поток байт идентичен
─── текущий фронт ───
drum exchange regs           🔎 0o2106/0o2110/0o2111 (unit-бит/база/count)
```

## Дерево гипотез

### 1. Загрузка / loader
- ✅ `-25` boot selection (`ab4cd63`).
- ✅ program-9 32-zone loader bit-identical (`pult9-25`).
- ✅ drum-25 source/offset; MS-from-disk `Z → Z+4` (фикс `TransferDrum`).
- ✅ checksum patch `0o2257` (`0x4AF`).
- ✅ switch-регистры TR1–TR7 / панель.

### 2. Idle / timing / scheduler
- ✅ точный `0o4440` loop + guarded `0o747A` shape (`dc207f1`); no-card зелёный.
- ✅ `0o72172` — конечная задержка, не idle.
- ✅ device delays `160→20`, printer `1400/1000`, ramp `100000`, slow clock (`3d487e6` и др.) — fidelity, но не блокер карты.
- 🟡 `TimerPeriodTicks 32000→4000`: no-card ок, карта без изменений.
- ✅ unobserved-block не обгоняет событие (`a15fe3a`, unit-тест) — реальный баг; **нативный** `+43` отдельным путём всё ещё есть → 🟡.
- ❌ период `CONS_READY` (20/2000/8000/26666): A1P ломается при медленном, 01В при быстром — не корень.

### 3. CPU / арифметика
- ✅ RMR 41–48 по опкодам (`4f4b115`) → `[0o70160]`/`Uza` совпали с эталоном.
- 🟡 `GRP_RAM_CHECK` (бит 4) при overflow/divzero — не этот fault.
- 🟡 user-mode `STOP` policy.
- ✅ SPSW right-half / M17 (P8): отчёт сравнения ошибался — эталон для right-half operand fault сохраняет SPSW `0x300` (`RIGHT|NEXT_RK`), IRET `start+1`, возврат в правую половину; left-half → `0x200`/left. C# совпадает (эмпирика); `corr_stack` M17 исправлен `0e80df9`.
- 🔎 `iintr` one-instruction guard после internal — реальный пробел, не доказан как блокер.

### 4. MMU / RP / RZ
- ✅ BRZ/BAZ pseudo-LRU (`52b7e46`).
- ✅ external interrupts только на left-half (`304d961`).
- ✅ `GRP_SLAVE` latch (`a01a950`).
- ❌ RP-import bug: импорты совпадают; `RP0=17` — другое вхождение/представление.
- ❌ page-map allocation `0o11420` vs `0o10004`: принудительная подстановка не разблокировала.
- ❌ RZ «потерян»: устаревшая сборка; `002 030..033` работает (1655 импортов).
- ❌ `0o701`/`02031`/`02032`: совпадают на task-end.
- 🔎 RZ group1 `0o377` vs `0o277` перед fault — следствие index-36, не самостоятельный корень.

### 5. Устройства / статусы
- ✅ `READY2` (`0o200/0o40`), `04034` `(PRP&0o7777)|0o037` (`3d487e6`).
- ✅ экранный `04102` / console-ready.
- ❌ bit-44 `MGRP`: `0o411024020000000` совпадает с эталоном; producer не расхождение.
- ❌ `CHAN3_FREE`: ошибка сравнения `PEND` vs `GRP`; бит присутствует.
- ❌ half/`RUU` на `0o253`: `RUU=444` — пост-инструкционный флаг, вход left в обоих.
- ❌ drum free-bit timing: обработчик `0o4404` идёт до 20-тикового завершения в обоих.
- ❌ console input bytes: поток байт, `vt_fix`, VIDI parity (`В=0o167`) идентичны.
- 🟡 disk `+43` event boundary: unit-фикс `a15fe3a` есть, нативный путь всё ещё `+43`.

### 6. Консоль / дисплей
- ✅ кодировка KOI-7 / `vt_fix` (ETX) / parity.
- ❌ консоль как корень: байты идентичны → не она.
- ❌ период/темп `CONS_READY` как причина — см. 2.

### 7. Текущий фронт
- ✅ **directory‑parse loop `0o1223–0o1450`**: арифметика совпадает с эталоном на фиксированном входе — `apx/aux` (pack/unpack), `anx` (highest bit), `aax/aex/aox`, `iret` (ACC не меняет). «Расхождения» — артефакт fetch‑phase хука. Семантического бага нет.
- ❌ **drum-free срабатывает рано на `0o1000`**: опровергнуто — первый внешний interrupt байт‑идентичен (таймер; `GRP/MGRP/PC` совпадают). `0o1223` был сравнением internal-фазы эталона vs external-фазы C#.
- ✅ **attach-time `GRP/MGRP` через reset**: сброс эталона (`cpu_reset`) чистит `GRP=MGRP=0`, C# сохранял. Фикс `SupervisorIoController.Reset()` (чистит `_interrupts`/`ExternalInterruptMask`), вызван из `StartDispatcher`; тест `SupervisorIoResetTests` (`8e52379`). Нейтрален для карты (free-bit маскирован в обоих), но реальный fidelity‑баг.
- 🟡 **`PRP` `0o1000` (C#) vs `0o1400` (эталон)** = `CONS_CAN_PRINT[1]` (`0o400`): эталонный `tty_reset` ставит `PRP |= CONS_CAN_PRINT[0] | CONS_CAN_PRINT[1]` на обоих Consul‑каналах; C# `ConfigureConsole` ставил только бит настроенного канала. Фикс — assert обоих битов (`28efc35`), тест `SupervisorIoConsoleTests`, `MachineRegisterInspectionTests` РСП `0x200→0x300`. PRP теперь совпадает с эталоном (`0o1400` в обоих на CP36), но **карта без изменений** — CAN_PRINT[1] не потребляется card‑путём.
- ✅ **drum command decode / service words / DMA** (`TransferDrum`, `TransferMedia`): zone/address/sector/count/page‑mode, service‑слова, порядок DMA — совпадают с эталоном; первые **2152 drum‑команды байт‑идентичны**. Drum‑путь faithful.
- ✅ **drum‑exchange parameter table `0o2116–0o2122`** (закрыта как причина): «сдвиг на 3» — это `Stx/Sti` в **OS zone‑вычислении** (`0o1460/0o1461/0o1463`), идентичный guest‑код, но на **другой итерации цикла** (C# зона 14, эталон 11). Не баг устройства.
- ❌ **phase/timing alignment at CP36**: эталон **недетерминирован run‑to‑run** (6 прогонов: A=`0o40000`/`0o20`/`0o40` при идентичных `GRP/MGRP/PRP/RZ`); drum‑completion привязан к wall‑clock. **Byte‑exact alignment на `0o3311` — недействительный оракул**; «3‑битный сдвиг», `0o370`, A — phase artifacts. Ветка «drum‑exchange regs» закрыта как false lead.
- 🔎 **dispatcher‑init abort `ОШ21-ИНИТДИСП`** — цикл `0o75720–0o75732` **instruction‑identical** с эталоном (A/operand/PRP совпадают построчно); `apx`=`2^45` в обоих (прежнее «2^41» — ошибка позиции бита: `0x200000000000`=2^45; `Pack` точен). Операнд `0o70043` резолвится в `0x1C0000` в обоих (эталон через BRZ‑кэш, C# через direct‑physical) — **«operand resolution» закрыта как false lead**.
  - ✅ **`PRP_MUX_DONE` (bit 5)** — реальное расхождение: эталон ставит его через `mux_clear` (`увв 0153`; `if (!mux_tx_busy) PRP |= PRP_MUX_DONE`), C# не ставил → PRP `0o1400` vs `0o1440` у `0o75720`. Фикс `case 107` (`ClearMuxInterface`: `_peripheral &= ~(1<<6); _peripheral |= 1<<5`); PRP теперь `0o1440` в обоих. Также `case 98` (`увв 0142`: `PRP |= ACC`). **Карта без изменений** → 🟡.
  - ❌ **«`0o1147` page 7 vs 16» — опровергнуто multi‑iteration тестом.** Цикл читает `0o1147` (Xta с M10=1), но слово **одинаково** `0x47070` (`0o1070160`) в C# и эталоне: логическое чтение идёт через write‑cache (BRZ), а прежнее «эталонное `0x10000`» было **raw physical 615** (старое значение под кэшем), не тем, что видит цикл.
  - Multi‑iteration sequence (C# 366 итераций; эталон ×3 по 361 итерации до timeout): `status=0x47070`, `apx=2^45`, `computed=0`, `uza→75731` (ошибка) — **на каждой итерации, без исключения**. Биты 18–20 **никогда** не становятся 0 ни в C#, ни в эталоне → `uza 77634` никогда не берётся.
  - ❌ **«M[12] = 1 (эталон) vs 0x8A (C#)» — trace‑bug, ложный след.** Эталонная трасса печатала `M[012]` — в C это **восьмеричное** `012` = десятичное 10, т.е. регистр **M[10]**, а не M[12] (=восьмеричное `014`). У эталона `M[10]=1` (константа, неважно), а `M[12]=0x8A` — как и в C#. Подтверждение: эталонный `Aex=0x8A` на `0o6363` = `addr + M[reg]` = `0x80 + M[12]` → `M[12]=0xA`; `Utm` (`0o6363`) прибавляет `0x80` → `0x8A`. Значит `Vjm 0o4377`/`Utm 0o6363` **идентичны** в C# и эталоне; расхождения в M[12] нет.
  - ❌ **«`ОШ21-ИНИТДИСП` — 8‑битный, другая подпрограмма» — опровергнуто.** 7‑битные байты `0x6F`('o'=О), `0x7B`('{'=Ш), `0x32`('2'), `0x31`('1'), `0x2D`, `0x49,0x4E,0x49,0x54,0x44,0x49,0x53,0x50` — это **и есть** «ОШ21‑ИНИТДИСП» в KOI‑7 (верхний регистр кириллицы кодируется 7 битами, 8‑й — контроль). Весь консольный вывод C# идёт из **одного** PC `0o75732` (Op33 0o174), 7‑бит, без `0x80+` → `ОШ21-ИНИТДИСП` печатает **тот же** print‑loop `0o75720`, никакой отдельной 8‑битной подпрограммы нет.
  - 🔎 **реальное расхождение — индекс АЦПУ.** Принтер‑контроль `Ext 0o14, M12` (`0o15077`): C# `M[12]=1` → `ea=0o15` (АЦПУ‑2), эталон `Aex=0o14` (АЦПУ‑1). C# стартует АЦПУ‑2 → висит spurious `PRN2_SYNC` (bit 47), которого нет в эталоне ни в одной фазе бутового GRP (`0o1400003000001000`).
  - **продюсер `M[12]=1`:** `Ati 0o14` (`0o14161`) пишет `A`; `A` читается `Xta 0o12,M15` (`0o14160`) из `M[M15+0o12]`.
  - ✅ **«`M15` = `0x14157` vs `0x4A8B`» — part trace‑bug, part real.** Прежняя эталонная трасса печатала `M[015]` — в C это **восьмеричное 015 = десятичное 13**, т.е. регистр **M[13]** (link/return), а не M[15]. После коррекции: **M13 = `0x14157` в обоих** (совпадает, это адрес возврата `Vjm 0o1206`), а **настоящий M15 = `0x4A8B` (C#, page 4) vs `0x151A` (эталон, page 1)** — расходится **на той же фазе** (принтер‑цикл `M14<32`). C# читает `M[0x4A95]=1`, эталон `M[0x151A+0o12]=0`.
  - ✅ В эталонной трассе `RK` в trace‑хуке **off‑by‑one** (RK — предыдущая команда, fetch идёт внутри `cpu_one_inst` после хука) — артефакт трассы, не влияет на ACC/M‑регистры.
  - ✅ **стабильность `M15`** (2 прогона reference, та же фаза `M14<0o40`): **`M15`=`0o12432`/`0x151A` оба раза**, `A=0` (АЦПУ‑1). C# детерминирован: `M15`=`0o45213`/`0x4A8B`, `A=1` (АЦПУ‑2). → `M15`‑база **не** nondeterminism, стабильный продюсер.
  - ✅ **page‑mapping (RP) расходится на той же фазе.** В эталоне `RP[0]=0o120000` → логич. стр.1 → физ. стр.`0o12` (10); C# group0=`21.0.0.0` → логич. стр.0 → физ.`0o21`, стр.1 → физ.0.
  - ✅ **RP-import НЕ баг.** Последовательность `mmu_setrp` (`Mod 0o20..0o27`): первые **305 записей идентичны** (K/g/A совпадают, окт/hex — только маркировка) → декодирование `ImportAssignmentGroup`/`mmu_setrp` корректно. Первое расхождение — **idx 306** (K=`0o3314`): `g=3` `0x747C` vs `0x747A` (p0 28 vs 26), `g=4` `0xDCA`=[10,14,3,0] vs `0x1310`=[16,24,4,0], `g=6` `0x1DCA` vs `0x1310`; всего **1448 расхождений**. Это **динамическая аллокация страниц** (C# `0x1310`=`0o11420` = старый «page‑map allocation» `0o11420`, уже опровергнут как корень) → **легитимная path/phase разница, не import‑баг**.
  - ✅ **`M15` указывает на валидный дескриптор (не мусор).** Дамп вокруг `M15` на фазе принтер-цикла: обе стороны имеют **самоуказатель** в offset 7 (`M[M15+7]=M15`) и поля: offset 3 (handler)=`0x4802`(стр.4) vs `0x12002`(стр.1), offset 5=`0x40B` vs `0x2013`, offset 10 (**индекс**)=`1` vs `0`, offset 17 (счётчик, меняется). → C# читает **валидную OS-записанную запись = 1**, а не неинициализированные данные.
  - ✅ **переключатели/конфиг принтеров совпадают.** `SetPlannerSwitches`: `ТР3=0xFFFFFF000000`, `ТР6=0xF0FFFF800070`=`0o7417777740000160` (в эталонной трассе `d 6 7417 7777 4000 0160`) — совпадает. `ConfigurePrinter(0)`+`ConfigurePrinter(1)` = эталонная конфигурация `attach prn0/prn1`; READY-биты (`19`/`18`) совпадают.
  - ✅ **индекс (offset 10) НЕ пишется ни одной store-инструкцией.** Полный трейс `Atx/Stx/Xts` в окно дескриптора `[0x4A00,0x4C00]`: дескриптор-сборка (`0o14025` Atx addr=3, `0o14026` addr=7, `0o14027` addr=22/31, `0o14030` addr=32, `0o14067` addr=14, `0o15064` addr=17) пишет offsets 3,7,18,25,26,12,15 — **но НЕ offset 10**. → `M[M15+0o12]` = неписанное/неинициализированное содержимое физической памяти, разное (1 vs 0) только потому, что дескриптор на **разном физическом листе** (аллокация).
  - ✅ **VERDICT: индекс принтера — downstream легитимной аллокации, НЕ реальный функциональный баг.** Принтер-селекция (АЦПУ‑2 vs АЦПУ‑1) — **симптом**, не блокер. Значит истинный детерминированный триггер `ОШ21` надо искать **в другом месте**, а не в принтер-индексе.
  - ✅ **black‑box device‑I/O differential:** первый расходящийся device‑операция — idx 4248: C# `W 0o31 val=0x20` (симуляция прерывания ГРП = IMITATION bit 30, «имитация обмена») идёт **чаще**, чем в reference. IMITATION завязан на drum/disk‑обмен → это **фазовый артефакт** (drum phase), не реальный функциональный баг; `W 31`/serial‑clock **НЕ продюсер** `ОШ21` (фикс «GRP_SERIAL в таймер 250 Гц» не убрал `ОШ21`).
  - 🔎 **следующий шаг:** перевыровнять device‑I/O поток **по консольным маркерам** (`А1Р` эхо → `ОШ21`/`Ш01:HELLO`), а не по индексу операции, и найти расхождение **внутри окна А1Р→ИНИТДИСП** (мимо drum‑phase артефакта).

## Мёртвые ветки (не переоткрывать)

1. `0o701` / `02031` / `02032` — совпадают.
2. `RP0=17` как корень — разные вхождения/представление.
3. page-map `0o11420` vs `0o10004` — изоляция не помогла.
4. RZ «потерян» — устаревшая сборка.
5. bit-44 `MGRP` — совпадает.
6. `CHAN3_FREE` — сравнение `PEND`/`GRP`.
7. half/`RUU` — пост-инструкционный флаг.
8. drum free-bit timing — не причина.
9. консольный ввод (байты) — идентичен.
10. период `CONS_READY` — ломает A1P/01В в разные стороны.
11. «SPSW right-half должен быть `0x200`» (P8) — ошибка отчёта сравнения: эталон сохраняет `0x300` для right-half (`0x200` для left-half); C# корректен.
12. **точное значение** drum‑адреса `0o2106` (`0o17054`) как критерий — эталон недетерминирован под инструментацией и стартует с разными значениями; сравнивать инварианты, не число.
13. **instruction‑semantics баг в directory‑parse `0o1223–0o1450`** — арифметика (pack/unpack/highest‑bit/AND/XOR/OR/`iret`) совпадает с эталоном на фиксированном входе.
14. **drum-free external срабатывает рано (`0o1000`)** — первый внешний interrupt байт‑идентичен (таймер, `GRP/MGRP/PC` совпадают); `0o1223` был сравнением internal-фазы эталона vs external-фазы C#.
15. **баг в drum command decode / service words / DMA** — `TransferDrum`/`TransferMedia` совпадают с эталоном; первые 2152 drum‑команды байт‑идентичны; «сдвиг на 3» — фаза OS‑цикла, не устройство.
16. **byte‑exact alignment на `0o3311` как оракул** — эталон недетерминирован run‑to‑run (калибровка по wall‑clock); фаза — шум. Сравнивать только инварианты и **phase‑independent** поведение.
17. **supervisor operand resolution `0o70043` как причина `ОШ21`** — `apx`=`2^45` в обоих (прежнее «2^41» — ошибка позиции бита `0x200000000000`); операнд резолвится в `0x1C0000` в обоих (эталон через BRZ‑кэш, C# direct‑physical при `AssBlk`). Реальное расхождение — `PRP_MUX_DONE` (см. фронт).
18. **`0o1147` page 7 vs 16 как причина `ОШ21`** — multi‑iteration test: слово `0o1147` читается циклом через write‑cache как `0x47070` **одинаково** в C# и эталоне×3; прежнее «эталонное `0x10000`» было raw physical 615 (старое значение под BRZ). Биты 18–20 никогда не 0 ни в одном прогоне → `0o1147` НЕ блокер.

## Открытые ветки — таблица доказательств

Правило: ветка **открывается/закрывается только по сырому дампу или тесту**;
интерпретация без дампа — не доказательство.

| ветка | статус | чем подтверждено | следующее измерение |
|---|---|---|---|
| dispatcher‑init abort `ОШ21-ИНИТДИСП` → индекс АЦПУ `M[12]`=1 vs 0 | 🔎 | RP-import **не** баг (первые 305 `mmu_setrp` идентичны; расхождение idx 306 = динамич. аллокация страниц `0o11420`=«page‑map allocation», уже опровергнута). `M15` стабилен. → PIVOT: функц. выбор принтера (АЦПУ‑2 vs АЦПУ‑1) | проверить таблицу выбора принтера на ожидаемом физ. листе, конфиг `prn0/prn1`, переключатели A1P/TR6/ESPRN; чинить producer индекса |
| `iintr` one‑instruction guard | 🔎 | код‑сравнение | тест границы приёма external после internal |
| RZ group1 `0o377` vs `0o277` у fault | 🔎 | CP36 — но index‑36 объявлен phase artifact | **phase‑independent** перепроверка значения у `0o76530` |

## Как обновлять

- Новую гипотезу — в соответствующий раздел с `🔎`.
- При закрытии — сменить статус, дописать evidence (коммит/PC/значения).
- Опровергнутое — переносить в «Мёртвые ветки» и **не возвращать** в 🔎 без новых данных.
- **Открывать/закрывать только по сырому дампу или тесту**; интерпретация без дампа — не доказательство.
- Для каждой 🔎 — заполнять строку в «Открытые ветки — таблица доказательств» (чем подтверждено + следующее измерение).
- Пересчитывать таблицу статистики.

## Native DISPAK evidence (2026-12-15)

- **External media/config, no product filename assumptions.** Native DISPAK is
  described by `examples/machines/native-dispak.json` with media entries
  relative to its directory (`../../../besm6-dispak/...`), scratch drums 0/1,
  scratch disk unit 6/volume 2052, and `bootImage` + `readyMarker`. The runtime
  loads textual `examples/boot/boot_dispak.b6` through `B6ImageLoader`; the
  image's 274 commented instruction lines match assembler encoding.
- **512K reference geometry is required by the boot image.** The reference model has
  `MEMSIZE = 512 * 1024` words and `mmu_page_mask = 511`. The boot clearing
  loop at physical page 24 (`0o60750..0o60764`) walks 16 passes x 32 pages
  through RP0; with the 128K mask (`127`) pass 5 wraps back to physical page 24
  and wipes its own code at `0o60764` (instruction-check fault). Using
  `memoryConfiguration: "extended512k"` clears pages 0..511 and reaches serial
  console output. `NativeOsBootSession.Create` now honors that configured
  geometry.
- **Panel request bit.** The reference `GRP_PANEL_REQ` is 0-based bit 31
  (`0o20000000000`, comment "32" in source); the previous C# code used bit 32,
  so the guest never completed the operator date/time request and stopped after
  `PEC: 1710`. Correcting the mask/raise bit yields `ECTЬ`,
  `ДATA`/`BPEMЯ`, and the `CM1П` ready marker.
- **Persistent BRZ panel/switch semantics.** A switch/panel store occupies the
  OLDEST BRZ slot with its panel BAZ, becomes newest, and publishes the next
  OLDEST; panel entries are clean because MRAM is not written for physical
  addresses `< 8`. The timed hardware memory path now performs the same
  slot/pseudo-LRU update and waits for the resulting MRAM publication over the
  shared port. Before this fix hardware DISPAK issued a malformed drum command
  `0o34404000` at `0o71262` because BRZ register writes (`рег`) and panel-store
  flushes targeted the wrong BAZ slots.
- **BRS prefetch.** Functional `InstructionExecutor` performs the documented
  `mmu_prefetch` (next word after left half, word after next word after right
  half) without LRU/fault side effects; this is required by the boot code's
  self-clearing/self-modifying page loop around `0o60761..0o60764`.
- **Verified runs.**
  - Functional DISPAK no-card: exit 0, `Planner`, `plannerReached=true`,
    `11,103,072` instructions (limit 50M), console tail `ECTЬ ... CM1П`.
  - Hardware DISPAK no-card (`--execution hardware --speed max`): exit 0,
    `Planner`, `plannerReached=true`, `10,983,072` instructions, same banner.
  - Native OS Dubna regression: functional/hardware no-card reach `ПЛАНИРОВЩИК`;
    functional/hardware card jobs reach `Ш01:НЕLLО`,
    `0400-КШ01-00.00.18-НЕLLО`, printer listing contains `*NAME HELLO`;
    timestamps remain `.04` / `.18`.
