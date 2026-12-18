using Besm6.Runtime.Devices;

namespace Besm6.Runtime;

/// <summary>
/// Two VU card readers, following reference model: a control word on
/// 033 0150/0151, two columns per GRP sync on 04150/04154, READY2 bits on
/// 04102 and the wired PRP end-of-card bits. A deck is a text file in which
/// each line is a card (UPP, up to 120 characters); six backquotes form the
/// end-of-deck card.
/// </summary>
public sealed partial class SupervisorIoController
{
    private const uint Vu1NotReady = 1U << 23;
    private const uint Vu1Feed = 1U << 22;
    private const uint Vu1MayStart = 1U << 21;
    private const uint Vu2NotReady = 1U << 19;
    private const uint Vu2Feed = 1U << 18;
    private const uint Vu2MayStart = 1U << 17;
    private const uint Vu1End = 1U << 21; // PRP bit 22
    private const uint Vu2End = 1U << 20; // PRP bit 21
    private const ulong Vu1Sync = 1UL << 43; // GRP bit 44
    private const ulong Vu2Sync = 1UL << 42; // GRP bit 43
    private const string EndOfDeck = "``````";

    private readonly VuReader[] _vuReaders = [new(), new()];
    private uint _ready2 = Vu1NotReady | Vu2NotReady;
    private ulong _cardColumnTicks = 25_000; // 2.5 ms at the 10 MHz model clock.

    /// <summary>Delay between two-column card interrupts (functional ticks).</summary>
    public ulong CardColumnTicks
    {
        get => _cardColumnTicks;
        set { if (value == 0) throw new ArgumentOutOfRangeException(nameof(value)); _cardColumnTicks = value; }
    }

    /// <summary>Attach a UTF-8 deck to reader 0 or 1; each line is a card.</summary>
    public void AttachCardDeck(int reader, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ValidateDrum(reader);
        var state = _vuReaders[reader];
        if (state.Pending is IoEventToken token) CancelIo(token);
        state.Pending = null;
        state.Cards = BuildDeck(text);
        state.Position = 0;
        state.Image = [];
        state.Column = 0;
        state.Register = 0;
        state.State = VuState.Idle;
        state.Next = VuState.Idle;
        state.Held = false;
        // An attached reader is ready and has a deck in the hopper (reference vu_attach).
        _ready2 &= ~(Vu1NotReady >> (reader * 4));
        _ready2 |= Vu1Feed >> (reader * 4);
        CardDeckAttached?.Invoke(reader, state.Cards.Count);
    }

    private static List<ushort[]> BuildDeck(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        if (lines.Count != 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        bool end = false;
        var cards = new List<ushort[]>(lines.Count + 1);
        foreach (string line in lines)
        {
            if (line.Trim() == EndOfDeck) { cards.Add(EndCard()); end = true; break; }
            cards.Add(BuildCard(line));
        }
        if (!end) cards.Add(EndCard());
        return cards;
    }

    private static ushort[] EndCard()
    {
        var image = new ushort[PunchCardImage.Columns];
        image[0] = image[40] = 0xFFF;
        return image;
    }

    /// <summary>UPP line encoding: 120 characters are transposed into 80 columns × 12 rows.</summary>
    private static ushort[] BuildCard(string line)
    {
        var text = line.Length > 120 ? line[..120] : line;
        text = NativeCardDeckText.NormalizeLine(text);
        // reference unicode_to_gost maps ASCII ' to GOST 033 (right single quote).
        text = text.Replace('\'', '\u2019');
        var card = PunchCardCodec.Encode(text, PunchCardEncoding.Upp);
        var image = new ushort[PunchCardImage.Columns];
        for (int row = 0; row < PunchCardImage.Rows; row++)
            for (int column = 0; column < PunchCardImage.Columns; column++)
                if (card.IsPunched(row, column)) image[column] |= (ushort)(1 << row);
        return image;
    }

    private void ControlCardReader(int reader, uint command)
    {
        var state = _vuReaders[reader];
        uint notReady = Vu1NotReady >> (reader * 4);
        if ((_ready2 & notReady) != 0) return;
        if ((command & 010) != 0)
        {
            state.Register = 0;
            command &= ~010u;
        }
        CardControl?.Invoke(reader, command);
        switch (command)
        {
            case 2: // stop; a card already at the start stays in the hopper
                if (state.State == VuState.Column) state.Held = true;
                if (state.Pending is IoEventToken token) CancelIo(token);
                state.Pending = null;
                state.State = VuState.Idle;
                _ready2 |= Vu1MayStart >> (reader * 4);
                NotifyInterrupts();
                break;
            case 4: // read one card
            case 1: // read the whole deck
                state.State = VuState.Starting;
                state.Next = command == 1 ? VuState.Starting : VuState.Idle;
                _ready2 &= ~(Vu1MayStart >> (reader * 4));
                ScheduleCard(reader, _cardColumnTicks);
                break;
            case 0:
                break;
        }
    }

    private void ScheduleCard(int reader, ulong ticks)
    {
        var state = _vuReaders[reader];
        state.Pending = ScheduleIo(IoEventKind.Card, ticks, () => CardEvent(reader));
    }

    private void CardEvent(int reader)
    {
        var state = _vuReaders[reader];
        state.Pending = null;
        ulong sync = reader == 0 ? Vu1Sync : Vu2Sync;
        uint end = reader == 0 ? Vu1End : Vu2End;
        uint feed = Vu1Feed >> (reader * 4);
        switch (state.State)
        {
            case VuState.Starting:
                if (!state.Held)
                {
                    if (state.Position >= state.Cards.Count)
                    {
                        DetachCardDeck(reader);
                        return;
                    }
                    state.Image = state.Cards[state.Position++];
                }
                state.Held = false;
                state.Register = 0;
                state.Column = 0;
                state.State = VuState.Column;
                CardColumn?.Invoke(reader, -1, 0);
                _interrupts |= sync;
                NotifyInterrupts();
                ScheduleCard(reader, _cardColumnTicks);
                break;
            case VuState.Column:
                int position = state.Column * 2;
                state.Register = (uint)((state.Image[position] << 12) | state.Image[position + 1]);
                state.Column++;
                if (state.Column >= PunchCardImage.Columns / 2) state.State = VuState.Tail;
                CardColumn?.Invoke(reader, state.Column, state.Register);
                _interrupts |= sync;
                NotifyInterrupts();
                ScheduleCard(reader, _cardColumnTicks);
                break;
            case VuState.Tail:
                _peripheral |= end;
                state.State = VuState.Tail2;
                NotifyInterrupts();
                ScheduleCard(reader, Math.Max(1, _cardColumnTicks / 20));
                break;
            case VuState.Tail2:
                _peripheral &= ~end;
                _ready2 |= feed;
                state.State = state.Next;
                NotifyInterrupts();
                if (state.Next == VuState.Starting) ScheduleCard(reader, _cardColumnTicks * 10);
                break;
        }
    }

    private void DetachCardDeck(int reader)
    {
        var state = _vuReaders[reader];
        if (state.Pending is IoEventToken token) CancelIo(token);
        state.Pending = null;
        state.State = VuState.Idle;
        state.Cards = [];
        _ready2 |= Vu1NotReady >> (reader * 4);
        _ready2 &= ~(Vu1Feed >> (reader * 4));
        NotifyInterrupts();
    }

    private enum VuState { Idle, Starting, Column, Tail, Tail2 }

    private sealed class VuReader
    {
        public List<ushort[]> Cards = [];
        public int Position;
        public ushort[] Image = [];
        public int Column;
        public uint Register;
        public VuState State;
        public VuState Next;
        public bool Held;
        public IoEventToken? Pending;
    }
}
