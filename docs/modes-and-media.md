# Execution modes, media configuration and measured performance

Status: **MODELED** functional/native execution. No P&R, fmax, bitstream or
real-hardware timing claims. Date: 2026-12-14 (phases 1–5: `8bab781`, phase 4–5
device conformance).

## 1. Mode map (canonical names)

The repository already had the supervisor owner. These are the declared names;
aliases do not fork behaviour.

| Intent | CLI (`besm6 run`) | Web `machineModel` | Owner |
|---|---|---|---|
| Hosted / software Dubna (fast, default) | no flag, or `--supervisor-functional`, or `--supervisor-hosted`, or `--execution functional` | `dubna` (default), `hosted`, `buffered`, `supervisor-functional` | Dubna/functional jobs; hosted extracode services |
| Native / iron-fidelity full OS | `--supervisor-hardware` or `--execution hardware` | `supervisor-hardware`, `native` | `SupervisorIoController`, mapped 128K Dubna / 512K extended DISPAK geometry; guest-serviced E50..E77 for raw `.dub`, hosted Dubna services under hardware timing for toolchain `.dub` |
| Buffered Dubna | `--buffered-memory` | `buffered` | Functional Dubna with BRZ/BRS model |

`--execution functional|hardware` is a **thin alias**:

* `functional` → the existing supervisor-functional/hosted owner;
* `hardware` → the existing supervisor-hardware owner.

Canonical `--supervisor-functional`/`--supervisor-hosted`/`--supervisor-hardware`
remain the primary documented names.

Speed is one axis only:

* `--speed original` — 10 MHz BESM-6 reference tempo (100 ns/cycle);
* `--speed max` — unthrottled host throughput (no wall-clock sleeps);
* `--speed virtual` — scaled model time.

`besm6 machine <machine.json>` keeps its existing `--execution functional|hardware`
owner selection for standalone machine images.

`besm6 os <machine.json>` also accepts `--execution functional|hardware` (or
`--hardware`) to run the native OS Dubna cold boot and card job under
`HardwareProcessorModel` (hardware owner, explicit ns timeline) or the default
functional owner; the Web native-OS path resolves the same execution model.
Both owners were verified for no-card (`Planner`) and the card job (`Ш01:НЕLLО`,
`0400-КШ01-…`, listing `*NAME HELLO`). Hardware `max` now measures ~1.13 MIPS
(see §5).

## 2. Media configuration (no hardcoded filenames)

Native media are attached only through `devices.media` in machine JSON. The
runtime never assumes `dubdrum1.bin`, `dubdrum2.bin`, `disk9.bin` or a
directory convention.

```json
{
  "executionModel": "functional",
  "memoryConfiguration": "dubna128k",
  "devices": {
    "media": [
      {
        "role": "dd-drum25",
        "kind": "drum",
        "unit": 1,
        "volumeId": 25,
        "file": "../../media/os-dubna/dubdrum2.bin",
        "sha256": "",
        "readOnly": false,
        "allowUnwritten": true
      }
    ]
  }
}
```

Fields:

* `role` — operator label only (e.g. `dd-drum25`, `ms-drums-21-22`,
  `disk3-input-output-catalogs`, `job-drum1`);
* `kind` — `disk`, `drum`, `tape` or `card` (`vu`); tape entries are
  standard-format images attached to MG/ES-5017 units `0..31`
  (`controller*8+unit`, MG3=0..7, MG4=8..15, MG5=16..23, MG6=24..31);
* `unit` — native disk unit `0..15`, drum controller `0..1`, MG tape unit
  `0..31`, card reader `0..1` (`033 1`/`033 2`);
* `volumeId` — reported logical volume/role identifier;
* `file` — relative to the machine JSON directory, or absolute;
* `sha256` — optional integrity check;
* `readOnly` — **drums/disks used for cold boot must be writable**;
* `allowUnwritten` — accept raw-zero (parity class 0) slots.

Missing files, invalid images and out-of-range units do not silently fall back:
`NativeDubnaBoot.MediaResolutions` reports each role with `Attached=false` and
a reason. `NativeDubnaBoot.FindOsDubnaMediaDirectory()` and
`FindDispakMediaDirectory()` default to the repo-local `media/os-dubna` and
`media/dispak` directories; product code contains no hardcoded host paths.
`osDubnaImages` / `dispakImages` and `BESM6_OSDUBNA_IMAGES` /
`BESM6_DISPAK_IMAGES` overrides are honored only when they resolve inside this
repository, and no image filename is assumed — role-to-file mapping comes only
from `devices.media`.

Example: [`examples/machines/native-dubna-media.json`](../examples/machines/native-dubna-media.json).

## 3. Native boot commands

```powershell
cd C:\projects\besm6.net
dotnet run --project tools\NativeBootProbe -- `
  --config examples\machines\native-dubna-media.json --limit 2000000
```

The probe performs power-on, page-0 clear, program 9 (32 pages from drum zone 0),
ТР1–ТР7, checksum patch, `PC=0o200`, the operator Consul (channel 0) and the
timer, then reports model ticks and device latency.

The native DD startup takes tens of millions of instructions. To reach the
console banner:

```powershell
dotnet run --project tools\NativeBootProbe -- `
  --config examples\machines\native-dubna-media.json --limit 40000000
```

### One-command cold boot (CLI and Web)

The same sequence is exposed as a first-class command. It prints the KOI-7
operator console and stops at `ПЛАНИРОВЩИК`:

```powershell
dotnet run --project src\Besm6.Cli -c Release -- `
  os examples\machines\native-dubna-media.json --no-card
```

Pass a machine configuration that contains a `kind: "card"` deck (for example
`examples/machines/native-dubna-card.json`) to send the reference `A1P`/`01В`
orders. The current card-order limitation still reports `ОШ21-INIТDISР` and
exits with code 3 instead of claiming a completed job.

Options: `--speed original|max|virtual`, `--limit`, `--timer`, `--serial`,
`--drum25`, `--printer 0|1|2`, `--chunk`, `--no-card`, `--printer-out FILE`,
`--json`, `--quiet`. Exit codes: 0 planner reached, 1 boot error, 2 planner not
reached, 3 card job requested but not completed.

In the Web UI one dropdown **Profile / mode** combines ordinary modes and OS
profiles:

* `OS Dubna — cold boot to planner` (`os-dubna`);
* `OS Dubna — card job (selected .dub)` (`os-dubna-card`);
* `DISPAK — cold boot / tape job (.dub)` (`dispak`, requires the separately distributed images);
* `Hosted / functional`, `Dubna`, `Dubna + buffers`, `Supervisor — functional`,
  `Supervisor — hardware` and `Native / hardware`.

Choosing an OS profile loads its bundled machine description internally
(`examples/machines/native-dubna-media.json`, `native-dubna-card.json`,
`native-dispak.json`) and maps to worker model `os-boot`; no manual machine
`.json` upload is needed. To run a card job, choose the profile, select a
`.dub` in **Examples** (or upload your own) and click **Run example / Run**.
Under `os-boot`/`native-boot` the hub merges the `.dub` as the `kind: "card"`
media entry of the staged machine JSON (replacing an existing card entry) and
writes the merged configuration to `job.dub`. If the worker starts a `.dub`
for `os-boot` without the staged sidecar configuration, it stages the bundled
`native-dubna-card.json` itself and attaches the deck. The worker runs the
same `NativeOsBootSession` and streams the decoded operator console and printer
listings to the terminal and print panels.

Both OS Dubna and DISPAK accept one queue of `.dub` tasks: before boot (staged
in the machine JSON), during boot/busy execution, and after the queue drains.
The queue belongs to the active `SessionId`, not to the dropdown selection;
changing a profile only updates the settings of the next run and does not load
an example or reset the active session. Live tasks are validated and encoded on
the trusted worker side (card deck for Dubna, `DispakJobTape` for DISPAK) and
are never compiled by the host. Keeping the same guest machine alive after the
queue requires the explicit **Keep OS ready** checkbox
(`KeepOsReady`, profile `keepOsReady`; legacy `os-dubna`/`os-dubna-card`
profiles default to on, `dispak` defaults to off). Without it the worker sends
the final `Completed` state and rejects later submissions with an explicit
error instead of silently starting a new machine. The CLI equivalent is
`besm6 launch --preset os-dubna|dispak --keep-os` with `add FILE`,
`pause-queue`, `resume-queue`, `queue`, `status` and `exit` commands.
`WorkerSession` also accepts `enqueueJobs` before `start` as a pre-start queue
and restores it when a native OS session starts; `--jit` is available explicitly
on `besm6 launch` and `besm6 run`. See
[`reports/native-os-queue-acceptance-2026-12-24.md`](../reports/native-os-queue-acceptance-2026-12-24.md)
for hardware/original queue and CLI JIT verification.

A standalone machine `.json` with `"nativeOs": "dubna"` or `"dispak"` still
selects the cold-boot worker when uploaded explicitly. Strict `OsDubna` /
`OsDispak` plans never fall back to hosted execution; legacy `native` and
`supervisor-hardware` keep the existing hosted-toolchain heuristic for
`.dub` and report that resolution as a visible warning.

For DISPAK the selected `.dub` is not a card deck. The Web layer wraps it with
`DispakJobTape.Encode` in the reference paper-tape envelope (preamble with GS
separator, 120-column virtual cards, GS/ENDA3 and trailer; trailing backtick
card-deck terminator lines are dropped), stages it as `devices.paperTapes`
reader 0 and replaces any previous reader-0 tape. `NativeOsBootSession` attaches
that tape to FS0, boots to `CM1`, then runs the reference operator sequence:
panel request `FS8`, periodic `WCPP` polls until the job-completion marker,
`ONL A0` to bring the printer online, and `HOMB` polls until the standalone
`HET` completion response. Printer lines stream to the Web Print panel while the
job runs. Without a paper tape the DISPAK profile only boots to `CM1`. The
DISPAK operator dialog state (stage, poll deadlines, console/ready search
positions, `HET` marker boundary and cumulative instruction count) persists
across `RunOperator` calls, so later live tasks resume the same dialog without
re-boot, re-scanning old markers, or resetting counters.

`examples/dhrystone-os.dub` is the Dhrystone 2.1 deck for real OS Dubna card input
and DISPAK paper tape (prints `DHRYSTONE GUEST CPU SECONDS` and
`DHRYSTONE GUEST DMIPS`). The measured functional/hardware + JIT matrix for both
OSes is in [`reports/dhrystone-os-matrix-2026-12-24.md`](../reports/dhrystone-os-matrix-2026-12-24.md).
Functional OS Dubna card input uses a 5,000-tick column cadence so long decks
(over ~110 cards) complete without the guest card-driver `ОШ ВУ К0` timeout.

OS profiles preset `speed=max`, `full` mode and an instruction limit, and
disable `decodeMemory`, `statistics`, `jit` and `autoRefresh` (they add tracing
work to the run). Media directories default to repo-local `media/os-dubna`/`media/dispak`;
`osDubnaImages`/`dispakImages` and environment overrides are accepted only
inside this repository. Built-in profiles resolve `devices.media` entries
relative to their machine JSON (or by basename from those repo-local directories).
Generated Web sessions live under `artifacts/web-sessions` inside the repository.
Uploaded session media must still be `media-<id>.bin`. Enable diagnostic
switches only when inspecting state.

## 4. Fidelity list (native / supervisor-hardware)

**Exact / implemented:** ТР1–ТР7 and program 9 ROM; physical 0/1–7 panel rules;
128K Dubna and 512K extended DISPAK mapped memory, RP/RZ, supervisor physical fetch, 002/032/033/046/047 and
IJ right-half resume; guest E50..E77 vectors; GRP/PRP masks; 300 Hz-class
functional timer tick; drums/disks/Console/printer/card reader through
`SupervisorIoController`; BRS invalidation on RP/panel changes; DD checksum-word
patch; device/hosted latency counters; DMA writes MRAM without consuming or
invalidating the CPU BRZ/BRS buffers (reference behavior); exact `au_divide`
(`8bab781`; the committed `i312a`/`j531b` CERN printing goldens were refreshed
to the reference division results); ES-7032/7033 printer (KUS/state/ДРП/ДРМ, 128-char auto print,
reset); FS1500 paper-tape reader text/binary state machine; PI punch-card and
PL80 tape-punch register/READY2/PRP/timing contracts; CLC plotter register,
move, status and PRP contract; OSA registers (disabled by default in the reference model);
MG/ES-5017 register-level absent-controller semantics and failure bits; DKS
register/memory/status/doorbell model and selectable opcode 032 path (EXT32 on
by default). Serial/VIDI bit framing is sampled per tick with the 300 Hz
model-time cadence: 3,333 µs/bit (`1000*MSEC/300`), calibrated to 26,664
functional ticks (`32,000 ticks / 4 ms`) and 3,333,000 ns in the default
hardware transcript profile. Hardware native OS timing has two explicit device
profiles: `transcript` (default) calibrates the fast timer to 12,400,000 ns so
boot/job timestamps match functional and hardware/reference behavior (`.04`
boot, `.18` job-end; 4 ms and 6.2 ms produced `.19`), while `historical` uses
the published TO-IX §9.87 250 Hz/4 ms timer and serial periods and the TO-VI
§5.7 VU-700 700 cards/min ≈ 2,142,857 ns two-column card interval. Hardware
instruction UU/AU defaults in `HardwareSupervisorDefaults` use one consistent
cycle basis: `book110` (default, 110 ns book app. 1 values, TO-IX cycles for
002/032/033/Stop/036, and the TO-IX §3.55 7-cycle / 770 ns extracode entry;
046/047 keep an explicitly documented 2-cycle / 220 ns fallback) or `toii100`
(the same published cycle counts at TO-II §1.1 100 ns: extracode entry 700 ns).
Both use the published 330 ns buffer hit (TO-IX §4.2, 0.33 µs; ТО-I §1.2
0.3 µs), matching hosted original. The hardware `ExchangeReadyNs`/`ConsoleReplyNs`
20,000 ns values remain nanosecond transcript calibrations in both device
profiles, distinct from the functional 20-tick (2.0 µs at 10 MHz) completion
delay. Select profiles with machine JSON `hardwareClockProfile`/
`nativeOsDeviceProfile`, `NativeOsBootOptions`, or `os --clock-profile`/
`--device-profile`.

**Simplified / open:** functional ticks are not cycle-exact to iron; BRS/BRZ
are serialized rather than overlapped; no P&R timing; idle tty ticks
coalesce with the 250 Hz clock while active serial bits use 300 Hz, whereas C#
uses one periodic serial event (console/card text is identical). MG/ES-5017
tape transport now reads/writes standard-format records: native 8+1024
50-bit-word zones, ES 6-byte-per-word packed short/long records, tape marks,
forward/backspace/group moves, WTM/rewind/unload, read-only protection,
failure/ES error/count registers, MG6 format modes 2 (erase runoff) / 3
(synchrotrack/pending-zone write) and media `kind:"tape"` attachment. Physical
gap/erase media effects and other tape formats are not modelled. DKS includes
the documented ring/terminal-area protocol (BUFH/BUFS rings, connect/
disconnect requests, input/output areas and local line editing/echo) through
host line/output APIs; socket/TMGU multiplexer transport is not opened. Native
DISPAK cold boot is implemented through the explicit
[`native-dispak.json`](../examples/machines/native-dispak.json) configuration and
[`boot_dispak.b6`](../examples/boot/boot_dispak.b6) image loader. The DISPAK
configuration uses `memoryConfiguration: "extended512k"` (512K-word geometry,
page mask `511`); its `boot_dispak.b6` clearing loop
walks 16 passes of 32 pages and would wrap into page 24 under the 128K mask.
The boot reaches the serial ready marker `CM1`/`CM1П` in both functional and
hardware owners:
`besm6 os examples/machines/native-dispak.json --no-card --printer 1 --limit 50000000 --quiet --json`
and the same command with `--execution hardware --speed max`. The DISPAK media
under `media/dispak` are referenced only through relative media entries
in that JSON, are loaded into memory by the runtime, and are not written back to
the host. `CheckInitialSetup` answers the guest operator-panel request via
`GRP_PANEL_REQ` bit 31 (0-based), producing the `ECTЬ` / `ДATA` / `BPEMЯ` /
`CM1П` banner. Persistent BRZ panel/switch stores occupy the OLDEST BAZ slot,
become newest, and publish the next OLDEST; panel entries are clean (no MRAM
write), including the timed hardware path. Exact reference wall-clock tachyon/tty
calibration is host-nondeterministic, so phase-independent/model-time invariants
are used. DISPAK paper-tape jobs use the reference `input.txt`/`punchtape.ini`
operator path: FS0 `AttachPaperTapeText`, front-panel FS8, serial `WCPP`, printer
`ONL A0` and `HOMB`/`HET` completion, with the MD4=ES-5017 configuration and the
same `extended512k` geometry.

Known issue: with the host local hour `00:xx`, the DISPAK guest prints
`BPEMЯ:00.xx.00` but may not reach `CM1` before the instruction budget expires,
while the same run at `01:xx` completes. `SupervisorIoController.CheckInitialSetup`
packs the date/time exactly like the SIMH reference (`00:xx` → valid BCD
`0x00MM`), so the host time semantics were not changed (U8); the likely cause
is guest-side handling after the `BPEMЯ` banner. A deterministic test needs a
controllable clock (`TimeProvider`) and/or guest tracing.

**Card reader (VU).** Two readers follow the documented VU protocol: control on
`033 0150/0151`, two columns per GRP sync on `04150/04154`, READY2 bits on
`04102`, wired PRP end-of-card bits, and UPP text→80×12 encoding. A deck is
attached as a media entry with `kind: "card"` (alias `"vu"`), unit 0 or 1;
each line is a card, six backquotes end the deck. Example:
[`examples/machines/native-dubna-card.json`](../examples/machines/native-dubna-card.json)
and [`examples/decks/hello.dub`](../examples/decks/hello.dub). The device is
covered by `CardReaderFeedsDeckAndRaisesSyncAndEnd`; the probe drives the
reference operator sequence with `--run-card-job`.

Operator transcript now reached on the native drum-25 path (pristine
`data/base`, LF-only deck):

```text
ОИЯИ. ОС ДУБНА ОТ 04/04/89 Д1
... САТАLО/8 W23
!!!
040489D
04/04/89 Т=00.00.06
Т
...
ПЛАНИРОВЩИК
А1Р
01В
```

The guest fast clock is now calibrated to the reference: the native OS runs
the guarded Dubna delay-loop skip, the operator response chunk is
10k instructions, and `timerPeriodTicks = 32,000` functional ticks per
`CLK_TPS=250` fast-clock tick (the reference configuration uses `CLK_TPS 250` and `CLK_DELAY 4000`;
the C# functional core runs faster per instruction, so 32k is the calibrated
value). Before the calibration the DD printed `04/04/89 Т=00.00.06` and the
`0o207` timestamp word was `.06 ` (`0x2E3036200101`); after calibration it
prints `04/04/89 Т=00.00.03` and the `0o207` word is exactly the reference
`.03 ` (`0x2E3033200101`). The planner/order timestamp is therefore aligned.

The card-order blocker described in earlier snapshots (the DD stop in the
printer/display init path) is closed: the card job now reaches `033 0150`,
`CardControl`, `Ш01:HELLO`, `0400-КШ01-00.00.18-HELLO` and a non-empty printer
listing in both functional and hardware owners, through CLI and Web worker.
The trailing transcript on the pristine media is:

```text
ПЛАНИРОВЩИК
А1Р
01В
Ш01:НЕLLО
0400-КШ01-00.00.18-НЕLLО
*NAME HELLO
```

**Console encoding.** `boot-run.ini` only sets `tty25 unicode,authbs`, it does
not put the line in `TTY_CONSUL_STATE`. the reference receive path therefore takes
the VIDI/default `vt_fix` branch: KOI-7 bytes with **even** parity
(`odd_parity(c) ? 0x80 : 0`), not a Consul-254 key. `vt_fix` maps Enter to
**ETX (`0x03`)**, not CR; Cyrillic В is `unicode_to_koi7` **`0x77`**, not
Latin `B` (`0x42`). The native console now applies that exact mapping, so the
date is accepted (`04/04/89 Т=...`), `A1P` is accepted (no `***`) and `01В`
is read. The earlier `*******`/`А1Р***` were wrong host bytes, not a DD
response.

**Drum-25.** The reference boots the same pristine `data/base/dubdrum2.bin`;
the image is valid. The C# TESTTRAK/ROLL halt was a host mapping bug, not an
external image defect: `EnableMsDrumsFromDrum` stored the MS 21/22 source in
`_msDrumImage`, but `TransferDrum` ignored it and looked up the (unattached)
system disk 3 for controller 0, so the DD's TESTTRAK writes/reads never
reached `dubdrum1`. `TransferDrum` now serves `_msDrumImage` for controller 0
zones `0..0x7F`, and the -25 boot uses drum controller 1 as the MS source
(`EnableMsDrumsFromDrum(0)`). With the fix the DD passes TESTTRAK and reaches
`САТАLО/8 W23`/`ПЛАНИРОВЩИК` on the pristine image. The checksum at
`K=0x2B08` still gives `A == KC0 == 0xD79DE9F17167`, `xor=0`.

Native console milestone: the DD prints the **system catalog** and reaches the
planner prompt (the reference's `ПЛАНИРОВЩИК`):

```text
ОИЯИ. ОС ДУБНА ОТ 13/11/26 Д1
МОNSУS/9 W10
D73LIВ/5 W11
М     /7 W12
D73INР/1 W13
D73ОUТ/3 W14
D73SТА/6 W15
USЕSТА/0 W16
LINВUF/1 W17
RОLLIВ/1 W20
LIВRАR/2 W21
LIВRАR/7 W22
САТАLО/8 W23
Д-2000  МС-Ф10,    
ВЫВОД БУФЕРИЗОВАН
УСТАНОВИТЕ ЛИСТ НА АЦПУ-1, ЗАТЕМ ДАЙТЕ ПРИКАЗ  А1Р
НЕГОТ.АЦПУ
ПЛАНИРОВЩИК
```

The system catalog comes from disk 9 (unit 0). The earlier `НЕТ СИСТЕМЫ!` was
caused by the MS-from-disk mapping: cold boot wrote the MS test pattern to
disk 9 **zones 0..15**, overwriting the catalog (`cat.d9`, zones 0..3). The
MS file (`9/MONSYS`) starts after the disk's four pre-blocks, so drum zone Z
must map to physical disk zone `Z+4`. With that offset the DD's MS test hits
zones 4..19, the catalog survives, and the full 12-volume list prints.

The earlier instruction-control stop at `0o72663` was the ПКЛ/ПКП store-control
reset state: cold reset left `InvertLeftStoreControl`/`InvertRightStoreControl`
set, so every `Atx` formed a number word. The DD relocates four pages
(`0o6000..0o6FFF` to `0o7000..0o7FFF`) with such stores; the relocated code at
`0o75B3` then failed the left-half instruction-control parity check (`signal
0o4000`). Cold reset now clears both, so stores form command words. Page 29 is
intentionally overwritten by the relocation with page-25 data; `0xFD71C700007A`
from drum zone 29 is not the word the DD executes.

Disk exchanges can be traced with `--trace-disk`; the boot reads unit 0
(disk 9) zones 0/1/3 and unit 4 (disk 11) zones 0/1/3/0/2, all served by the
configured images. Hosted/functional execution is unaffected and remains the
path used for successful `.dub` execution.

### Device support matrix (native Dubna)

Status is **functional/modeled**, not bit-exact hardware. "Verified" means
exercised by the native boot and/or the test suite and cross-checked with the
reference model. Snapshot: 2026-12-14, phases 1–5 (`8bab781` + phase 4–5
conformance). Processor 1723 / Runtime 1586 / Web 66 / CLI 55 tests, 0 skipped.

| Device | Status | Notes |
|---|---|---|
| Processor / ISA | ✅ verified | decode, A/Y/R/C, M0–M15, shifts, pack/unpack, branches, RMR 41–48 (`4f4b115`), exact division (`8bab781`), P8 right/left operand-fault halves; reference cross-check |
| MMU | ✅ verified | RP/RZ, operand protection, BRZ/BAZ pseudo-LRU, translation |
| Drum (DD/МБ) | ✅ verified | controllers 0/1, `-25` boot, MS 21/22, drum 25; no-card Planner and card job verified |
| Panel / pult | ✅ verified | TR1–TR7, program 9 ROM, page 0/1–7 rules, checksum patch |
| Timer | ✅ verified | fast clock + slow clock; functional `.03`/`.18`, hardware timer calibrated to 12.4 ms for `.04` boot / `.18` job-end timestamps |
| Disk (KMD) | ✅ functional | reads/writes/headers; command-time DMA; group select `ctlr*32+group*8+unit`, `011050` release-group, `format`, `dev=-1`/no-selection status (`7941431`); tag-0 parity class distinct (`16a7854`) |
| Console / display (`tty25`, VIDI) | ✅ functional | KOI-7/Consul, `READY2` (`CONS_READY[0]/[1]`, `42dce75`), `04034`, `PRP`; verified end-to-end on the card path; 300 Hz bit-serial serial cadence |
| Printer (АЦПУ-128 / ЕС) | ✅ functional | AЦПУ-128 protocol, motor ramp, zero cycle; end-to-end listing verified (77 entries, `*NAME HELLO`); ES-7032/7033 KUS/state/ДРП/ДРМ/128-char auto-print/reset conformance tests |
| Card reader (VU) | ✅ functional | `033 0150` control `01`→`00`, column/data events, READY2/end-card, UPP encoding; end-to-end verified with card job |
| Card punch (ПК / PI) | ✅ register-level | two units; `0154/0155` control, `0160-0167` write, `04160-04167` read, READY2 bits, PRP punch/check, 12-line phases, 3-card FIFO and output event; unimplemented host punch-file rendering not needed |
| Paper tape input (ФС/FS1500) | ✅ conformance | two readers; binary holes and text virtual-card/ENDA3 state machine, ready/EOF detach, unknown commands ignored; reference parity/GOST rows covered |
| Paper tape punch (ПЛ/PL80) | ✅ register-level | two units; `0170/0171`, READY2, PRP, busy interval, output bytes; absent=not ready/no-op |
| Serial / VIDI bit-clock | ✅ model-time | 300 Hz reference bit cadence (`3333 µs`), inverted 7-bit + even parity + stop framing, `04100` input, auto `MGRP |= GRP_SERIAL`, auto `ExternalInterruptMask`; idle tty coalescing simplified |
| Multiplexer (TMGU/КАДОПАМ) | 🟡 partial | mux/TMGU ports `0143/0141/0176/04143` no-op/0 per documented behavior (`345c4f1`); terminal transport not modelled |
| Plotter (ПЛ / CalComp / CLC) | ✅ register-level | `002 035` output, `033 0152` move, `04153` status, PRP bit 7 ready/busy, newly-opened MPRP (`033 034`) `clc_unmasked`; file/plotter rendering is host-side |
| OSA (ОСА) | ✅ register-level | disabled default (reads 0, writes ignored); enabled registers `0200-0237`/`04200-04237` with `04230` request/mask/desc/count/control and documented unimplemented-register faults; adapter transport not modelled |
| Magnetic tape (МГ / ES-5017) | ✅ functional | MG3..MG6 units 0..31, standard tape attach via `kind:"tape"`; native 8+1024×50-bit zone read/write, ES-5017 packed 6-byte short/long read/write, TMK/space/group moves/WTM/rewind/unload, read-only failure, `04035`, `04103-04106`, `04115/04117/04012`; gap/erase and other formats out of scope |
| DKS / КАДОПАМ | ✅ functional | opcode 032 selectable (`ext32` default on for OS Dubna), DKS RAM/channel/status/doorbell, full documented ring/BUFH/BUFS/system-request protocol, terminal areas, connect/disconnect, line input/echo/output and `mux_clear` DKS semantics; host supplies lines (no sockets) |
| `002` register coverage | ✅ fixed | `98d720c`; invalid addresses no-op, MGRP routes, `035` plotter output wired to CLC (absent no-op) |

### CPU / ISA / memory fidelity (native Dubna)

Status is functional/modeled, reference-cross-checked and/or tested; not bit-exact iron.

| Area | Status | Notes |
|---|---|---|
| Instruction decode / half sequencing | ✅ verified | short/long formats, `RUU`/half advance, source/result |
| Arithmetic (add/sub/logical/shift/pack/unpack/highest-bit) | ✅ verified | matches the reference model; directory-parse loop verified on fixed input |
| RMR bits 41–48 | ✅ fixed | `4f4b115`; per-opcode contract (arithmetic preserves, logical/change-sign clear) |
| Multiply / divide | ✅ fixed | `8bab781`; exact `au_divide` 42-iteration division + right-normalization, overflow/underflow/RAU vectors |
| Overflow / div-zero GRP cause | ✅ fixed | `ad2a3e1`; `GRP_OVERFLOW/DIVZERO | GRP_RAM_CHECK` (bit 4) latched as documented |
| AVOST disable / halt-control contract | ✅ fixed | `db34625`; div-zero/overflow suppressed when `RUU_AVOST_DISABLE` |
| Control transfers / branches (`Uj/Vjm/Vzm/V1m/Uza/U1a/Ij/Stop`) | ✅ verified | |
| Stack `Sti/Its/Stx`, M17 | ✅ verified | `0e80df9`; `corr_stack` applied at supervisor fault |
| External / internal / extracode entry-return, PSW/SPSW | ✅ verified | `iintr` guard (`3a011bf`); user-mode `STOP` policy per documented model (`98d720c`); right-half operand fault SPSW `0x300` + IRET `start+1` right-half resume, left-half `0x200` + left resume — matches the reference model (source + empirical; comparison-report P8 note was wrong) |
| RP/RZ encoding, `033 020..027/030..033` | ✅ verified | first 305 RP writes byte-identical; decode matches the reference model |
| BRZ/BAZ pseudo-LRU | ✅ verified | implemented per documented model |
| Operand protection | ✅ fixed | `f1531c0`; panel exemption now requires `Supervisor && MMAP_DISABLE && addr<010` |
| DMA to/from memory | ✅ fixed | `7941431`; media↔MRAM transferred at command, ready/GRP completion delayed (reference behavior); bypasses BRZ/BRS |
| BRS prefetch | 🟡 [A] | C# on-demand vs reference 2-word prefetch (architecturally allowed) |
| Media tag-0 parity class | ✅ fixed | `16a7854`; tag-0 = non-command with readable operands (supersedes `efe8449`) |
| `Op46/47` supervisor address arithmetic | ✅ fixed | `98d720c`; full 15-bit `Aex` like the reference model |
| Operand-buffer read of invalid control | ✅ fixed | `98d720c`; returns raw BRZ word like the reference cache path |
| `002` register coverage | ✅ fixed | `98d720c`; invalid addresses no-op, MGRP routes, `035` plotter output wired to CLC (absent no-op) |

## 5. Measured performance (Release, this host)

CPU-bound tight loop, `tools/ModeBenchmark`:

| Mode | Speed | Instructions | Wall s | MIPS | Model cycles | Model s | Real-time factor |
|---|---:|---:|---:|---:|---:|---:|---:|
| hosted | max | 50,000,000 | 1.85 | 27.0 | 100,000,000 | 10.0 | 5.4× |
| native supervisor | max | 50,000,000 | 6.11 | 8.18 | 100,000,000 | 10.0 | 1.64× |
| hosted | original | 20,000,000 | 4.01 | 4.99 | 40,000,000 | 4.0 | 1.00× |
| supervisor+hardware | max | 20,000,000 | 17.65–18.55 | 1.08–1.13 (solo 1.09) | n/a (ns timeline) | 20.0 | 1.08–1.13× |
| supervisor+hardware | original | 1,000,000 | 2.00 | 0.50 | n/a (ns timeline) | 1.0 | 0.50× (`OriginalTempoMet=false`) |

Hardware execution path optimization (PERF phase): on this host the same
5,000,000-instruction `--mode hardware --speed max` run measured **0.71–0.76
MIPS** before the change (commit `2bfb9c4`) and **1.05–1.09 MIPS** after; the
20,000,000-instruction run measured **1.13 MIPS** (17.65 s) with
`hardwareNanoseconds=20000001200`, zero Gen0 collections, and the same
instruction-limit outcome/state. Optimizations are implementation-only:
concrete hardware processor calls (no per-instruction interface dispatch),
compact active-event/request lists instead of hot-path dictionaries/hash sets,
no-event timeline fast path, cached delegate boundaries, single retirement
completion event, and a batched automatic execution loop for unobserved max
runs. Event ordering, explicit nanosecond timing, and device semantics are
unchanged; hardware native OS boot/card and functional transcripts remain
identical.

Pre-change baseline (commit `5fe0207`, same tool/loop, Release): **27.7 MIPS**
on the hosted max path. Current hosted max measured 25–27 MIPS across runs;
within run-to-run host variance (<~3–8%), no per-instruction hot-path work was
added. Native mode deliberately uses the supervisor/MMU/device owner and is
slower; `max` is unthrottled and uses all available host throughput.

### Time base

* Functional hosted/native: one completed instruction = one scheduler tick;
  `original` pacing advances 100 ns per model **cycle** (`Besm6Timing.
  NanosecondsPerCycle = 100`, 10 MHz). The tight loop averages 2 cycles per
  instruction, so 20M instructions = 40M cycles = 4.0 s.
* Supervisor+hardware: explicit `HardwareTimeline` nanoseconds. The default
  timing configuration is explicit; it is not claimed to be cycle-exact iron
  timing. The 300 Hz timer and device delays are expressed in the same explicit
  timeline. `original` paces this model timeline to wall time; if the host is
  slower it reports `OriginalTempoMet=false` and the achieved factor.
* `max` never sleeps; `virtual` scales the model timeline.

## 6. Web parameters

`machineModel`: `dubna` (default hosted), `hosted`, `buffered`,
`supervisor-functional`, `supervisor-hardware`, `native`.
`speed`: `original`, `max`, `virtual`.
`mode`: `full` or `debug`.
The UI exposes the same values; `supervisor-hardware`/`native` is labelled as
the native full-OS fidelity owner.
