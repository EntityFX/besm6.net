# Execution modes, media configuration and measured performance

Status: **MODELED** functional/native execution. No P&R, fmax, bitstream or
real-hardware timing claims. Date: 2026-12-11.

## 1. Mode map (canonical names)

The repository already had the supervisor owner. These are the declared names;
aliases do not fork behaviour.

| Intent | CLI (`besm6 run`) | Web `machineModel` | Owner |
|---|---|---|---|
| Hosted / software Dubna (fast, default) | no flag, or `--supervisor-functional`, or `--supervisor-hosted`, or `--execution functional` | `dubna` (default), `hosted`, `buffered`, `supervisor-functional` | Dubna/functional jobs; hosted extracode services |
| Native / iron-fidelity full OS | `--supervisor-hardware` or `--execution hardware` | `supervisor-hardware`, `native` | `SupervisorIoController`, mapped 128K, guest-serviced E50..E77 |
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
        "file": "../../../os-dubna/BUILD/data/base/dubdrum2.bin",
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
* `kind` — `disk`, `drum` or `tape` (native has no tape controller, so a tape
  entry is reported as unattached);
* `unit` — native disk unit `0..15`, drum controller `0..1` (`033 1`/`033 2`);
* `volumeId` — reported logical volume/role identifier;
* `file` — relative to the machine JSON directory, or absolute;
* `sha256` — optional integrity check;
* `readOnly` — **drums/disks used for cold boot must be writable**;
* `allowUnwritten` — accept raw-zero (SIMH parity class 0) slots.

Missing files, out-of-range units and tape entries do not throw or silently
fall back: `NativeDubnaBoot.MediaResolutions` reports each role with
`Attached=false` and a reason. `NativeDubnaBoot.FindOsDubnaMediaDirectory()` is
only an optional discovery helper; it contains no image filenames.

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

## 4. Fidelity list (native / supervisor-hardware)

**Exact / implemented:** ТР1–ТР7 and program 9 ROM; physical 0/1–7 panel rules;
128K mapped memory, RP/RZ, supervisor physical fetch, 002/032/033/046/047 and
IJ right-half resume; guest E50..E77 vectors; GRP/PRP masks; 300 Hz-class
functional timer tick; drums/disks/Console/printer through
`SupervisorIoController`; BRS invalidation on RP/panel changes; DD checksum-word
patch; device/hosted latency counters; DMA writes MRAM without consuming or
invalidating the CPU BRZ/BRS buffers (SIMH behaviour).

**Simplified / open:** functional ticks are not cycle-exact to iron; BRS/BRZ
are serialized rather than overlapped; no P&R timing; the native operator
console's card order (`01В`) does not dispatch the card task in this DD build;
tape is not modelled natively.

**Card reader (VU).** Two readers follow `BESM6/besm6_vu.c`: control on
`033 0150/0151`, two columns per GRP sync on `04150/04154`, READY2 bits on
`04102`, wired PRP end-of-card bits, and UPP text→80×12 encoding. A deck is
attached as a media entry with `kind: "card"` (alias `"vu"`), unit 0 or 1;
each line is a card, six backquotes end the deck. Example:
[`examples/machines/native-dubna-card.json`](../examples/machines/native-dubna-card.json)
and [`examples/decks/hello.dub`](../examples/decks/hello.dub). The device is
covered by `CardReaderFeedsDeckAndRaisesSyncAndEnd`; the probe drives the
reference operator sequence with `--run-card-job`.

The exact remaining blocker for a user program: on the valid **drum-20**
image the DD reaches `ПЛАНИРОВЩИК`, the deck attaches (10 cards), the planner
**reads the deposited switches correctly** (`TR3 = 0xFFFFFF000000`,
`TR6 = 0xF0FFFF800070`), and the guest reads every `01В` byte
(`[conrd] K=07BC8`), but it never issues `033 0150`. READY2 reads
`0x480000` (`VU1_NOTREADY` clear, `VU1_FEED` set), the `A1P` order echoes
`А1Р***` (an error response), and no `CardControl` event fires. The reference
drum-20 path does the `d 3`/`d 6` deposits and `01В` successfully, so the
remaining difference is the card-task/spooler dispatch after `A1P`, not the
switch registers, the deck encoding or the drum-25 image.

**Console encoding.** `boot-run.ini` only sets `tty25 unicode,authbs`, it does
not put the line in `TTY_CONSUL_STATE`. SIMH's `consul_receive` therefore takes
the VIDI/default `vt_fix` branch: KOI-7 bytes with **even** parity
(`odd_parity(c) ? 0x80 : 0`), not a Consul-254 key. The native console types
KOI-7/ASCII with even parity, and the guest sees `A1P` and `01В` correctly. The
`*******` date echo and the `***` after `A1P` are the drum-20 DD's `TTANAL`
responses in this build, not an input-code mismatch.

**Drum-25.** The boot switches are the exact `boot_dubna-25.b6` values
(TR7 `0000 0300 0140 1200`; the earlier `0000 0000 0140 1200` was the
program-9 KUS). Entry `0o1000` is decimal 512 (`0x200`), already used. The
checksum is **correct**: the DD's comparison at `K=0x2B08` gives
`A == KC0 == 0xD79DE9F17167`, `xor=0`. The 48-bit data words of the loaded
32 pages match `dubdrum2` zone 0o240 exactly outside the 8/16 service-word
overlap, so neither tags nor a stale image cause the checksum halt. The DD
next runs `TESTTRAK` (`macro67.dd1:14485`, failure path `,33,52525B` at
14699) over the ROLL/reserve tracks `0o100..0o477`; the 256-zone
`dubdrum2.bin` has no data beyond zone 0o377, so the reserve-track test
stops with `STOP 52525(15)`. That is the remaining external image/ROLL-track
blocker.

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

## 5. Measured performance (Release, this host)

CPU-bound tight loop, `tools/ModeBenchmark`:

| Mode | Speed | Instructions | Wall s | MIPS | Model cycles | Model s | Real-time factor |
|---|---:|---:|---:|---:|---:|---:|---:|
| hosted | max | 50,000,000 | 1.85 | 27.0 | 100,000,000 | 10.0 | 5.4× |
| native supervisor | max | 50,000,000 | 6.11 | 8.18 | 100,000,000 | 10.0 | 1.64× |
| hosted | original | 20,000,000 | 4.01 | 4.99 | 40,000,000 | 4.0 | 1.00× |
| supervisor+hardware | max | 1,000,000 | 2.08 | 0.48 | n/a (ns timeline) | 1.0 | 0.48× |
| supervisor+hardware | original | 1,000,000 | 2.00 | 0.50 | n/a (ns timeline) | 1.0 | 0.50× (`OriginalTempoMet=false`) |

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
