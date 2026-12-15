using Besm6.Architecture.Numerics;

namespace Besm6.Runtime;

/// <summary>
/// DKS/E-60 shared-memory model and ring/terminal-area protocol (reference
/// reference model), reached by instruction 032/0132 when EXT32 is off. Native OS
/// Dubna selects EXT32 (032 acts as 033), so this block is disabled by default.
/// One E-60 (index 2) is backed on DKS channel 2; lines 1..41 are connected and
/// fed through host calls. Terminal output and system messages are exposed as
/// byte events; no socket transport is opened by this class.
/// </summary>
public sealed partial class SupervisorIoController
{
    private const uint DksStatus = 0x400U << 2;
    private const int DksChannel = 2;
    private const uint DksPrp = 1U << 5; // PRP_DKS_CHAN(2) = 0200 octal >> 2
    private const int DksDoorbell = 0x7FFF; // 077777 octal
    private const ushort DksDoorbellRing = 0x100; // 0400 octal
    private const int DksRingMask = 3;
    private const int DksBufS = 0x60; // 0140 octal
    private const int DksBufH = 0x66; // 0146 octal
    private const int DksFosS = 0x6C; // 0154 octal
    private const int DksFosH = 0x6F; // 0157 octal
    private const int DksAbonentOs = 48;
    private const int DksAreaBase = 0x200; // 01000 octal
    private const int DksAreaSize = 0x300; // 01400 octal
    private const int DksAreaInbuf = 0x288; // 01210 octal
    private const int DksInbufBytes = (DksAreaSize - DksAreaInbuf) * 2 - 1;
    private const int DksMaxLines = 41;
    private const int ArStatus0 = 0;
    private const int ArStatus1 = 1;
    private const int ArCmdIn = 2;
    private const int ArInbuf = 3;
    private const int ArCmdOut = 5;
    private const int ArOutAddr = 6;
    private const int ArOutLen = 7;
    private const int ArFlag = 0x2000; // 020000 octal

    private readonly ushort[][] _dksMemory =
    [
        new ushort[32768], new ushort[32768], new ushort[32768], new ushort[32768]
    ];
    private readonly DksLine[] _dksLines =
        Enumerable.Range(0, DksMaxLines + 1).Select(_ => new DksLine()).ToArray();
    private bool _dksEnabled;
    private uint _dksChannel;
    private bool _dksPolled;
    private int _dksSysBusy;
    private int _dksSysLine;
    private uint _dksSysSrc;
    private uint _dksBufhRecv;
    private IoEventToken? _dksPending;

    public bool DksEnabled => _dksEnabled;
    public uint DksCurrentChannel => _dksChannel;

    /// <summary>Terminal line output (KOI-7/data or system-message bytes), line 1..41.</summary>
    public event Action<int, byte>? DksLineOutput;

    /// <summary>reference cpu ext32 (default on for OS Dubna); false routes opcode 032 to DKS.</summary>
    public bool Ext32Enabled { get; private set; } = true;
    public void ConfigureExt32(bool enabled) => Ext32Enabled = enabled;

    /// <summary>Opcode 032 read when EXT32 is off: reference ACC = dks_read(addr) &lt;&lt; 24.</summary>
    public Word48 ReadKadopam(uint address) => new((ulong)DksRead((int)(address & 0x7FFF)) << 24);

    /// <summary>Opcode 032/0132 write when EXT32 is off: low 16 bits of ACC.</summary>
    public void WriteKadopam(uint address, Word48 value) =>
        DksWrite((int)(address & 0x7FFF), (uint)value.Value);

    /// <summary>Enable/disable and reset the DKS model (reference dks_reset).</summary>
    public void ConfigureDks(bool enabled = true)
    {
        if (_dksPending is IoEventToken token) CancelIo(token);
        _dksPending = null;
        _dksEnabled = enabled;
        _dksChannel = 0;
        _dksPolled = false;
        _dksSysBusy = 0;
        _dksSysLine = 0;
        _dksSysSrc = 0;
        _dksBufhRecv = 0;
        foreach (var memory in _dksMemory) Array.Clear(memory);
        for (int n = 1; n <= DksMaxLines; n++)
        {
            var line = _dksLines[n];
            bool up = line.Up || line.WantConnect;
            line.Up = false;
            line.WantDisconnect = false;
            line.Term = 0;
            line.Echo = true;
            line.Buffer.Clear();
            line.LineReady = false;
            line.Pending = 0;
            line.OutDone = false;
            line.WantConnect = up;
        }
    }

    /// <summary>032 read: returns a 16-bit word into accumulator bits 25-40 in reference.</summary>
    public ushort DksRead(int address)
    {
        int addr = address & 0x7FFF;
        if (addr == 0)
        {
            _dksPolled = true;
            return (ushort)(_dksEnabled ? DksStatus : 0);
        }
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
                DksProcess();
            });
        }
    }

    /// <summary>Connect/disconnect a DKS terminal line (reference dks_line_state).</summary>
    public void ConfigureDksLine(int lineNumber, bool connected)
    {
        if (lineNumber is < 1 or > DksMaxLines)
            throw new ArgumentOutOfRangeException(nameof(lineNumber));
        var line = _dksLines[lineNumber];
        if (connected)
        {
            line.WantDisconnect = false;
            line.WantConnect = true;
            line.Echo = true;
            foreach (char ch in "Connected to DKS\r\n") OutputDks(lineNumber, (byte)ch);
        }
        else
        {
            line.WantConnect = false;
            if (line.Up) line.WantDisconnect = true;
        }
        DksProcess();
    }

    /// <summary>Inject typed KOI-7/ASCII characters on a DKS line with local editing/echo.</summary>
    public void DksLineInput(int lineNumber, ReadOnlySpan<byte> characters)
    {
        if (lineNumber is < 1 or > DksMaxLines)
            throw new ArgumentOutOfRangeException(nameof(lineNumber));
        if (!_dksEnabled) return;
        var line = _dksLines[lineNumber];
        foreach (byte raw in characters)
        {
            if (line.Term == 0 || line.LineReady) break;
            byte c = (byte)(raw & 0x7F);
            if (c is (byte)'\r' or (byte)'\n')
            {
                if (line.Echo) OutputDks(lineNumber, (byte)'\n');
                line.LineReady = true;
            }
            else if (c is (byte)'\b' or 0x7F)
            {
                if (line.Buffer.Count > 0)
                {
                    line.Buffer.RemoveAt(line.Buffer.Count - 1);
                    if (line.Echo)
                    {
                        OutputDks(lineNumber, (byte)'\b');
                        OutputDks(lineNumber, (byte)' ');
                        OutputDks(lineNumber, (byte)'\b');
                    }
                }
            }
            else if (line.Buffer.Count < DksInbufBytes - 1)
            {
                line.Buffer.Add(c);
                if (line.Echo) OutputDks(lineNumber, c);
            }
        }
        DksProcess();
    }

    public void DksLineInput(int lineNumber, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bytes = new byte[text.Length];
        for (int i = 0; i < text.Length; i++) bytes[i] = (byte)text[i];
        DksLineInput(lineNumber, bytes);
    }

    /// <summary>Run the reference dks_poll/dks_process state machine once.</summary>
    public void PumpDks() => DksProcess();

    private ushort DksMem(int address) => _dksMemory[DksChannel][address & 0x7FFF];
    private void DksSetMem(int address, uint value) =>
        _dksMemory[DksChannel][address & 0x7FFF] = (ushort)(value & 0xFFFF);
    private static int DksArea(int line) => DksAreaBase + line * DksAreaSize;

    private bool DksOsReady() => _dksPolled && (_peripheralMask & DksPrp) != 0;

    private bool DksPost(int abonent)
    {
        uint source = (uint)(DksMem(DksBufS) & DksRingMask);
        uint receiver = (uint)(DksMem(DksBufS + 1) & DksRingMask);
        if (((source - receiver) & DksRingMask) == DksRingMask) return false;
        DksSetMem(DksBufS + 2 + (int)source, (uint)abonent);
        DksSetMem(DksBufS, (source + 1) & DksRingMask);
        if ((_peripheral & DksPrp) == 0) NotifyInterrupts();
        _peripheral |= DksPrp;
        NotifyInterrupts();
        return true;
    }

    private int DksFindLine(int e60Line) =>
        e60Line >= 1 && e60Line <= DksMaxLines && _dksLines[e60Line].Up ? e60Line : 0;

    private void DksTakeOutput(int n)
    {
        int area = DksArea(n);
        uint command = DksMem(area + ArCmdOut);
        uint address = (uint)DksMem(area + ArOutAddr) >> 1;
        uint length = DksMem(area + ArOutLen);
        if (command != 4 && command != 5) return;
        DksSetMem(area + ArCmdOut, 0);
        for (uint i = 0; i < length; i++)
        {
            uint word = DksMem((int)(address + i));
            uint low = word & 0xFF;
            if (low == 0) break;
            OutputDks(n, (byte)(low & 0x7F));
            uint high = (word >> 8) & 0xFF;
            if (high == 0) break;
            OutputDks(n, (byte)(high & 0x7F));
        }
        _dksLines[n].OutDone = true;
    }

    private void DksDrainBufh()
    {
        uint source = (uint)(DksMem(DksBufH) & DksRingMask);
        while (_dksBufhRecv != source)
        {
            int abonent = DksMem(DksBufH + 2 + (int)_dksBufhRecv);
            _dksBufhRecv = (_dksBufhRecv + 1) & DksRingMask;
            DksSetMem(DksBufH + 1, _dksBufhRecv);
            int n = DksFindLine(abonent);
            if (n != 0) DksTakeOutput(n);
        }
    }

    private void DksStartLine(int n)
    {
        int area = DksArea(n);
        for (int i = 0; i < 8; i++) DksSetMem(area + i, 0);
        DksSetMem(area + ArInbuf, (uint)((area + DksAreaInbuf) << 1));
        var line = _dksLines[n];
        line.Buffer.Clear();
        line.LineReady = false;
        line.Pending = 0;
        line.OutDone = false;
    }

    private void DksPostSysRequest(int n, int code)
    {
        int area = DksArea(n);
        DksSetMem(DksFosS, (uint)code);
        DksSetMem(DksFosS + 1, (uint)(code == 1 ? n : _dksLines[n].Term));
        DksSetMem(DksFosS + 2, code == 1 ? (uint)(area << 1) : 0);
        _dksSysSrc = (uint)(DksMem(DksBufS) & DksRingMask);
        if (!DksPost(DksAbonentOs)) return;
        _dksSysBusy = code;
        _dksSysLine = n;
    }

    private void DksPostLineEvent(int n, int command)
    {
        int area = DksArea(n);
        DksSetMem(area + ArCmdIn, (uint)command);
        if (command == 4) DksSetMem(area + ArStatus0, DksMem(area + ArStatus0) | (uint)ArFlag);
        if (!DksPost(_dksLines[n].Term))
        {
            DksSetMem(area + ArCmdIn, 0);
            return;
        }
        _dksLines[n].Pending = command;
    }

    private void DksPassInput(int n)
    {
        int area = DksArea(n) + DksAreaInbuf;
        var line = _dksLines[n];
        for (int i = 0; i <= line.Buffer.Count; i += 2)
        {
            uint low = i < line.Buffer.Count ? line.Buffer[i] : 0u;
            uint high = i + 1 < line.Buffer.Count ? line.Buffer[i + 1] : 0u;
            DksSetMem(area + i / 2, low | (high << 8));
        }
        DksPostLineEvent(n, 4);
        if (line.Pending == 4)
        {
            line.Buffer.Clear();
            line.LineReady = false;
        }
    }

    private void DksCheckAck(int n)
    {
        int area = DksArea(n);
        var line = _dksLines[n];
        if (line.Pending == 4 && (DksMem(area + ArStatus0) & ArFlag) == 0) line.Pending = 0;
        else if (line.Pending == 5 && (DksMem(area + ArStatus1) & ArFlag) == 0) line.Pending = 0;
    }

    private void DksProcess()
    {
        if (!_dksEnabled) return;
        DksDrainBufh();
        if (_dksSysBusy == 1 && DksMem(DksFosH) == 2)
        {
            int term = DksMem(DksFosH + 1);
            int result = DksMem(DksFosH + 2);
            DksSetMem(DksFosH, 0);
            _dksSysBusy = 0;
            if (result == 0)
            {
                _dksLines[_dksSysLine].Term = term;
            }
            else
            {
                string message = result == 1 ? "\r\nDKS: line busy\r\n" : "\r\nDKS: no free terminal\r\n";
                foreach (char ch in message) OutputDks(_dksSysLine, (byte)ch);
                _dksLines[_dksSysLine].Up = false;
            }
        }
        if (_dksSysBusy == 3)
        {
            uint posted = (DksMem(DksBufS) - _dksSysSrc) & DksRingMask;
            uint taken = (DksMem(DksBufS + 1) - _dksSysSrc) & DksRingMask;
            if (taken != 0 && taken <= posted)
            {
                _dksSysBusy = 0;
                _dksLines[_dksSysLine].Term = 0;
            }
        }
        for (int n = 1; n <= DksMaxLines; n++)
        {
            var line = _dksLines[n];
            if (_dksSysBusy == 0 && line.WantDisconnect)
            {
                line.WantDisconnect = false;
                if (line.Term != 0) DksPostSysRequest(n, 3);
                line.Up = false;
                continue;
            }
            if (_dksSysBusy == 0 && line.WantConnect && DksOsReady())
            {
                line.WantConnect = false;
                DksStartLine(n);
                line.Up = true;
                DksPostSysRequest(n, 1);
                if (_dksSysBusy == 0)
                {
                    line.Up = false;
                    line.WantConnect = true;
                }
                continue;
            }
            if (line.Term == 0) continue;
            DksCheckAck(n);
            if (line.Pending != 0) continue;
            if (line.OutDone)
            {
                DksPostLineEvent(n, 5);
                if (line.Pending != 0) line.OutDone = false;
            }
            else if (line.LineReady)
            {
                DksPassInput(n);
            }
        }
    }

    private void OutputDks(int line, byte value) => DksLineOutput?.Invoke(line, value);

    private sealed class DksLine
    {
        public bool Up;
        public bool WantConnect;
        public bool WantDisconnect;
        public int Term;
        public bool Echo = true;
        public readonly List<byte> Buffer = new();
        public bool LineReady;
        public int Pending;
        public bool OutDone;
    }
}
