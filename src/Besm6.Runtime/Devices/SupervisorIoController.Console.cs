using System.Buffers.Binary;
using System.Numerics;

namespace Besm6.Runtime;

public sealed partial class SupervisorIoController
{
    private readonly byte[] _consoleInput = new byte[2];
    private readonly bool[] _consoleConnected = new bool[2];
    private readonly IoEventToken?[] _consolePending = new IoEventToken?[2];
    private readonly Queue<byte>[] _consoleInputQueue = [new(), new()];
    private readonly IoEventToken?[] _consoleTyping = new IoEventToken?[2];
    private readonly ulong[] _consoleTypeTicks = [100_000, 100_000];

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
            _consoleInputQueue[channel].Enqueue(ToConsoleByte(character));
        }
        _consoleTypeTicks[channel] = charTicks;
        ScheduleConsoleTyping(channel);
    }

    /// <summary>
    /// tty25 is not configured as a plain Consul-254 in the reference
    /// (boot-run.ini only sets unicode,authbs), so SIMH takes the VIDI/default
    /// <c>vt_fix</c> branch: KOI-7 input with EVEN parity. The guest's output
    /// is KOI-7 as well (the banner decodes with the KOI-7 table).
    /// </summary>
    private static byte ToConsoleByte(char character) => (byte)character;

    private void ScheduleConsoleTyping(int channel)
    {
        if (_consoleTyping[channel] is not null || _consoleInputQueue[channel].Count == 0) return;
        _consoleTyping[channel] = ScheduleIo(IoEventKind.Console, _consoleTypeTicks[channel], () =>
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


    public void ReceiveConsole(int channel, byte sevenBitCode)
    {
        if (channel is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(channel));
        if (sevenBitCode > 127) throw new ArgumentOutOfRangeException(nameof(sevenBitCode));
        if (!_consoleConnected[channel]) throw new InvalidOperationException("Parallel console is disconnected.");
        _consoleInput[channel] = (byte)(sevenBitCode | ((BitOperations.PopCount((uint)sevenBitCode) & 1) << 7));
        _peripheral |= 1U << (11 - channel);
        ConsoleInputInjected?.Invoke(channel, sevenBitCode);
        NotifyInterrupts();
    }

    private void PrintConsole(int channel, byte value)
    {
        if (!_consoleConnected[channel]) return; // No connected device can assert a completion signal.
        if (_consolePending[channel] is not null) throw new InvalidOperationException("Parallel console output is already pending.");
        ConsoleOutput?.Invoke(channel, (byte)(value & 127));
        ulong start = _scheduler.Now;
        _consolePending[channel] = ScheduleIo(IoEventKind.Console, CompletionDelayTicks, () =>
        {
            _consolePending[channel] = null;
            _peripheral |= 1U << (9 - channel);
            _latency.Record(channel == 0 ? "console1" : "console2", _scheduler.Now - start);
            NotifyInterrupts();
        });
    }

    /// <summary>Selected configuration attachment. An attached typewriter initially asserts CAN_PRINT (SIMH tty_reset).</summary>
    public void ConfigureConsole(int channel, bool connected = true)
    {
        ValidateDrum(channel);
        if (_consolePending[channel] is IoEventToken token) CancelIo(token);
        _consolePending[channel] = null;
        _consoleConnected[channel] = connected;
        _consoleInput[channel] = 0;
        _peripheral &= ~((1U << (9 - channel)) | (1U << (11 - channel)));
        if (connected) _peripheral |= 1U << (9 - channel);
        NotifyInterrupts();
    }

}
