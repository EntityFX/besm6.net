# Native OS Dubna — boot/card debug status

Snapshot: 2026-12-13 (historical debug handoff; current verified state and phases 1–5
are in `modes-and-media.md` and `native-boot-hypothesis-tree.md`).

See also: [`native-boot-hypothesis-tree.md`](native-boot-hypothesis-tree.md) — hypothesis tree,
statistics, and the list of refuted (dead) branches. Do not re-open dead branches without new data.

## Goal / acceptance

Cold-boot the native C# BESM-6 OS Dubna and run the card job end-to-end:

- full native cold boot reaches `ПЛАНИРОВЩИК`;
- card job reaches `033 0150`, `CardControl`, `Ш01:HELLO` / `0400-КШ01-...`;
- printer listing is non-empty;
- `--no-card` exits 0 and reaches `ПЛАНИРОВЩИК`;
- Processor/Runtime/Web/CLI tests stay green;
- no hardcoded guest words/special PC workarounds.

## Current status

**Achieved** (verified 2026-12-14 at HEAD `2fff81a`, clean media, build 0/0).

- no-card: `besm6 os examples/machines/native-dubna-card.json --no-card --drum25 --printer 2 --limit 140000000 --json`
  → exit 0, `Planner`, `plannerReached=true`.
- card (probe): `NativeBootProbe --config examples/machines/native-dubna-card.json --drum25 --run-card-job --trace-card`
  → exit 0, 1221 card/vu events (`[card] control=01` → `00` + column/[vu] data), console tail:
  `ПЛАНИРОВЩИК / А1Р / 01В / Ш01:НЕLLО / 0400-КШ01-00.00.18-НЕLLО`;
  printer 77 lines (12 non-empty), last `*NAME HELLO`.
- card (CLI): `besm6 os examples/machines/native-dubna-card.json --drum25 --printer 2 --printer-out listing.txt --limit 400000000 --json`
  → exit 0, `cardJobCompleted=true`, listing 88 lines with `*NAME HELLO`.
- tests: Processor 1676 / Runtime 1565 / Web 60 / CLI 52 — all passed, 0 skipped.

Final-leg causes fixed: `42dce75` `CONS_READY[0]/[1]` in `READY2`; `16a7854` tag-0 parity
class (non-command, operands readable — matching SIMH default `NOCACHE/NOCHECK`; the interim
operand-invalid mapping caused the disk9 zone-34 retry / `МДСТОП30`); `2fff81a` card
completion waits for the job-end marker and listing; plus RMR 41–48 (`4f4b115`), `iintr`,
`corr_stack`, panel exemption, `GRP_RAM_CHECK`, `mux_clear`/PRP, reset `GRP/MGRP`, `CAN_PRINT`.

## Branch state

Recent product commits (may be followed by reverts/fixes):

```text
d510010 Revert "Latch GRP_SLAVE only when accepting a peripheral interrupt"
1e2ff42 Revert "Restore canonical boot without eager KMD free bits"
c885ad4 Restore canonical boot without eager KMD free bits
8db0b1f Latch GRP_SLAVE only when accepting a peripheral interrupt
d76e9e1 Raise the SIMH slow clock in the native OS boot
1856c70 Honor the SIMH printer motor ramp-up in the native OS session
45b7f09 Skip only the exact SIMH Dubna dispatcher idle loop
e03d417 Match SIMH drum/disk exchange latency in the native OS session
304d961 Accept external interrupts only at left-half boundaries
ab4cd63 Use the SIMH -25 boot for the native card configuration
52b7e46 Port SIMH persistent BRZ write cache with pseudo-LRU
```

Working tree should be clean except user `docs/*.pdf`/`docs/*.pptx` and the helper
`tools/Use-CleanMedia.ps1`.

## Clean media rule (important)

Canonical media: `C:\projects\os-dubna\BUILD\data\base`.

Every SIMH reference run must use a fresh copy in a separate directory
(`C:\projects\simh\run-clean\data`), never the dirty `run-card\data`.

Use `tools/Use-CleanMedia.ps1` and verify SHA256:

```text
disk9.bin   0ADAB2055C27E44C2C13D455AEB6C01DFDB23A7B232E2F18E4CCEB0ACE7918EA
disk11.bin  703029EC5F27FA7FEA4D150533CFB2A7268EB5A62799DF8B7F1ECF5FF854516B
dubdrum1.bin 84CCCB6DF895D6EEA2C6D60EF8F3BF842949D9F3726857A185A3DEEE4300A9C6
dubdrum2.bin 9ED31BA2CF33EC1524026D816E5E6B9FF579659B801E4F2158A2E6504E0E3C43
```

The current base drums are modified relative to `os-dubna` git HEAD; this is the
current `mk-base.sh` build. Do not overwrite base without an explicit decision.

## What is verified / already fixed

- `-25` boot selection for `native-dubna-card.json`.
- External interrupts accepted only at left-half boundaries; SPSW no longer
  captures right-half/mod at external entry.
- Persistent SIMH BRZ write cache / pseudo-LRU.
- `0o25504`/`0o70206` were investigated and are not the current root.
- 32-zone `Pult.Program9` / `drum25` loader is bit-identical to `pult9-25` and
  reads 32 zones; `[0o757]` is not the blocker.
- Drum/disk exchange latency in the native session (20 us).
- Printer motor ramp-up.
- SIMH slow clock in the native boot.
- Clean SIMH reference completes the card listing; the earlier "clean SIMH hangs"
  was a missing `fgrep` in `card-run.ini`, not guest work.
- `0o70206` task word is correct; the A1P indirect pointer/task-slot state is not.

## Current blockers

### B1. Idle-loop predicate regression at `0o747A`

`45b7f09` narrowed `TryGetDubnaIdleTarget` to only the exact
`PC==0o4440` / `RUU==047` / word `067704440` loop. That broke the pre-planner
idle loop at `0o747A`: after `T`, the guest spins and never prints
`Д-2500` / `УСТАНОВИТЕ` / `ПЛАНИРОВЩИК`.

SIMH has **two** idle paths:

1. exact dispatcher loop:
   `RUU==047 && PC==04440 && RK==067704440`;
2. guarded `dubna_idle_loop` shape path (`sim_idle_enab`):
   `a2==0757`, `a1==a3`, zero register fields.

The finite pre-planner delay at `0o72172` must **not** be treated as idle.
Fix: restore the guarded shape path (with the exact SIMH guards) while keeping
the exact `0o4440` path.

### B2. A1P task-slot / task-status divergence

After A1P, the first remaining value divergence:

```text
0o75237 R Atx 02031
C#:   0
SIMH: 0o100000000000000
```

and immediately before:

```text
0o75234 R Aax 02032
```

The producer is the `02031`/`02032` flag sequence written at
`0o06426 R` and `0o75240 L`. C# and SIMH write the same PC sites, but the value
carried into `Aex 02031`/`Atx 02031` differs (`0o2000...` vs `0o2100...`).
This is downstream of the task-slot/task-status allocation; `0o70206` is correct.
It makes `0o72744 R Uza 73147` fall through in C#, queues `INITDISP`, and stops at
`0x13C1`.

Earlier related state (before the current revert/regression):

```text
0o5750 Xta 6157(16): [0o6173] SIMH 0o3000000000032, C# 0o3000000000030
0o5756 Asn 66:        M15 SIMH 0o64000, C# 0o60000
```

## Exact reproduction commands

C# product no-card (correct harness; bare `NativeBootProbe` without
`--run-card-job` does **not** type the operator dialog):

```powershell
dotnet run -c Release --no-build --project src\Besm6.Cli\Besm6.Cli.csproj -- `
  os examples\machines\native-dubna-card.json --no-card --drum25 --printer 2 --limit 140000000 --json
```

C# card probe/reference:

```powershell
dotnet run -c Release --no-build --project tools\NativeBootProbe -- `
  --config examples\machines\native-dubna-card.json --drum25 --run-card-job --limit 140000000
```

Important: `NativeBootProbe` reads `drum25` from the CLI flag, not from the JSON
configuration.

Clean SIMH reference (bounded; do not use the `fgrep` tail):

```powershell
cd C:\projects\simh\run-clean
besm6.exe card-run.ini hello.deck
```

The listing is `output.txt`; it ends with the `**************************************************************`
trailer. The stock `card-run.ini` final `fgrep` check is unavailable on this host
and must not be used as a bounded runner.

## Next steps

1. Fix B1: guarded SIMH shape idle path; verify no-card CLI reaches planner.
2. Fix B2: task-slot/`02031` producer; verify full card acceptance.
3. Run build/tests and the exact no-card/card commands; commit only verified
   product changes.
4. Keep diagnostics out of commits; keep media clean.

## Pitfalls

- C# has no octal literals: use `0x`/decimal in code; `0o` only in logs. A
  literal like `0o25504` does not compile.
- Do not compare against `simh-lockstep-boot.txt` from an older image.
- Do not use `run-card\data` after a SIMH run; it is dirty.
- Do not hardcode `0o10000`, `0o70205/0206`, `0xF0B/0x13C1`, or `vtm`.
- Do not use `go until` without a timeout; it can spin forever.
- Do not touch user `docs/*.pdf` / `docs/*.pptx`.
