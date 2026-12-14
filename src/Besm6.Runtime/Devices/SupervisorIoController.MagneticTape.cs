using Besm6.Processor.Cpu;

namespace Besm6.Runtime;

/// <summary>
/// MG3..MG6 magnetic-tape controller and ES-5017 register-level model
/// (SIMH besm6_mg.c). No host tape transport is attached, so every unit stays
/// offline (SIMH mg_reset sets BITS(8) &lt;&lt; 8 = 0xFF00) and motion commands
/// latch the controller failure bit exactly as SIMH's unattached path.
/// </summary>
public sealed partial class SupervisorIoController
{
    private const uint MgOfflineStatus = 0xFF00; // BITS(8) << 8: all eight units offline.
    private const uint MgClearInterrupt = 0x800000; // 040000000 octal.
    private const uint EsStop = 1U << 12;
    private const uint EsMotion = 0x3FC; // ES_FWD..ES_UNLOAD (bits 2..9).

    private readonly MgController[] _mgControllers =
    [
        new(0), new(1), new(2), new(3)
    ];
    private uint _mgFail;

    public int MgSelectedUnit => _mgControllers[1].Selected;
    public uint MgErrors => _mgFail;

    /// <summary>Select the MG4 ES-5017 personality (SIMH set mg4 es).</summary>
    public void ConfigureMgEs(bool es) => _mgControllers[1].Es = es;

    private uint MgState(int controller) => (uint)_mgControllers[controller].Status;

    private void MgIo(int controller, uint op)
    {
        var c = _mgControllers[controller];
        int dev = (int)((op >> 7) & 7);
        int memory = (int)(((op & 0x1F000) >> 2) | ((op & 0x1800000) >> 8));
        int first = (controller & 1) * 2;
        for (int i = first; i <= first + 1; i++)
        {
            var target = _mgControllers[i];
            target.Op = op;
            target.Dev = dev;
            target.Memory = memory;
            target.Armed = true;
        }
        _mgFail &= ~c.MaskFail;
        _interrupts &= ~c.MaskFree;
        NotifyInterrupts();
    }

    private void MgFormat(uint op)
    {
        _mgControllers[3].Format = (int)(op & 3);
    }

    private void MgCtl(int unit, uint op)
    {
        if ((uint)unit >= 32) return;
        var c = _mgControllers[unit >> 3];
        int num = unit & 7;
        if (c.Es)
        {
            c.Selected = num;
            if ((op & MgClearInterrupt) != 0) _interrupts &= ~c.MaskDone;
            if ((op & EsStop) != 0) return;
            uint motion = op & EsMotion;
            if (motion == 0) return;
            // No ES-5017 tape transport is attached: SIMH es_ctl latches the
            // controller failure bit and performs no motion or interrupt.
            _mgFail |= c.MaskFail;
            NotifyInterrupts();
            return;
        }
        if (op == MgClearInterrupt)
        {
            _interrupts &= ~c.MaskDone;
            NotifyInterrupts();
            return;
        }
        if ((op & MgClearInterrupt) != 0)
            throw new ProcessorException("Clearing tape interrupts combined with another operation.");
        // All MG transports are absent/offline: SIMH mg_ctl latches failure.
        _mgFail |= c.MaskFail;
        NotifyInterrupts();
    }

    private int EsStatusRegister() => 0; // ES-5017 selected unit is never attached.
    private int EsErrorsRegister() => _mgControllers[1].Es ? _mgControllers[1].EsError : 0;
    private int EsCountRegister() => _mgControllers[1].Es ? _mgControllers[1].EsCount & 0x3FF : 0;

    private sealed class MgController
    {
        public MgController(int controller)
        {
            MaskDone = 1UL << (35 - controller); // GRP_CHAN3_DONE >> controller
            MaskFree = controller == 3 ? 1UL << 25 : 1UL << 26; // CHAN6_FREE / CHAN5_FREE
            MaskFail = (uint)(controller == 3 ? 2 : 4);
        }

        public uint Op;
        public int Dev;
        public int Memory;
        public int Format;
        public int LastMoving = -1;
        public uint Status = MgOfflineStatus;
        public ulong MaskDone;
        public ulong MaskFree;
        public uint MaskFail;
        public bool Armed;
        public bool Es;
        public int Selected;
        public int EsError { get; set; }
        public int EsCount { get; set; }
    }
}
