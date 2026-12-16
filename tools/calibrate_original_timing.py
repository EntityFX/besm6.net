#!/usr/bin/env python3
"""Replay one Whetstone pass through candidate statistical calendars.

The functional job runs at max speed; shadow calendars never change its timer
or state. Reduced-pass results are extrapolations, not final benchmark scores.
Build the Release CLI first, then validate the chosen model on all eight passes.

The default shadow model follows the documented 4 BRS + 4 BRCh + 8 BRZ
organization with a 330 ns buffer hit and raw math assumptions inside the book's
55-90 us envelope. By default the reference is the published 2017 model run (not
a physical-machine measurement). A physical-machine reference can be supplied
with --reference-seconds (eight Whetstone section times, in seconds); with
--fit-reference the two empirical coefficients (originalMathFactor,
originalTimeFactor) are solved from the total time and the N5+N8 total using two
linear probe runs, without hardcoding benchmark names or addresses in production
code.
"""
import argparse
import json
import math
from pathlib import Path
import subprocess
from xml.sax.saxutils import escape

ROOT = Path(__file__).resolve().parents[1]
# Historical default: published 2017 model Whetstone section times (seconds).
REFERENCE = [.293, 2.674, 4.477, 7.280, 18.361, 35.720, 13.963, 16.087]

PROBE = r'''
using System.Text.Json;
using Besm6.Runtime;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Timing;
using Besm6.Architecture;
using Besm6.Architecture.Isa;
var machine = new MachineCore();
var loader = new DubnaLoader(machine, args[0]) {
    Speed = ExecutionSpeed.Max, GuestClockEnabled = true, UseWallClock = false,
    InstructionLimit = 2000000000, HangDetect = false, Output = _ => { }
};
var factors = JsonSerializer.Deserialize<double[]>(args[2])!;
var models = factors.Select(f => new HostedOriginalTiming(machine.Cpu.State, machine.Cpu,
    new HostedTimingParameters(1, 900, OperandTransfersOverlapControl: true,
        UseUnnormalizedMinimum: true, RetainStoredOperands: true,
        OperandBufferCapacity: (int)f,
        MathFactor: double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture),
        ModelTimeFactor: double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture)))).ToArray();
var samples = models.Select(_ => new List<ulong>()).ToArray();
machine.Cpu.TraceInstruction += (_, _, raw, _) => {
    var instruction = InstructionCodec.DecodeHalf(raw);
    if ((uint)instruction.Opcode != 0x28) return;
    uint address = (instruction.Address + (machine.Cpu.State.CActive ? machine.Cpu.State.C : 0)
        + machine.Cpu.GetM(instruction.Register)) & 0x7fff;
    if (address == 28808)
        for (int i=0; i<models.Length; i++) samples[i].Add(models[i].Nanoseconds);
};
try {
    var run = loader.RunScript(args[1]);
    if (!run.Success || !loader.HaltedByStop) throw new Exception("Probe did not reach STOP");
    // CTIME calls before/after each of eight sections, second (CPU) result only.
    if (samples.Any(s => s.Count != 16)) throw new Exception("Unexpected CTIME boundaries");
    var results = factors.Select((factor, i) => new {
        operandBufferCapacity = factor,
        sectionSeconds = Enumerable.Range(0,8).Select(section =>
            (samples[i][2*section+1] - samples[i][2*section]) / 1e9 * 8 /
            (section == 0 ? 10 : 1)).ToArray()
    });
    Console.WriteLine(JsonSerializer.Serialize(results));
} finally { foreach (var model in models) model.Dispose(); }
'''


def solve_factors(reference, first, second, math1=1.0, math2=2.0):
    """Solve tf*(A + mf*M) = target from two probe runs at tf=1."""
    def split(x1, x2):
        # x1 = A + math1*M, x2 = A + math2*M; tf was 1 in both probes.
        m = (x2 - x1) / (math2 - math1)
        return x1 - math1 * m, m
    total_a, total_m = split(sum(first), sum(second))
    n58_a, n58_m = split(first[4] + first[7], second[4] + second[7])
    total_target = sum(reference)
    n58_target = reference[4] + reference[7]
    denominator = n58_target * total_m - total_target * n58_m
    if abs(denominator) < 1e-12:
        raise ValueError('Reference cannot separate time and math coefficients')
    math_factor = (total_target * n58_a - n58_target * total_a) / denominator
    if not math.isfinite(math_factor) or math_factor <= 0:
        raise ValueError(f'Fitted math factor is not positive: {math_factor}')
    time_factor = total_target / (total_a + math_factor * total_m)
    if not math.isfinite(time_factor) or time_factor <= 0:
        raise ValueError(f'Fitted time factor is not positive: {time_factor}')
    return time_factor, math_factor


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--operand-capacities', nargs='+', type=int, default=[4,8,16])
    parser.add_argument('--math-factor', type=float, default=1)
    parser.add_argument('--time-factor', type=float, default=1)
    parser.add_argument('--reference-seconds', nargs=8, type=float, default=None,
                        metavar='N1..N8', help='Historical Whetstone section times in seconds')
    parser.add_argument('--fit-reference', action='store_true',
                        help='Solve time/math factors for --reference-seconds using two probe runs')
    parser.add_argument('--write-config', type=Path, default=None,
                        help='Optional JSON config path for the fitted coefficients')
    args = parser.parse_args()
    if args.output.exists():
        parser.error('Choose a fresh output directory')
    if any(not 1 <= factor <= 64 for factor in args.operand_capacities):
        parser.error('Operand capacities must lie in [1, 64]')
    if any(not math.isfinite(value) or value <= 0 for value in (args.math_factor, args.time_factor)):
        parser.error('Math/time factors must be finite and positive')
    reference = args.reference_seconds or REFERENCE
    if len(reference) != 8 or any(not math.isfinite(v) or v <= 0 for v in reference):
        parser.error('Reference must contain eight positive finite section times')
    directory = args.output.resolve()
    directory.mkdir(parents=True)
    source = (ROOT / 'examples/whetstone-longbottom-forex.dub').read_text()
    if source.count('IX=1,8') != 8:
        raise ValueError('Unexpected Whetstone loop structure')
    deck = directory / 'one-pass.dub'
    deck.write_text(source.replace('IX=1,8', 'IX=1,1'))
    dlls = ROOT / 'src/Besm6.Cli/bin/Release/net8.0'
    references = ''.join(f'<Reference Include="{name}"><HintPath>{escape(str(dlls / (name + ".dll")))}</HintPath></Reference>'
        for name in ('Besm6.Runtime','Besm6.Processor','Besm6.Architecture','Besm6.Assembler'))
    (directory / 'Probe.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
        '<OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework>'
        '<AssemblyName>Besm6.Runtime.Tests</AssemblyName><ImplicitUsings>enable</ImplicitUsings>'
        '</PropertyGroup><ItemGroup>' + references + '</ItemGroup></Project>')
    (directory / 'Program.cs').write_text(PROBE)
    subprocess.run(['dotnet','build',str(directory / 'Probe.csproj'),'-c','Release'], check=True)
    probe_dll = directory / 'bin/Release/net8.0/Besm6.Runtime.Tests.dll'

    def run_probe(math_factor, time_factor):
        result = subprocess.run(['dotnet', str(probe_dll),
            str(ROOT/'tapes'), str(deck), json.dumps(args.operand_capacities),
            str(math_factor), str(time_factor)], capture_output=True,
            text=True, check=True, timeout=600)
        return json.loads(result.stdout)

    fit = None
    if args.fit_reference:
        capacity = [args.operand_capacities[0]]
        first = run_probe(1.0, 1.0)[0]['sectionSeconds']
        second = run_probe(2.0, 1.0)[0]['sectionSeconds']
        time_factor, math_factor = solve_factors(reference, first, second)
        fit = {
            'timeFactor': time_factor,
            'mathFactor': math_factor,
            'algorithm': 'tf*(A + mf*M), fitted from total and N5+N8 reference sums',
            'referenceSeconds': reference,
        }
        args.math_factor, args.time_factor = math_factor, time_factor
        if args.write_config is not None:
            args.write_config.write_text(json.dumps({
                'speed': 'original',
                'guestClock': True,
                'useWallClock': False,
                'originalTimeFactor': round(time_factor, 6),
                'originalMathFactor': round(math_factor, 6),
            }, indent=2) + '\n')
        print('fitted timeFactor', round(time_factor, 9),
              'mathFactor', round(math_factor, 9))

    candidates = run_probe(args.math_factor, args.time_factor)
    for candidate in candidates:
        seconds = sum(candidate['sectionSeconds'])
        candidate['extrapolatedMwips'] = 80 / seconds
        candidate['relativeSectionErrors'] = [actual / expected - 1 for actual,expected
            in zip(candidate['sectionSeconds'], reference)]
        print(candidate['operandBufferCapacity'], 'MWIPS', round(80/seconds,6),
              'seconds', [round(value,3) for value in candidate['sectionSeconds']])
    (directory / 'results.json').write_text(json.dumps(dict(
        scope='One-pass shadow replay, extrapolated to eight passes; fit evidence, not independent validation',
        referenceSeconds=reference, mathFactor=args.math_factor, timeFactor=args.time_factor,
        fit=fit, candidates=candidates), indent=2) + '\n')


if __name__ == '__main__':
    main()
