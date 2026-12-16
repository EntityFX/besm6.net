# Extracode latency and model time (C# reference)

**Status: MODELED/emulated time.** These numbers are scheduler ticks of the
functional C# reference, not hardware timing, P&R results, fmax or wall-clock.
Date: 2026-12-11.

## 1. What is "model time"?

The functional execution domain has one clock and one scheduler:

* `MachineCore.Clock` / `MachineCore.ModelTicks` (`ISimulationClock.Tick`).
* One **completed functional instruction advances the clock by exactly one
  tick** (`FunctionalProcessorSimulation.Step`, `MachineCore.TicksPerInstruction = 1`).
  Attempts that fault before completing do not advance it.
* Device completion events are queued on the same tick domain
  (`EventScheduler`). `SupervisorIoController.CompletionDelayTicks` defaults to
  **20 ticks** for a drum/disk/console exchange.
* The hardware execution owner has a separate nanosecond `HardwareTimeline`;
  the two time domains are independent. This document covers the functional
  supervisor/native path only.
* Consequently the functional 20-tick completion delay (2.0 µs at 10 MHz) must
  not be equated with the hardware defaults `ExchangeReadyNs` /
  `ConsoleReplyNs = 20 000` ns (20 µs). The latter are explicit nanosecond
  transcript calibrations in `HardwareSupervisorDefaults`; the 10× difference
  is intentional model calibration, not a unit conversion.

CLI `besm6 machine ...` prints `modelTicks`, `modelSecondsAt10Mhz` and
`deviceLatency`; `tools/NativeBootProbe` prints the same plus native-boot
stages. `MachineCore.CreateNativeDubna128K()` exposes `ModelTicks`.

## 2. Hosted extracodes (E50..E77)

The default hosted reference (`ExtracodeHandler`) services a numeric extracode
**inside the instruction that issued it**. It has no scheduler delay, so its
modeled service latency is **0 ticks** (`ExtracodeHandler.Latency`, sample
`E50 = 0`). This is honest: hosted services do not model device busy time.

This path is still the default for `DubnaLoader` jobs; the existing hosted
MONSYS/job reference is unchanged.

## 3. Guest/service path (reference model)

When the machine is the native supervisor profile and no host dispatcher is
installed, э50..э77 enter the guest vector `0x140 + opcode` (e.g. E70 → `0x178`,
octal 0o570). `002`, `032`, `033`, `046`, `047` and `IJ` execute in the CPU;
unlike whole-word э50..э77 they **resume the right half** of the current word.

Measured by `ExtracodeLatencyTests.GuestOwnedExtracodeEntersVectorAndDeviceLatencyIsTwentyTicks`:

| Step | Modeled latency |
|---|---:|
| `*70` entry to guest vector, handler `033 2` issue | 0 ticks before the exchange is queued |
| drum controller completion (`GRP` free / done) | **20 ticks** (`CompletionDelayTicks`) |
| 20 ticks at 10 MHz | **2.0 µs** |
| 20 ticks at 8.33 MHz | 2.40 µs |
| 20 ticks at 66.67 MHz | 0.30 µs |

`SupervisorIoController.Latency` records per device (`drum1`, `drum2`, `disk`,
`disk-header`, `console1`, `console2`) with request count, total/min/max/last
ticks. The same API is printed as `deviceLatency` by the CLI.

## 4. Can a guest measure delay?

Yes, but only with the resolution the guest interface exposes:

* **Extracode/device completion**: GRP “free/done” bits (e.g. drum 1/2 bits
  46/45, channel 3/4 bits 29/28) and PRP console bits. The guest sees a
  completion, not a cycle count. Its observable resolution is bounded by the
  modeled service delay (20 ticks by default) plus the polling loop.
* **Interval timer**: `GRP_TIMER` (bit 40). In this functional model the timer
  period is expressed in scheduler ticks; the host chooses it
  (`StartTimer(periodTicks)` / `ConfigureConsole(timerPeriodTicks)`). A true
  300 Hz rate at clock *F* requires `period = F / 300` (e.g. 33,333 ticks at
  10 MHz); the native probe's default 4,000 ticks is a functional choice, not
  a claim of 300 Hz.
* **Modeled vs wall clock**: `ModelTime.TicksToSeconds(ticks, clockMhz)` is an
  explicit scaling of model ticks. It is not derived from `Stopwatch` and is
  deterministic. Do not call the result hardware time.

The guest cannot observe sub-tick time: the smallest unit in this model is one
completed instruction tick (0.1 µs at 10 MHz, 0.12 µs at 8.33 MHz). Hosted
extracodes always report 0 ticks because they are synchronous.

## 5. Native cold-boot measurements

`tools/NativeBootProbe --config examples/machines/native-dubna-media.json`
(media roles come only from the config; no image filename is hardcoded):

* Clear page 0 via ТР1–ТР3: STOP, 3,072 instructions.
* Program 9 from drum 25: STOP, 524,483 instructions, **32 completed drum-2
  transfers** (then DD itself issues the remaining transfers; total observed
  35).
* Dispatcher start at octal 1000 succeeds; DD reaches the page-verify/checksum
  region around octal `0o25646`, then calls `0o72663` (page 29), which contains
  data/zero rather than the expected overlay and stops on instruction control.
  No banner, `!!!`, date or `T` was captured. `hardwareOsBootProven=false`; this
  is **not** M1 and not a native OS boot proof.

The C# native path is a faithful CPU/device/panel experiment, but the console
dialog and the DD checksum/device wait are not yet complete in this reference.
The RTL project reports a similar DD page-verify loop as its furthest native
milestone.
