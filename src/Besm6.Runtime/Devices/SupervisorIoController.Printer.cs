using System.Text;

namespace Besm6.Runtime;

public sealed partial class SupervisorIoController
{
    private readonly Printer[] _printers = [new(), new()];
    private ulong? _esPrinterTicks;

    /// <summary>
    /// Functional delay from an АЦПУ ЕС operation to its state byte and ДРП
    /// completion (reference <c>ES_DELAY</c>). Like the АЦПУ-128 periods this is a
    /// scheduling delay, not hardware time.
    /// </summary>
    public ulong EsPrinterTicks
    {
        get => _esPrinterTicks ?? CompletionDelayTicks;
        set { if (value == 0) throw new ArgumentOutOfRangeException(nameof(value)); _esPrinterTicks = value; }
    }

    private ulong _printerSlowStartTicks; // 0 disables the reference motor ramp-up unless the host sets it.
    private ulong _printerFastStartTicks;

    /// <summary>АЦПУ-128 motor ramp-up before the first sync pulse after reset or motor-off.</summary>
    public ulong PrinterSlowStartTicks
    {
        get => _printerSlowStartTicks;
        set { _printerSlowStartTicks = value; }
    }

    /// <summary>АЦПУ-128 ramp-up after ribbon-off (reference FAST_START).</summary>
    public ulong PrinterFastStartTicks
    {
        get => _printerFastStartTicks;
        set { _printerFastStartTicks = value; }
    }

    // GRP bits: ГРП 18 (АЦПУ ЕС ready) and ГРП 11 (АЦПУ ЕС done by ДРП).
    public const ulong EsPrinterInterrupt = 1UL << 17;
    public const ulong EsPrinterSlowInterrupt = 1UL << 10;

    private const uint EsKusByte = 0xFF;       // 0377
    private const uint EsKusAck = 0x200;       // 01000
    private const uint EsKusCommand = 0x400;   // 02000
    private const uint EsKusData = 0x800;      // 04000
    private const uint EsKusReset = 0x1000;    // 010000
    private const uint EsStatusNotReady = 0x200;  // 01000
    private const uint EsStatusValid = 0x400;     // 02000
    private const uint EsStatusDataRequest = 0x800; // 04000
    private const int EsStatusDone = 0x0C;     // 014
    private const int EsLine = 128;
    private const int EsLineMax = 160;

    private uint _esDrp;  // ДРП: printer 0 bit 3, printer 1 bit 2.
    private uint _esDrm;  // ДРМ mask written through 033 026.
    private bool _esDrmUsed;

    public void ConfigurePrinter(int printer, bool connected = true, bool es = false)
    {
        ValidateDrum(printer);
        var state = _printers[printer];
        if (state.Pending is IoEventToken token) CancelIo(token);
        state.Pending = null;
        state.Connected = connected;
        state.Es = es;
        state.Running = false;
        state.Character = state.Feed = state.Length = state.Overprints = 0;
        state.Rampup = PrinterSlowStartTicks;
        state.RampupSlow = true;
        Array.Clear(state.Strikes);
        ResetEsPrinterState(printer);
        _esDrp &= ~EsDrpMask(printer);
        if (connected) _ready &= ~(1U << (19 - printer));
        else _ready |= 1U << (19 - printer);
    }

    private void ControlPrinter(int printer, uint command)
    {
        var state = _printers[printer];
        if (!state.Connected) return;
        // АЦПУ ЕС has no АЦПУ-128 motor or sync pulses; 033 014/015 only flush.
        if (state.Es) return;
        switch (command)
        {
            case 1:
                var line = new byte[state.Overprints][];
                for (int overprint = 0; overprint < line.Length; overprint++)
                {
                    line[overprint] = new byte[state.Length];
                    for (int position = 0; position < state.Length; position++)
                        line[overprint][position] = (byte)(state.Strikes[position, overprint] - 1);
                }
                PrinterOutput?.Invoke(printer, line);
                Array.Clear(state.Strikes);
                state.Length = state.Overprints = 0;
                _ready &= ~(1U << (23 - printer));
                state.Feed = 1;
                break;
            case 4:
                state.Running = true;
                _ready &= ~(1U << (23 - printer));
                state.Feed = 1;
                // reference printer_control case 4: the motor ramps up before the
                // first sync pulse (100 ms cold, 1 ms after ribbon-off).
                if (state.Pending is null)
                {
                    IoEventKind kind = state.Rampup == 0 ? IoEventKind.PrinterCharacter :
                        state.RampupSlow ? IoEventKind.PrinterSlowStart : IoEventKind.PrinterFastStart;
                    state.Pending = ScheduleIo(kind,
                        state.Rampup != 0 ? state.Rampup : PrinterPulseTicks, () => PulsePrinter(printer));
                }
                state.Rampup = 0;
                break;
            case 2:
                state.Rampup = PrinterFastStartTicks;
                state.RampupSlow = false;
                state.Running = false;
                if (state.Pending is IoEventToken token) CancelIo(token);
                state.Pending = null;
                break;
            case 8: case 10:
                state.Rampup = PrinterSlowStartTicks;
                state.RampupSlow = true;
                state.Running = false;
                if (state.Pending is IoEventToken tokenB) CancelIo(tokenB);
                state.Pending = null;
                break;
            default: throw Unsupported("printer control", command);
        }
    }

    private void PulsePrinter(int printer)
    {
        var state = _printers[printer];
        state.Pending = null;
        bool characterPulse = state.Character < 96;
        if (characterPulse)
        {
            state.Character++;
            _interrupts |= 1UL << (47 - printer);
            if (state.Feed != 0 && --state.Feed == 0) _ready |= 1U << (23 - printer);
        }
        else { state.Character = 0; _interrupts |= 1UL << (38 - printer); }
        if (state.Connected && state.Running)
            state.Pending = ScheduleIo(characterPulse ? IoEventKind.PrinterCharacter : IoEventKind.PrinterZero, characterPulse ? PrinterPulseTicks : PrinterZeroTicks, () => PulsePrinter(printer));
        NotifyInterrupts();
    }

    private void StrikePrinter(int printer, int position, uint mask)
    {
        var state = _printers[printer];
        if (!state.Connected) return;
        while (mask != 0)
        {
            if ((mask & 1) != 0)
            {
                int overprint = 0;
                while (overprint < 10 && state.Strikes[position, overprint] != 0) overprint++;
                if (overprint < 10)
                {
                    state.Strikes[position, overprint] = (byte)state.Character;
                    state.Length = Math.Max(state.Length, position + 1);
                    state.Overprints = Math.Max(state.Overprints, overprint + 1);
                }
            }
            mask >>= 1;
            position += 8;
        }
    }

    /// <summary>033 070/071: one КУС to an АЦПУ ЕС-7032/7033 (reference es_prn_write).</summary>
    private void ControlEsPrinter(int printer, uint kus)
    {
        var state = _printers[printer];
        if (!state.Es || !state.Connected) return;
        int value = (int)(kus & EsKusByte);

        if ((kus & EsKusReset) != 0)
        {
            ResetEsPrinterState(printer);
            _esDrp &= ~EsDrpMask(printer);
            CancelPrinterPending(printer);
            return;
        }
        if ((kus & EsKusData) != 0)
        {
            if (!state.EsWriting) return;
            if (state.EsLength < EsLineMax) state.EsLine[state.EsLength++] = (byte)value;
            // Dispak ends a line with its 128th character; the DD sends a command.
            if (!_esDrmUsed && state.EsLength == EsLine)
            {
                PrintEsLine(printer);
                EsPrinterDone(printer);
            }
            return;
        }
        if ((kus & EsKusCommand) == 0)
        {
            // Acknowledgement (10 р.): the state byte was taken. ГРП 18 is
            // shared by both АЦПУ ЕС, so re-raise it if the other one waits.
            if ((kus & EsKusAck) != 0)
            {
                state.EsStatus = 0;
                state.EsPending = false;
                _esDrp &= ~EsDrpMask(printer);
                if (_printers[printer ^ 1].EsStatus != 0 && !_esDrmUsed)
                    RaiseInterrupts(EsPrinterInterrupt);
            }
            return;
        }

        state.EsPending = true;
        _esDrp &= ~EsDrpMask(printer);
        if (state.EsWriting)
        {
            // A new command aborts the data transfer and prints the short line
            // (this is how the DD ends a line shorter than 128 characters).
            PrintEsLine(printer);
            if (value == 0) { EsPrinterDone(printer); return; }
        }
        if (value == 0) return; // "check I/O": state byte only.
        switch (value & 7)
        {
            case 1: // write, with a skip after printing
                state.EsWriting = true;
                state.EsSkip = value >> 3;
                state.EsLength = 0;
                state.EsStatus = 0;
                break;
            case 3: // skip or form feed only
                if ((value >> 3) != 0 && (value & 0xC0) != 0x40 && value != 0x83)
                    FeedEsPrinter(printer, value >> 3);
                EsPrinterDone(printer);
                break;
            default:
                EsPrinterDone(printer);
                break;
        }
    }

    /// <summary>04070/04071: АЦПУ ЕС state byte (reference es_prn_read).</summary>
    private uint ReadEsPrinter(int printer)
    {
        var state = _printers[printer];
        if (!state.Es || !state.Connected) return EsStatusNotReady;
        if (state.EsPending) return EsStatusValid | (uint)state.EsStatus;
        return state.EsWriting ? EsStatusDataRequest : 0;
    }

    /// <summary>04027: ДРП of both АЦПУ ЕС (reference es_prn_drp).</summary>
    private uint ReadEsDrp() => _esDrp;

    /// <summary>033 026: write the ДРП mask (reference es_prn_mask).</summary>
    private void SetEsDrmMask(uint mask)
    {
        _esDrm = mask & (EsDrpMask(0) | EsDrpMask(1));
        if (_esDrm != 0) _esDrmUsed = true;
        if ((_esDrp & _esDrm) != 0) RaiseInterrupts(EsPrinterSlowInterrupt);
    }

    private void EsPrinterEvent(int printer)
    {
        var state = _printers[printer];
        state.Pending = null;
        state.EsStatus = EsStatusDone;
        state.EsPending = true;
        if (!_esDrmUsed) RaiseInterrupts(EsPrinterInterrupt);
        _esDrp |= EsDrpMask(printer);
        if ((_esDrp & _esDrm) != 0) RaiseInterrupts(EsPrinterSlowInterrupt);
    }

    private void EsPrinterDone(int printer)
    {
        var state = _printers[printer];
        state.EsStatus = 0;
        CancelPrinterPending(printer);
        if (!state.Connected || !state.Es) return;
        state.Pending = ScheduleIo(IoEventKind.PrinterZero, EsPrinterTicks, () => EsPrinterEvent(printer));
    }

    /// <summary>Print the accepted ES line (reference es_prn_print).</summary>
    private void PrintEsLine(int printer)
    {
        var state = _printers[printer];
        while (state.EsLength > 0 && state.EsLine[state.EsLength - 1] == 0x40) state.EsLength--;
        var text = new StringBuilder();
        if (state.EsOverprint) text.Append('\r');
        for (int position = 0; position < state.EsLength; position++)
        {
            int unicode = DkoiToUnicode(state.EsLine[position]);
            text.Append(unicode == 0 ? ' ' : (char)unicode);
        }
        state.EsOverprint = true;
        if (state.EsSkip != 0) AppendEsFeed(state, text, state.EsSkip);
        state.EsWriting = false;
        state.EsLength = 0;
        if (text.Length != 0) EsPrinterOutput?.Invoke(printer, text.ToString());
    }

    /// <summary>Rows/paper motion (reference es_prn_feed).</summary>
    private void FeedEsPrinter(int printer, int skip)
    {
        var text = new StringBuilder();
        AppendEsFeed(_printers[printer], text, skip);
        if (text.Length != 0) EsPrinterOutput?.Invoke(printer, text.ToString());
    }

    private static void AppendEsFeed(Printer state, StringBuilder text, int skip)
    {
        if ((skip & 0x10) != 0) // прогон до отверстия перфоленты
            text.Append((skip & 0x0F) == 1 ? '\f' : '\n');
        else
            for (int count = skip & 3; count > 0; count--) text.Append('\n');
        state.EsOverprint = false;
    }

    private void ResetEsPrinterState(int printer)
    {
        var state = _printers[printer];
        state.EsWriting = false;
        state.EsSkip = state.EsLength = 0;
        state.EsOverprint = false;
        state.EsStatus = 0;
        state.EsPending = false;
        Array.Clear(state.EsLine);
    }

    private void CancelPrinterPending(int printer)
    {
        var state = _printers[printer];
        if (state.Pending is IoEventToken token) CancelIo(token);
        state.Pending = null;
    }

    private static uint EsDrpMask(int printer) => 8U >> printer; // 010 >> num

    // reference dkoi_to_unicode (reference model): ДКОИ, the АЦПУ ЕС character set.
    private static int DkoiToUnicode(int ch)
    {
        if (ch >= 0xB8) return DkoiLetters[ch - 0xB8];
        return ch switch
        {
            0x40 => ' ',
            0x4A => '[',
            0x4B => '.',
            0x4C => '<',
            0x4D => '(',
            0x4E => '+',
            0x4F => '!',
            0x50 => '&',
            0x5A => ']',
            0x5B => 0x00A4,
            0x5C => '*',
            0x5D => ')',
            0x5E => ';',
            0x5F => 0x00AC,
            0x60 => '-',
            0x61 => '/',
            0x6A => '|',
            0x6B => ',',
            0x6C => '%',
            0x6D => '_',
            0x6E => '>',
            0x6F => '?',
            0x7A => ':',
            0x7B => '#',
            0x7C => '@',
            0x7D => '\'',
            0x7E => '=',
            0x7F => '"',
            _ => 0,
        };
    }

    private static readonly ushort[] DkoiLetters =
    [
        /* B8 */ 0x042E, 0, 0x0411, 0x0426, 0x0414, 0, 0x0424, 0x0413,
        /* C0 */ 0, 0x0410, 0x0412, 0x0421, 'D', 0x0415, 'F', 'G',
        /* C8 */ 0x041D, 'I', 0, 0x0418, 0x0419, 0, 0x041B, 0,
        /* D0 */ 0, 'J', 0x041A, 'L', 0x041C, 'N', 0x041E, 0x0420,
        /* D8 */ 'Q', 'R', 0, 0, 0x041F, 0x042F, 0, 0,
        /* E0 */ 0, 0, 'S', 0x0422, 'U', 'V', 'W', 0x0425,
        /* E8 */ 'Y', 'Z', 0, 0x0423, 0x0416, 0, 0x042C, 0x042B,
        /* F0 */ '0', '1', '2', '3', '4', '5', '6', '7',
        /* F8 */ '8', '9', 0x0417, 0x0428, 0x042D, 0x0429, 0x0427, 0,
    ];

    private sealed class Printer
    {
        public bool Connected;
        public bool Es;
        public bool Running;
        public int Character;
        public int Feed;
        public ulong Rampup;
        public bool RampupSlow;
        public int Length;
        public int Overprints;
        public byte[,] Strikes { get; } = new byte[128, 10];
        public IoEventToken? Pending;
        // АЦПУ ЕС state.
        public bool EsWriting;
        public int EsSkip;
        public int EsLength;
        public bool EsOverprint;
        public int EsStatus;
        public bool EsPending;
        public byte[] EsLine { get; } = new byte[EsLineMax];
    }
}
