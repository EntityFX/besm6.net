using Besm6.Runtime.Timing.Calendar;

namespace Besm6.Runtime.Timing.Devices;

/// <summary>
/// Caller-selected logical device delays, in nanoseconds. They are independent
/// of instruction ticks and do not assert historical peripheral measurements.
/// A zero DMA issue interval explicitly selects a burst FIFO request policy.
/// </summary>
public sealed class SupervisorIoHardwareTiming
{
    public HardwareDuration ExchangeReady { get; }
    public HardwareDuration ConsoleReply { get; }
    public HardwareDuration PaperFeed { get; }
    public HardwareDuration PrinterCharacter { get; }
    public HardwareDuration PrinterZero { get; }
    public HardwareDuration PrinterSlowStart { get; }
    public HardwareDuration PrinterFastStart { get; }
    public HardwareDuration ConsoleTyping { get; }
    public HardwareDuration CardColumn { get; }
    public HardwareDuration TimerPeriod { get; }
    public HardwareDuration SerialPeriod { get; }
    public HardwareDuration DmaIssueInterval { get; }
    public HardwareDuration CardPunch { get; }
    public HardwareDuration PaperPunch { get; }
    public HardwareDuration Plotter { get; }
    public HardwareDuration MagneticTape { get; }

    public SupervisorIoHardwareTiming(HardwareDuration exchangeReady, HardwareDuration consoleReply,
        HardwareDuration paperFeed, HardwareDuration printerCharacter, HardwareDuration printerZero,
        HardwareDuration timerPeriod, HardwareDuration serialPeriod, HardwareDuration dmaIssueInterval,
        HardwareDuration? printerSlowStart = null, HardwareDuration? printerFastStart = null,
        HardwareDuration? consoleTyping = null, HardwareDuration? cardColumn = null,
        HardwareDuration? cardPunch = null, HardwareDuration? paperPunch = null,
        HardwareDuration? plotter = null, HardwareDuration? magneticTape = null)
    {
        var slowStart = printerSlowStart ?? printerCharacter;
        var fastStart = printerFastStart ?? printerCharacter;
        var typing = consoleTyping ?? consoleReply;
        var column = cardColumn ?? paperFeed;
        var punchCard = cardPunch ?? exchangeReady;
        var punchTape = paperPunch ?? exchangeReady;
        var pen = plotter ?? exchangeReady;
        var mg = magneticTape ?? paperFeed;
        foreach (var duration in new[] { exchangeReady, consoleReply, paperFeed, printerCharacter,
            printerZero, slowStart, fastStart, typing, column, timerPeriod, serialPeriod,
            punchCard, punchTape, pen, mg })
            if (duration.Nanoseconds == 0) throw new ArgumentException("Device periods must be positive.");
        ExchangeReady = exchangeReady; ConsoleReply = consoleReply; PaperFeed = paperFeed;
        PrinterCharacter = printerCharacter; PrinterZero = printerZero;
        PrinterSlowStart = slowStart; PrinterFastStart = fastStart; ConsoleTyping = typing;
        CardColumn = column; TimerPeriod = timerPeriod; SerialPeriod = serialPeriod;
        DmaIssueInterval = dmaIssueInterval; CardPunch = punchCard;
        PaperPunch = punchTape; Plotter = pen; MagneticTape = mg;
    }
}
