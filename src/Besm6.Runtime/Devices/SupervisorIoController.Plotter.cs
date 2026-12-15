namespace Besm6.Runtime;

/// <summary>CalComp plotter (CLC, reference model) register and PRP contract.</summary>
public sealed partial class SupervisorIoController
{
    private const uint PlotterPrpBit = 1U << 7; // PRP_PLOTTER (0o200)
    private bool _plotterAttached;
    private IoEventToken? _plotterPending;
    private ulong _plotterTicks = 1_000; // reference CLC_RATE = 1 ms.

    /// <summary>One plotter movement/output word (reference clc_output/clc_move).</summary>
    public event Action<bool, ulong>? PlotterOutput;

    /// <summary>Pending plotter ready delay in functional ticks (reference CLC_RATE 1 ms).</summary>
    public ulong PlotterTicks
    {
        get => _plotterTicks;
        set { if (value == 0) throw new ArgumentOutOfRangeException(nameof(value)); _plotterTicks = value; }
    }

    public bool PlotterAttached => _plotterAttached;

    /// <summary>Attach/detach the single CalComp plotter (reference clc_attach/detach/reset).</summary>
    public void ConfigurePlotter(bool attached = true)
    {
        if (_plotterPending is IoEventToken token) CancelIo(token);
        _plotterPending = null;
        _plotterAttached = attached;
        if (attached) _peripheral |= PlotterPrpBit;
        else _peripheral &= ~PlotterPrpBit;
        NotifyInterrupts();
    }

    /// <summary>002 035: plotter output word. Returns false when no plotter is attached.</summary>
    private bool PlotterWrite(ulong value)
    {
        if (!_plotterAttached) return false;
        PlotterOutput?.Invoke(false, value & 0xFFFFFFFFFFFFUL);
        _peripheral &= ~PlotterPrpBit;
        if (_plotterPending is IoEventToken token) CancelIo(token);
        _plotterPending = ScheduleIo(IoEventKind.Plotter, _plotterTicks, () =>
        {
            _plotterPending = null;
            if (_plotterAttached) _peripheral |= PlotterPrpBit;
            NotifyInterrupts();
        });
        NotifyInterrupts();
        return true;
    }

    /// <summary>033 0152: direct pen movement. Does not clear PRP_PLOTTER or schedule a delay.</summary>
    private bool PlotterMove(ulong value)
    {
        if (!_plotterAttached) return false;
        PlotterOutput?.Invoke(true, value & 0xFFFFFFFFFFFFUL);
        return true;
    }

    /// <summary>033 034: reference clc_unmasked when the plotter mask bit is newly opened.</summary>
    private void PlotterUnmasked()
    {
        if (_plotterAttached && _plotterPending is null) _peripheral |= PlotterPrpBit;
    }

    /// <summary>033 4153: bit 20 (1&lt;&lt;19) is set only when no plotter is attached.</summary>
    private uint ReadPlotterStatus() => _plotterAttached ? 0U : (1U << 19);
}
