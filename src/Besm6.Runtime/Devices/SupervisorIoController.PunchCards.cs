using Besm6.Runtime.Devices;

namespace Besm6.Runtime;

/// <summary>
/// Supervisor punch-card output (PI, reference model) and paper-tape
/// punch (PL80, reference model). The register, READY2, PRP and timing
/// contracts follow reference; a device that was never configured stays not ready
/// and ignores writes.
/// </summary>
public sealed partial class SupervisorIoController
{
    private const int PiStrike = 0;
    private const int PiMove = 1;
    private const int PiCheck = 2;
    private const int PiLast = PiStrike + 3 * 12 - 1;
    private const int PiPause = PiLast + 1;
    private const int PiIdle = PiPause + 1;

    private const uint Pi1ReadyBit = 1U << 15;
    private const uint Pi1StartBit = 1U << 14;
    private const uint Pl1ReadyBit = 1U << 11;
    private const uint CardPunch1PunchBit = 1U << 17;
    private const uint CardPunch1CheckBit = 1U << 19;
    private const uint PaperPunch1Bit = 1U << 15;

    private readonly CardPunchUnit[] _cardPunches = [new(), new()];
    private readonly PaperPunchUnit[] _paperPunches = [new(), new()];
    private ulong _cardPunchTicks = 20_000; // reference PI_RATE = 20 ms.
    private ulong _paperPunchTicks = 12_500; // reference PL_RATE = 12.5 ms.

    /// <summary>One card-punch line cycle (functional ticks; reference PI_RATE 20 ms).</summary>
    public ulong CardPunchTicks
    {
        get => _cardPunchTicks;
        set { if (value == 0) throw new ArgumentOutOfRangeException(nameof(value)); _cardPunchTicks = value; }
    }

    /// <summary>One paper-tape punch character cycle (functional ticks; reference PL_RATE 12.5 ms).</summary>
    public ulong PaperPunchTicks
    {
        get => _paperPunchTicks;
        set { if (value == 0) throw new ArgumentOutOfRangeException(nameof(value)); _paperPunchTicks = value; }
    }

    /// <summary>Completed card-punch image when the card leaves the punch station (not culled).</summary>
    public event Action<int, PunchCardImage>? CardPunched;

    /// <summary>One punched paper-tape byte written by 033 0170/0171.</summary>
    public event Action<int, byte>? PaperTapePunched;

    /// <summary>Attach or detach a PI punch-card output unit (0 or 1).</summary>
    public void ConfigureCardPunch(int unit, bool attached = true)
    {
        ValidateDrum(unit);
        var state = _cardPunches[unit];
        if (state.Pending is IoEventToken token) CancelIo(token);
        state.Pending = null;
        state.Attached = attached;
        state.State = PiIdle;
        state.Cur = 0;
        state.Running = false;
        Array.Clear(state.Image, 0, state.Image.Length);
        uint ready = Pi1ReadyBit >> (unit * 2);
        uint start = Pi1StartBit >> (unit * 2);
        _ready2 &= ~(ready | start);
        if (attached) _ready2 |= ready | start;
        _peripheral &= ~((CardPunch1PunchBit | CardPunch1CheckBit) >> unit);
        NotifyInterrupts();
    }

    /// <summary>Attach or detach a PL80 paper-tape punch unit (0 or 1).</summary>
    public void ConfigurePaperTapePunch(int unit, bool attached = true)
    {
        ValidateDrum(unit);
        var state = _paperPunches[unit];
        if (state.Pending is IoEventToken token) CancelIo(token);
        state.Pending = null;
        state.Attached = attached;
        uint ready = Pl1ReadyBit >> unit;
        _ready2 &= ~ready;
        if (attached) _ready2 |= ready;
        NotifyInterrupts();
    }

    private void ControlCardPunch(int unit, uint command)
    {
        var state = _cardPunches[unit];
        uint ready = Pi1ReadyBit >> (unit * 2);
        uint start = Pi1StartBit >> (unit * 2);
        if ((_ready2 & ready) == 0) return;
        // reference pi_control: cmd &= 011 (octal), i.e. start/cull bits 0 and 3.
        uint cmd = command & 0x9;
        switch (cmd)
        {
            case 0:
            case 8: // stop / stop with culling
                if (state.State == PiLast) CardPunchOutput(unit, (cmd & 8) != 0);
                CancelCardPunchPending(unit);
                state.State = PiIdle;
                _ready2 |= start;
                NotifyInterrupts();
                break;
            case 1:
            case 9: // start without/with culling
                switch (state.State)
                {
                    case PiIdle:
                        ScheduleCardPunch(unit, _cardPunchTicks);
                        break;
                    case PiPause:
                        break;
                    case PiLast:
                        state.Running = true;
                        CardPunchOutput(unit, (cmd & 8) != 0);
                        break;
                    default:
                        state.Running = true;
                        break;
                }
                break;
        }
    }

    private void ScheduleCardPunch(int unit, ulong ticks)
    {
        var state = _cardPunches[unit];
        CancelCardPunchPending(unit);
        state.Pending = ScheduleIo(IoEventKind.CardPunch, ticks, () => CardPunchEvent(unit));
    }

    private void CancelCardPunchPending(int unit)
    {
        var state = _cardPunches[unit];
        if (state.Pending is IoEventToken token) CancelIo(token);
        state.Pending = null;
    }

    private void CardPunchEvent(int unit)
    {
        var state = _cardPunches[unit];
        state.Pending = null;
        if (++state.State > PiIdle) state.State = PiStrike;
        uint punchBit = CardPunch1PunchBit >> unit;
        uint checkBit = CardPunch1CheckBit >> unit;
        uint start = Pi1StartBit >> (unit * 2);
        switch (state.State)
        {
            case PiLast:
                _ready2 &= ~start;
                break;
            case PiPause:
                _ready2 |= start;
                state.State = PiIdle;
                if (state.Running)
                {
                    ScheduleCardPunch(unit, _cardPunchTicks);
                    state.Running = false;
                }
                else
                {
                    CardPunchOutput(unit, cull: false);
                }
                break;
        }
        if (state.State <= PiLast)
        {
            switch (state.State % 3)
            {
                case PiStrike:
                    _peripheral |= punchBit;
                    ScheduleCardPunch(unit, Math.Max(1, _cardPunchTicks / 3));
                    break;
                case PiMove:
                    _peripheral &= ~punchBit;
                    ScheduleCardPunch(unit, Math.Max(1, (2 * _cardPunchTicks) / 3));
                    break;
                case PiCheck:
                    _peripheral |= checkBit;
                    ScheduleCardPunch(unit, _cardPunchTicks);
                    break;
            }
        }
        NotifyInterrupts();
    }

    private void CardPunchOutput(int unit, bool cull)
    {
        var state = _cardPunches[unit];
        state.Cur = (state.Cur + 1) % 3;
        int card = state.Cur;
        if (!cull) CardPunched?.Invoke(unit, BuildCardPunchImage(state.Image, card));
        for (int line = 0; line < 12; line++)
            for (int position = 0; position < 4; position++)
                state.Image[card, line, position] = 0;
    }

    private static PunchCardImage BuildCardPunchImage(uint[,,] image, int card)
    {
        var bytes = new byte[PunchCardImage.MemoryImageSize];
        for (int line = 0; line < 12; line++)
            for (int position = 0; position < 4; position++)
            {
                uint bits = image[card, line, position];
                for (int bit = 19; bit >= 0; bit--)
                {
                    if (((bits >> bit) & 1) == 0) continue;
                    int column = position * 20 + (19 - bit);
                    bytes[PunchCardImage.ByteOffset(line, column)] |= (byte)(0x80 >> (column % 8));
                }
            }
        return PunchCardImage.FromMemoryImage(bytes);
    }

    private void CardPunchWrite(int index, uint value)
    {
        int unit = index >> 2;
        int card = _cardPunches[unit].Cur;
        int position = (index & 3) ^ 3;
        var state = _cardPunches[unit];
        int line = state.State / 3;
        if (line > 11 || state.State % 3 != PiStrike) return;
        state.Image[card, line, position] = value & 0xFFFFF;
    }

    private uint CardPunchRead(int index)
    {
        int unit = index >> 2;
        int position = (index & 3) ^ 3;
        var state = _cardPunches[unit];
        int card = (state.Cur + 2) % 3;
        int line = state.State / 3;
        if (line > 11 || state.State % 3 != PiCheck) return 0xFFFFF;
        return state.Image[card, line, position] ^ 0xFFFFF;
    }

    private void ControlPaperTapePunch(int unit, uint command)
    {
        var state = _paperPunches[unit];
        uint ready = Pl1ReadyBit >> unit;
        if ((_ready2 & ready) == 0) return;
        byte value = (byte)(command & 0xFF);
        PaperTapePunched?.Invoke(unit, value);
        uint punchBit = PaperPunch1Bit >> unit;
        _peripheral &= ~punchBit;
        _ready2 &= ~ready;
        if (state.Pending is IoEventToken token) CancelIo(token);
        state.Pending = ScheduleIo(IoEventKind.PaperPunch, _paperPunchTicks, () =>
        {
            state.Pending = null;
            _peripheral |= punchBit;
            _ready2 |= ready;
            NotifyInterrupts();
        });
        NotifyInterrupts();
    }

    private sealed class CardPunchUnit
    {
        public bool Attached;
        public int State = PiIdle;
        public int Cur;
        public bool Running;
        public readonly uint[,,] Image = new uint[3, 12, 4];
        public IoEventToken? Pending;
    }

    private sealed class PaperPunchUnit
    {
        public bool Attached;
        public IoEventToken? Pending;
    }
}
