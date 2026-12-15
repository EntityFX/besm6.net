using Besm6.Runtime.Devices;
using System.Numerics;

namespace Besm6.Runtime;

public sealed partial class SupervisorIoController
{
    private readonly byte[] _consoleInput = new byte[2];
    private readonly bool[] _consoleConnected = new bool[2];
    private readonly ConsoleTerminalMode[] _consoleTerminal = [ConsoleTerminalMode.Vidi, ConsoleTerminalMode.Vidi];
    private readonly bool[] _consoleAuthenticBackspace = [true, true];
    private readonly IoEventToken?[] _consolePending = new IoEventToken?[2];
    private readonly Queue<byte>[] _consoleInputQueue = [new(), new()];
    private readonly IoEventToken?[] _consoleTyping = new IoEventToken?[2];
    private readonly ulong[] _consoleTypeTicks = [100_000, 100_000];

    /// <summary>
    /// True when every queued operator character has been consumed and the
    /// guest has acknowledged the last PRP input bit. Sending the next order
    /// only then keeps the card task from seeing a stale console byte.
    /// </summary>
    public bool IsConsoleInputIdle
    {
        get
        {
            for (int channel = 0; channel < 2; channel++)
            {
                if (_consoleInputQueue[channel].Count != 0 || _consoleTyping[channel] is not null)
                    return false;
                if ((_peripheral & (1U << (11 - channel))) != 0) return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Host operator typing: one character at a time, only after the previous
    /// PRP input bit has been cleared by the guest (the Consul holds one byte).
    /// </summary>
    public void TypeConsoleText(int channel, string text, ulong charTicks = 100_000)
    {
        if (channel is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(channel));
        ArgumentNullException.ThrowIfNull(text);
        if (charTicks == 0) throw new ArgumentOutOfRangeException(nameof(charTicks));
        foreach (char character in text)
        {
            int code = ToConsoleByte(character);
            if (code >= 0) _consoleInputQueue[channel].Enqueue((byte)code);
        }
        _consoleTypeTicks[channel] = charTicks;
        ScheduleConsoleTyping(channel);
    }

    /// <summary>
    /// tty25 runs the UTF-8 path: getsym -> vt_kbd_input_unicode ->
    /// unicode_to_koi7. The terminal state (Videoton or plain Consul) is applied
    /// later by <see cref="ReceiveConsole"/>: vt_fix plus even parity on a VIDI
    /// line, koi7_to_consul plus odd parity on a plain Consul. Enter stays CR/LF
    /// here so the mode owns its translation (ETX vs Consul LF); Cyrillic В is
    /// KOI-7 0x77.
    /// </summary>
    private static int ToConsoleByte(char character)
    {
        int value = character;
        if (value <= 0x5F) return value;
        if (value >= 'a' && value <= 'z') return value + 'Z' - 'z';
        return UnicodeToKoi7(value);
    }

    internal static int UnicodeToKoi7(int value) => value switch
    {
        0x007F => 0x7F,
        0x0410 or 0x0430 => 0x61,
        0x0411 or 0x0431 => 0x62,
        0x0412 or 0x0432 => 0x77,
        0x0413 or 0x0433 => 0x67,
        0x0414 or 0x0434 => 0x64,
        0x0415 or 0x0435 => 0x65,
        0x0416 or 0x0436 => 0x76,
        0x0417 or 0x0437 => 0x7A,
        0x0418 or 0x0438 => 0x69,
        0x0419 or 0x0439 => 0x6A,
        0x041A or 0x043A => 0x6B,
        0x041B or 0x043B => 0x6C,
        0x041C or 0x043C => 0x6D,
        0x041D or 0x043D => 0x6E,
        0x041E or 0x043E => 0x6F,
        0x041F or 0x043F => 0x70,
        0x0420 or 0x0440 => 0x72,
        0x0421 or 0x0441 => 0x73,
        0x0422 or 0x0442 => 0x74,
        0x0423 or 0x0443 => 0x75,
        0x0424 or 0x0444 => 0x66,
        0x0425 or 0x0445 => 0x68,
        0x0426 or 0x0446 => 0x63,
        0x0427 or 0x0447 => 0x7E,
        0x0428 or 0x0448 => 0x7B,
        0x0429 or 0x0449 => 0x7D,
        0x042B or 0x044B => 0x79,
        0x042C or 0x044C => 0x78,
        0x042D or 0x044D => 0x7C,
        0x042E or 0x044E => 0x60,
        0x042F or 0x044F => 0x71,
        _ => -1
    };

    private void ScheduleConsoleTyping(int channel)
    {
        if (_consoleTyping[channel] is not null || _consoleInputQueue[channel].Count == 0) return;
        _consoleTyping[channel] = ScheduleIo(IoEventKind.ConsoleTyping, _consoleTypeTicks[channel], () =>
        {
            _consoleTyping[channel] = null;
            if (_consoleInputQueue[channel].Count == 0) return;
            uint pending = 1U << (11 - channel);
            if ((_peripheral & pending) != 0)
            {
                // The guest has not read the previous character yet.
                ScheduleConsoleTyping(channel);
                return;
            }
            ReceiveConsole(channel, _consoleInputQueue[channel].Dequeue());
            if (_consoleInputQueue[channel].Count != 0) ScheduleConsoleTyping(channel);
        });
    }


    /// <summary>
    /// One operator keystroke in KOI-7. A Videoton line (the default selected by
    /// <c>attach ttyN console</c>) applies vt_fix and even parity; a plain Consul
    /// applies koi7_to_consul and odd parity, dropping keys it has no key for,
    /// exactly as reference consul_receive() does.
    /// </summary>
    public void ReceiveConsole(int channel, byte sevenBitCode)
    {
        if (channel is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(channel));
        if (sevenBitCode > 127) throw new ArgumentOutOfRangeException(nameof(sevenBitCode));
        if (!_consoleConnected[channel]) throw new InvalidOperationException("Parallel console is disconnected.");
        int code;
        bool consul = _consoleTerminal[channel] == ConsoleTerminalMode.Consul;
        if (consul)
        {
            code = ConsulEncoding.Koi7ToConsul(sevenBitCode);
            if (code < 0) return; // No Consul key: the keystroke is discarded.
        }
        else
        {
            code = VtFix(sevenBitCode);
        }
        bool odd = (BitOperations.PopCount((uint)code) & 1) != 0;
        // A plain Consul keeps odd parity over all eight bits; a VIDI line
        // (Videoton-340) adds the parity bit to make the total even.
        _consoleInput[channel] = (byte)(consul
            ? (odd ? code : code | 0x80)
            : (odd ? code | 0x80 : code));
        _peripheral |= 1U << (11 - channel);
        ConsoleInputInjected?.Invoke(channel, sevenBitCode);
        NotifyInterrupts();
    }

    /// <summary>vt_fix: CR/LF are Enter (ETX), DEL is Backspace, except on RAW lines.</summary>
    private static int VtFix(int code) => code switch
    {
        '\r' or '\n' => 0x03,
        0x7F => 0x08,
        _ => code,
    };

    private void PrintConsole(int channel, byte value)
    {
        if (!_consoleConnected[channel]) return; // No connected device can assert a completion signal.
        if (_consolePending[channel] is not null) throw new InvalidOperationException("Parallel console output is already pending.");
        if (_consoleTerminal[channel] == ConsoleTerminalMode.Consul)
        {
            foreach (byte code in ConsulEncoding.Putc(value)) ConsoleOutput?.Invoke(channel, code);
        }
        else
        {
            ConsoleOutput?.Invoke(channel, (byte)(value & 127));
        }
        ulong start = _scheduler.Now;
        _consolePending[channel] = ScheduleIo(IoEventKind.Console, CompletionDelayTicks, () =>
        {
            _consolePending[channel] = null;
            _peripheral |= 1U << (9 - channel);
            _latency.Record(channel == 0 ? "console1" : "console2", _scheduler.Now - start);
            NotifyInterrupts();
        });
    }

    /// <summary>
    /// Select the terminal behind a parallel line. <see cref="ConsoleTerminalMode.Vidi"/>
    /// (Videoton-340) is what <c>attach ttyN console</c> picks for a fresh unit and
    /// is therefore the reference <c>card-run.ini</c> behaviour. The setting survives
    /// <see cref="ConfigureConsole"/>; it is not implied by a device name.
    /// </summary>
    public void ConfigureConsoleTerminal(int channel, ConsoleTerminalMode mode,
        bool authenticBackspace = true)
    {
        if (channel is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(channel));
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        _consoleTerminal[channel] = mode;
        _consoleAuthenticBackspace[channel] = authenticBackspace;
    }

    /// <summary>
    /// The C# console event carries KOI-7 bytes, so a VIDI Backspace is already
    /// the authentic bare BS (0x08). A destructive erase is a host rendering
    /// choice; the configured reference <c>authbs</c> flag is retained for consumers.
    /// </summary>
    public bool ConsoleAuthenticBackspace(int channel)
    {
        if (channel is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(channel));
        return _consoleAuthenticBackspace[channel];
    }

    public ConsoleTerminalMode ConsoleTerminal(int channel)
    {
        if (channel is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(channel));
        return _consoleTerminal[channel];
    }

    /// <summary>Selected configuration attachment. An attached typewriter initially asserts CAN_PRINT (reference tty_reset).</summary>
    public void ConfigureConsole(int channel, bool connected = true)
    {
        ValidateDrum(channel);
        if (_consolePending[channel] is IoEventToken token) CancelIo(token);
        _consolePending[channel] = null;
        _consoleConnected[channel] = connected;
        _consoleInput[channel] = 0;
        // reference tty_reset sets CONS_READY[0]=0o200 and CONS_READY[1]=0o40 on
        // every reset, independent of which console unit is attached.
        uint consoleReady = 1U << (7 - channel * 2);
        if (connected) _ready2 |= (1U << 7) | (1U << 5);
        else _ready2 &= ~consoleReady;
        _peripheral &= ~((1U << (9 - channel)) | (1U << (11 - channel)));
        // reference tty_reset asserts CONS_CAN_PRINT on both Consul channels
        // (0o1000 | 0o400), not only the channel being configured.
        if (connected) _peripheral |= (1U << 9) | (1U << 8);
        NotifyInterrupts();
    }

}
