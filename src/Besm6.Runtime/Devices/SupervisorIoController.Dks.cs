using Besm6.Architecture.Numerics;

namespace Besm6.Runtime;

/// <summary>
/// DKS/E-60 shared-memory register model (SIMH besm6_dks.c), reached by
/// instruction 032/0132 when EXT32 is off. Native OS Dubna selects EXT32
/// (032 acts as 033), so this block is disabled by default. Memory, channel
/// selection, status word and the doorbell event follow SIMH; the terminal
/// transport/ring service is not emulated.
/// </summary>
public sealed partial class SupervisorIoController
{
    private const uint DksStatus = 0x400U << 2; // 0400 << DKS_CHAN(2)
    private const int DksChannel = 2;
    private const int DksDoorbell = 0x7FFF; // 077777 octal
    private const ushort DksDoorbellRing = 0x100; // 0400 octal

    private readonly ushort[][] _dksMemory =
    [
        new ushort[32768], new ushort[32768], new ushort[32768], new ushort[32768]
    ];
    private bool _dksEnabled;
    private uint _dksChannel;
    private IoEventToken? _dksPending;

    public bool DksEnabled => _dksEnabled;
    public uint DksCurrentChannel => _dksChannel;

    /// <summary>SIMH cpu ext32 (default on for OS Dubna); false routes opcode 032 to DKS.</summary>
    public bool Ext32Enabled { get; private set; } = true;
    public void ConfigureExt32(bool enabled) => Ext32Enabled = enabled;

    /// <summary>Opcode 032 read when EXT32 is off: SIMH ACC = dks_read(addr) &lt;&lt; 24.</summary>
    public Word48 ReadKadopam(uint address) => new((ulong)DksRead((int)(address & 0x7FFF)) << 24);

    /// <summary>Opcode 032/0132 write when EXT32 is off: low 16 bits of ACC.</summary>
    public void WriteKadopam(uint address, Word48 value) =>
        DksWrite((int)(address & 0x7FFF), (uint)value.Value);

    /// <summary>Enable/disable and reset the DKS model (SIMH dks_reset).</summary>
    public void ConfigureDks(bool enabled = true)
    {
        if (_dksPending is IoEventToken token) CancelIo(token);
        _dksPending = null;
        _dksEnabled = enabled;
        _dksChannel = 0;
        foreach (var memory in _dksMemory) Array.Clear(memory);
    }

    /// <summary>032 read: returns a 16-bit word into accumulator bits 25-40 in SIMH.</summary>
    public ushort DksRead(int address)
    {
        int addr = address & 0x7FFF;
        if (addr == 0) return (ushort)(_dksEnabled ? DksStatus : 0);
        if (addr == 2) return 0;
        return _dksMemory[_dksChannel & 3][addr];
    }

    /// <summary>0132 write: low 16 bits to the selected channel RAM.</summary>
    public void DksWrite(int address, uint accumulator)
    {
        int addr = address & 0x7FFF;
        ushort value = (ushort)(accumulator & 0xFFFF);
        if (addr == 0)
        {
            _dksChannel = (uint)(value & 7);
            return;
        }
        _dksMemory[_dksChannel & 3][addr] = value;
        if (!_dksEnabled || _dksChannel != DksChannel) return;
        if (addr == DksDoorbell && (value & DksDoorbellRing) != 0)
        {
            if (_dksPending is IoEventToken token) CancelIo(token);
            _dksPending = ScheduleIo(IoEventKind.Exchange, CompletionDelayTicks, () =>
            {
                _dksPending = null;
                // Without a connected E-60 terminal the ring is quiescent;
                // the event boundary itself matches SIMH's 20-tick service.
            });
        }
    }
}
