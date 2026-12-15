using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Assembler.Detection;
using Besm6.Processor.Memory;

namespace Besm6.Runtime.Loading;

/// <summary>
/// BESM-6 operator panel: ТР1–ТР7 at physical addresses 1–7 and the hardwired
/// program 9 that reads 32 zones from drum 25 into physical pages 0..31.
///
/// The C# object model already exposes physical 1..7 as panel registers
/// (<see cref="MappedMemoryBackend.GetPanel"/>/<see cref="MappedMemoryBackend.SetPanel"/>).
/// This class owns the switch values and the ROM substitution; it does not
/// execute instructions. It mirrors SIMH BESM6/besm6_mmu.c pult[9] and the
/// documented BUILD/pult9-25.b6 and BUILD/boot_dubna-25.b6 values.
/// </summary>
public sealed class Pult
{
    /// <summary>Values written by BUILD/boot_dubna-25.b6 (octal).</summary>
    /// <summary>Canonical boot_dubna.b6 values: MS drums 21/22 are modelled from disk 9.</summary>
    public static readonly ulong[] BootSwitchDefaults =
    [
        0x4000008000F4UL, // ТР1
        0x7D8000000001UL, // ТР2: actual boot-run.ini 3730; MS 21/22 from disk 9
        0x000000000000UL, // ТР3
        0x00FFFFFFUL,     // ТР4
        0x01000000UL,     // ТР5
        0xF0FFFF000070UL, // ТР6
        0x2C0060000UL, // ТР7: boot-run.ini override 1300 0140 0000 (instance 3, ESPRN=0)
    ];

    /// <summary>Experimental -25 path; needs real MS drums and is not the default.</summary>
    public static readonly ulong[] Drum25SwitchDefaults =
    [
        0x4000008000F4UL,
        0x1D8000000001UL,
        0x000000000000UL,
        0x00FFFFFFUL,
        0x01000000UL,
        0xF0FFFF000070UL,
        0x00000000C0060280UL, // 0000 0300 0140 1200: boot_dubna-25 TR7
    ];

    /// <summary>Canonical KUS 0140 0000: drum controller 2, unit 0, zone 0, page read.</summary>
    public const ulong CanonicalDrum0Kus = 0x000000060000UL;

    /// <summary>Experimental KUS 0140 1200: drum controller 2, drum 25, zone 0240.</summary>
    public const ulong ExperimentalDrum25Kus = 0x000000060280UL;

    // SIMH besm6_mmu.c pult[9] low 48-bit values. Word 0 is the mask of
    // hardwired cells 1..6. Word 1's VTM immediate is -31 decimal (32 pages),
    // not the assembler's octal -31. Word 6 is 010004 in the OS Dubna fork
    // (upstream has 010001); bit 2 moves the drum zone field.
    public static readonly ulong[] Program9 =
    [
        0x00000000007EUL,
        0x1A7FE1008007UL, // vtm -31(1), xta 7
        0x01B0022A6000UL, // ext 2, vtm 60000(2)
        0x0200002F8003UL, // ati, vlm 3(2)
        0x00B0061F8002UL, // arx 6, vlm 2(1)
        0x0D80010C0005UL, // stop 1, uj 5
        0x000000001004UL, // =10004
    ];

    private readonly MappedMemoryBackend _memory;
    private readonly ulong[] _switches = new ulong[7];
    private int _program;

    public Pult(MappedMemoryBackend memory)
    {
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        LoadBootSwitchDefaults();
    }

    /// <summary>Currently selected hardwired program (0 = switches, 9 = drum loader).</summary>
    public int Program => _program;

    public ulong GetSwitch(int number)
    {
        ValidateSwitch(number);
        return _switches[number - 1];
    }

    public void SetSwitch(int number, ulong value)
    {
        ValidateSwitch(number);
        _switches[number - 1] = value & Word48.Mask48;
        if (_program == 0) _memory.SetPanel((uint)number, MemoryWord50.Form(new(value), false, false));
        else if (number == 7) _memory.SetPanel(7, MemoryWord50.Form(new(value), false, false));
    }

    /// <summary>Load the canonical boot_dubna.b6 switch values.</summary>
    public void LoadBootSwitchDefaults()
    {
        for (int i = 0; i < 7; i++) _switches[i] = BootSwitchDefaults[i];
        if (_program == 0) ApplySwitches();
    }

    /// <summary>Clear all switch registers to zero (used by a raw power-on boot).</summary>
    public void ClearSwitches()
    {
        Array.Clear(_switches);
        if (_program == 0) ApplySwitches();
    }

    /// <summary>Load the experimental drum-25 switch values.</summary>
    public void LoadDrum25SwitchDefaults()
    {
        for (int i = 0; i < 7; i++) _switches[i] = Drum25SwitchDefaults[i];
        if (_program == 0) ApplySwitches();
    }

    /// <summary>
    /// Select a hardwired program. Program 9 replaces physical cells 1..6 with
    /// ROM words and leaves cell 7 as ТР7 (the KUS read by XTA 7). Program 0
    /// restores ТР1–ТР7.
    /// </summary>
    public void SelectProgram(int program)
    {
        if (program is not (0 or 9)) throw new ArgumentOutOfRangeException(nameof(program), "Only programs 0 and 9 are modelled.");
        _program = program;
        if (program == 0)
        {
            ApplySwitches();
            return;
        }
        for (uint number = 1; number <= 6; number++)
            _memory.SetPanel(number, MemoryWord50.Form(new(Program9[number]), false, false));
        _memory.SetPanel(7, MemoryWord50.Form(new(_switches[6]), false, false));
    }

    private void ApplySwitches()
    {
        for (uint number = 1; number <= 7; number++)
            _memory.SetPanel(number, MemoryWord50.Form(new(_switches[number - 1]), false, false));
    }

    /// <summary>Words 1..3 of the SIMH page-zero clear loop from the boot plan.</summary>
    public static Word48[] ClearPageZeroProgram()
    {
        var assemble = new AutoDetectingAssembler().AssembleWord;
        return
        [
            new Word48((ulong)assemble("xta 0, vtm 1777(1)")),
            new Word48((ulong)assemble("atx (1), utm -1(1)")),
            new Word48((ulong)assemble("v1m 2(1), stop")),
        ];
    }

    private static void ValidateSwitch(int number)
    {
        if (number is < 1 or > 7) throw new ArgumentOutOfRangeException(nameof(number));
    }
}
