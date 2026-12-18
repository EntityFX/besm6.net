using System.Globalization;
using System.Threading.Channels;
using Besm6.Architecture.Numerics;
using Besm6.AspNetCore.Web.Hosting;
using Besm6.AspNetCore.Web.Protocol;
using Besm6.Assembler.Disassembly;
using Besm6.Runtime;
using Besm6.Runtime.Devices;
using Besm6.Runtime.Encoding;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Storage;

namespace Besm6.AspNetCore.Web.Worker;

public sealed partial class WorkerSession
{
    private sealed record Attachment(string Kind, int Unit, TapeImage Image, string? BuiltinId);
    private readonly Dictionary<(string Kind, int Unit), Attachment> _attachments = new();
    private sealed record TerminalLine(string Text, TeletypeDevice? Device = null);
    private readonly Channel<TerminalLine> _terminalInput = Channel.CreateBounded<TerminalLine>(64);
    private readonly AutoResetEvent _inputAvailable = new(false);
    private volatile bool _waitingForInput;
    private MachineJobConfiguration? _standaloneConfiguration;
    private StorageDeviceData[] _standaloneMounts = [];
    private PeripheralProfileData? _peripheralProfile;

    private async Task SendPeripheralProfileAsync(PeripheralProfileData profile)
    {
        _peripheralProfile = profile;
        await SendAsync("peripherals", profile);
    }

    private async Task DeviceCommandAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or FormatException or OverflowException)
        {
            // An invalid inspection request must not change a paused/running machine's state.
            await SendAsync("commandError", new ErrorData(ex.Message, null));
        }
    }

    private void AttachDeviceSinks()
    {
        if (_machine!.Devices.GetDevice(0x4000) is TeletypeDevice tty)
            tty.Output = text => _output.Append("terminal", text);
        _machine.Puncher.CardPunched += card => SendPunchCard(0, card);
        if (_machine.SupervisorIo is not { } io) return;
        io.ConsoleOutput += AppendConsoleOutput;
        io.SerialOutput += AppendSerialOutput;
        io.PrinterOutput += AppendPrinterRows;
        io.EsPrinterOutput += AppendEsPrinterText;
        io.CardPunched += SendPunchCard;
        io.PaperTapePunched += (unit, value) =>
            SendAsync("paperPunch", new PaperTapePunchData(unit, value)).GetAwaiter().GetResult();
        io.PlotterOutput += (move, value) =>
            SendAsync("plotterWord", new PlotterWordData(move, value)).GetAwaiter().GetResult();
        io.CardDeckAttached += (unit, cards) => SendCardReader(new CardReaderData(unit, "attached", Cards: cards));
        io.CardControl += (unit, command) => SendCardReader(new CardReaderData(unit, "control", Command: (int)command));
        io.CardColumn += (unit, column, register) =>
        {
            if (column < 0 || column == 40 || column % 10 == 0)
                SendCardReader(new CardReaderData(unit, "column", Column: column, Register: (int)register));
        };
    }

    private void SendPunchCard(int unit, PunchCardImage card)
    {
        var rows = Enumerable.Range(0, 12).Select(row => new string(Enumerable.Range(0, 80)
            .Select(column => card.IsPunched(row, column) ? '1' : '0').ToArray())).ToArray();
        SendAsync("punchcard", new PunchCardData(rows, unit)).GetAwaiter().GetResult();
    }

    private void SendCardReader(CardReaderData data) =>
        SendAsync("cardReader", data).GetAwaiter().GetResult();

    private void AppendConsoleOutput(int channel, byte value) =>
        _output.Append(channel == 0 ? "terminal" : $"console:{channel}",
            CosyCodec.Koi7ToUnicode((byte)(value & 0x7F)).ToString());

    private void AppendSerialOutput(int line, byte value) =>
        _output.Append(line == 1 ? "terminal" : $"serial:{line}",
            CosyCodec.Koi7ToUnicode((byte)(value & 0x7F)).ToString());

    private void AppendPrinterRows(int unit, byte[][] rows)
    {
        var text = new System.Text.StringBuilder();
        foreach (byte[] row in rows)
        {
            foreach (byte value in row)
                text.Append(value == 255 ? ' ' : CosyCodec.GostToUnicode(value));
            text.AppendLine();
        }
        _output.Append(unit == 0 ? "print" : $"print:{unit}", text.ToString());
    }

    private void AppendEsPrinterText(int unit, string text) =>
        _output.Append(unit == 0 ? "esprint" : $"esprint:{unit}", text);

    private Task AcceptInputAsync(WorkerCommand command)
    {
        if (command.Text is null || command.Text.Length > 4096 || command.Text.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new ArgumentException("Enter one line up to 4096 characters without NUL.");
        string target = command.InputTarget ?? "";
        if (_standalone)
        {
            if (_machine?.SupervisorIo is not { } io)
                throw new InvalidOperationException("Load a machine before sending input.");
            if (_nativeOsBoot is not null)
            {
                if (target is "" or "terminal" or "console:0")
                {
                    _nativeOsBoot.Boot.TypeConsoleLine(command.Text);
                    return SendAsync("inputAccepted", new { target = "console:0" });
                }
                if (target == "console:1")
                {
                    io.TypeConsoleText(1, command.Text + "\r");
                    return SendAsync("inputAccepted", new { target });
                }
                if (TryParseLineTarget(target, "serial:", 1, 24, out int serialLine))
                {
                    io.ReceiveSerial(serialLine, System.Text.Encoding.Latin1.GetBytes(
                        CosyCodec.Utf8ToKoi7(command.Text + "\n")));
                    return SendAsync("inputAccepted", new { target });
                }
                throw new ArgumentException("Unknown terminal input target.");
            }
            if (target is "" or "terminal")
            {
                if (_peripheralProfile?.Consoles.Contains(0) == true)
                {
                    io.TypeConsoleText(0, command.Text + "\r");
                    return SendAsync("inputAccepted", new { target = "console:0" });
                }
                if (_peripheralProfile is null || _peripheralProfile.SerialTerminals.Contains(1))
                {
                    io.ReceiveSerial(1, System.Text.Encoding.Latin1.GetBytes(
                        CosyCodec.Utf8ToKoi7(command.Text + "\n")));
                    return SendAsync("inputAccepted", new { target = "serial:1" });
                }
                throw new InvalidOperationException("No console or serial terminal is attached to this profile.");
            }
            if (TryParseLineTarget(target, "console:", 0, 1, out int console))
            {
                io.TypeConsoleText(console, command.Text + "\r");
                return SendAsync("inputAccepted", new { target });
            }
            if (TryParseLineTarget(target, "serial:", 1, 24, out int line))
            {
                io.ReceiveSerial(line, System.Text.Encoding.Latin1.GetBytes(
                    CosyCodec.Utf8ToKoi7(command.Text + "\n")));
                return SendAsync("inputAccepted", new { target });
            }
            throw new ArgumentException("Unknown terminal input target.");
        }
        if (_terminalInput.Reader.Count >= 64) throw new InvalidOperationException("Terminal input queue is full.");
        TeletypeDevice? device = null;
        if (target == "teletype")
        {
            if (_machine?.Devices.GetDevice(0x4000) is not TeletypeDevice tty)
                throw new InvalidOperationException("Load a machine before sending teletype input.");
            tty.SendInput(command.Text + "\n");
            device = tty;
        }
        else if (target is not ("" or "terminal")) throw new ArgumentException("Unknown terminal input target.");
        if (!_terminalInput.Writer.TryWrite(new(command.Text, device))) throw new InvalidOperationException("Terminal input queue is full.");
        _inputAvailable.Set();
        return SendAsync("inputAccepted", new { target = target.Length == 0 ? "terminal" : target, waiting = _waitingForInput });
    }

    private static bool TryParseLineTarget(string target, string prefix, int first, int last, out int line)
    {
        line = 0;
        return target.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(target[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out line)
            && line >= first && line <= last;
    }

    private void WriteTerminalOutput(string text)
    {
        if (_machine?.Devices.GetDevice(0x4000) is TeletypeDevice tty)
            foreach (char character in text) tty.WriteCharacter(new Word48(character));
        else _output.Append("terminal", text);
    }

    private static string ConsumeTerminalLine(TerminalLine line)
    {
        if (line.Device is null) return line.Text;
        var text = new System.Text.StringBuilder();
        for (int i = 0; i <= line.Text.Length; i++)
        {
            char character = (char)line.Device.ReadCharacter().Value;
            if (character is '\n' or '\0') break;
            text.Append(character);
        }
        return text.ToString();
    }

    private string ReadTerminalInput(string prompt)
    {
        var token = _runCancellation!.Token;
        if (_terminalInput.Reader.TryRead(out var queued)) return ConsumeTerminalLine(queued);
        _waitingForInput = true;
        try
        {
            _output.FlushAsync().GetAwaiter().GetResult();
            SendSnapshotAsync().GetAwaiter().GetResult();
            SendAsync("inputRequest", new { prompt }).GetAwaiter().GetResult();
            SendStateAsync("WaitingInput").GetAwaiter().GetResult();
            TerminalLine? line;
            while (!_terminalInput.Reader.TryRead(out line))
            {
                // Keep the same safe pause/snapshot boundary while a host read is pending.
                ExecutionBoundary(token);
                _inputAvailable.WaitOne(50);
            }
            ExecutionBoundary(token);
            string text = ConsumeTerminalLine(line);
            _waitingForInput = false;
            SendStateAsync("Running").GetAwaiter().GetResult();
            return text;
        }
        finally { _waitingForInput = false; }
    }

    private void ClearInput()
    {
        while (_terminalInput.Reader.TryRead(out _)) { }
    }

    private bool IsExecutionSafelyStopped() =>
        _terminal || _runTask is not { IsCompleted: false } || !_resume.IsSet;

    private void RequirePausedDevices()
    {
        if (!IsExecutionSafelyStopped())
            throw new InvalidOperationException("Pause or stop execution before inspecting or mounting media.");
    }

    private void RequireHostedMediaMount()
    {
        if (_standalone)
            throw new InvalidOperationException(
                "Supervisor media are configured in machine.json. Use Read / Disassemble on the configured units.");
    }

    private void EnsureMediaLoader()
    {
        if (_loader is not null) return;
        _machine ??= new Besm6.Runtime.MachineCore(puncherOutputDir: _directory);
        _loader = new DubnaLoader(_machine, Path.Combine(AppContext.BaseDirectory, "tapes")) { HostFileDirectory = _directory };
        foreach (var attachment in _attachments.Values) ApplyAttachment(attachment);
    }

    private void ApplyAttachment(Attachment attachment)
    {
        if (attachment.BuiltinId is not null && attachment.Kind != "Drum")
        {
            _loader!.UnmountImage(attachment.Kind, attachment.Unit);
            if (!_loader.MountTape(attachment.Unit, attachment.Image.VolumeId, !attachment.Image.ReadOnly))
                throw new InvalidOperationException("Cannot mount runtime tape.");
        }
        else _loader!.MountImage(attachment.Kind, attachment.Unit, attachment.Image, replace: true);
    }

    private TapeImage ResolveMedia(string id)
    {
        if (MediaCatalog.TryGet(id, out string path, out long volume)) return TapeImage.LoadFromFile(volume, path);
        if (id.StartsWith("upload:", StringComparison.Ordinal) && Guid.TryParseExact(id[7..], "N", out var upload))
            return TapeImage.LoadFromFile(0, Path.Combine(_directory, $"media-{upload:N}.bin"));
        string[] parts = id.Split(':');
        if (parts.Length == 3 && parts[0] == "mounted" && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int unit))
        {
            EnsureMediaLoader();
            return _loader!.GetMountedImage(parts[1], unit) ?? throw new InvalidOperationException("No image is mounted on that unit.");
        }
        throw new ArgumentException("Select a built-in, uploaded or mounted image.");
    }

    private async Task HandleMediaAsync(WorkerCommand command)
    {
        RequirePausedDevices();
        if (command.Type is "mount" or "unmount") RequireHostedMediaMount();
        if (command.Type == "unmount")
        {
            EnsureMediaLoader();
            _loader!.UnmountImage(command.Kind, command.Unit);
            _attachments.Remove((command.Kind == "Tape" ? "Disk" : command.Kind, command.Unit));
            await SendSnapshotAsync();
            return;
        }
        string id = command.MediaId ?? throw new ArgumentException("Select a media image.");
        TapeImage source;
        if (_standalone) source = ResolveStandaloneMedia(id);
        else
        {
            EnsureMediaLoader();
            source = ResolveMedia(id);
        }
        if (command.Type == "mount")
        {
            if (!long.TryParse(command.Volume, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long volume) || volume is < 0 or > 0xFFFFFFFFFFFF)
                throw new ArgumentException("Volume ID must be a 48-bit hexadecimal number.");
            if (command.Kind is not ("Disk" or "Tape" or "Drum")) throw new ArgumentException("Select Disk, Tape or Drum.");
            bool validUnit = command.Kind == "Drum" ? command.Unit is >= 0 and <= 31 : command.Unit is >= 24 and <= 55;
            if (!validUnit) throw new ArgumentException("Disk/tape units: 30–67 OCT. Drum units: 0–37 OCT.");
            if (!command.Replace && _loader!.GetMountedImage(command.Kind, command.Unit) is not null)
                throw new InvalidOperationException("Unit is already mounted. Select Replace to replace it.");
            string? builtin = id.StartsWith("builtin:", StringComparison.Ordinal) ? id : null;
            var image = new TapeImage(builtin is null ? volume : source.VolumeId, (byte[])source.Data.Clone(), command.ReadOnly);
            var attachment = new Attachment(command.Kind, command.Unit, image, builtin);
            ApplyAttachment(attachment);
            _attachments[(command.Kind == "Tape" ? "Disk" : command.Kind, command.Unit)] = attachment;
            await SendSnapshotAsync();
            return;
        }
        if (command.MediaOffset < 0 || command.MediaCount is < 1 or > 128 || command.MediaOffset >= source.NumWords)
            throw new ArgumentException("Select an existing word offset and 1–128 words.");
        int count = Math.Min(command.MediaCount, source.NumWords - command.MediaOffset);
        int? loadedAddress = null;
        if (command.Type == "mediaToMemory")
        {
            if (command.MemoryAddress < 0 || command.MemoryAddress > _machine!.Memory.Size - count)
                throw new ArgumentException("The destination range must fit in machine memory.");
            for (int i = 0; i < count; i++) _machine.Memory.Write((uint)(command.MemoryAddress + i), new Word48((ulong)source.ReadWord(command.MediaOffset + i)));
            loadedAddress = command.MemoryAddress;
            _memoryAddress = command.MemoryAddress;
            await SendSnapshotAsync();
        }
        var words = Enumerable.Range(command.MediaOffset, count).Select(offset =>
        {
            ulong word = (ulong)source.ReadWord(offset);
            string text = new(Enumerable.Range(0, 6).Select(i =>
            {
                byte code = (byte)(word >> (40 - i * 8));
                return code is >= 32 and < 128 ? CosyCodec.Koi7ToUnicode(code) : '·';
            }).ToArray());
            return new MediaWord(offset, word.ToString("X12"), Disassembler.DisasmWord(word), text);
        }).ToArray();
        await SendAsync("mediaView", new MediaViewData(id, source.NumWords, words, loadedAddress));
    }

    private TapeImage ResolveStandaloneMedia(string id)
    {
        string[] parts = id.Split(':');
        if (parts.Length == 3 && parts[0] == "mounted" &&
            int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int unit))
        {
            var io = _machine?.SupervisorIo ?? throw new InvalidOperationException("No supervisor machine is loaded.");
            try
            {
                if (parts[1] == "Disk") return DenseImage(io.SnapshotDisk(unit).Select(word => word.Data.Value).ToArray());
                if (parts[1] == "Drum") return DenseImage(io.SnapshotDrum(unit).Select(word => word.Data.Value).ToArray());
                if (parts[1] == "Tape")
                {
                    byte[] data = io.SnapshotMagneticTapeRecords(unit)
                        .Where(record => record is not null).SelectMany(record => record!).ToArray();
                    int padded = (data.Length + 5) / 6 * 6;
                    if (padded != data.Length) Array.Resize(ref data, padded);
                    return new TapeImage(0, data, true);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                throw new InvalidOperationException("That media unit is not attached in this profile.", ex);
            }
        }
        throw new ArgumentException("Select a configured Disk, Drum or Tape unit of this profile.");
    }

    private static TapeImage DenseImage(ulong[] words)
    {
        var data = new byte[checked(words.Length * 6)];
        for (int index = 0; index < words.Length; index++)
        {
            ulong value = words[index] & 0xFFFFFFFFFFFFUL;
            for (int b = 0; b < 6; b++) data[index * 6 + b] = (byte)(value >> (40 - b * 8));
        }
        return new TapeImage(0, data, true);
    }

    private StorageData BuildStandaloneStorage()
    {
        var mounts = new List<StorageDeviceData>();
        var seen = new HashSet<(string Kind, int Unit)>();
        void Add(string kind, int unit, long volume, bool readOnly)
        {
            if (!seen.Add((kind, unit))) return;
            mounts.Add(new StorageDeviceData(kind, Convert.ToString(unit, 8), volume.ToString("X12"),
                readOnly, MountWordCount(_machine?.SupervisorIo, kind, unit)));
        }
        var devices = _standaloneConfiguration?.Devices;
        if (devices is not null)
        {
            foreach (var disk in devices.DiskImages) Add("Disk", disk.Unit, 0, disk.ReadOnly);
            foreach (var disk in devices.ScratchDisks) Add("Disk", disk.Unit, disk.Volume, false);
            foreach (int drum in devices.ScratchDrums) Add("Drum", drum, 0, false);
            foreach (var media in devices.Media)
            {
                string kind = (media.Kind ?? "").Trim().ToLowerInvariant() switch
                {
                    "disk" => "Disk", "drum" => "Drum", "tape" => "Tape", _ => ""
                };
                if (kind.Length != 0) Add(kind, media.Unit, media.VolumeId, media.ReadOnly);
            }
        }
        return new StorageData(mounts.ToArray(), SessionFiles());
    }

    private static int MountWordCount(SupervisorIoController? io, string kind, int unit)
    {
        if (io is null) return 0;
        try
        {
            return kind switch
            {
                "Disk" => io.SnapshotDisk(unit).Length,
                "Drum" => io.SnapshotDrum(unit).Length,
                "Tape" => io.SnapshotMagneticTapeRecords(unit)
                    .Where(record => record is not null).Sum(record => record!.Length) / 8,
                _ => 0
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return 0;
        }
    }

    private SessionFileData[] SessionFiles() =>
        Directory.GetFiles(_directory).OrderBy(path => path)
            .Select(path => new FileInfo(path))
            .Select(file => new SessionFileData(file.Name, file.Length)).ToArray();

    private static PeripheralProfileData BuildHostedProfile(string profile, bool hostedDevices) =>
        hostedDevices
            ? new PeripheralProfileData(profile,
                [new PeripheralUnitData("adpu", 0, "print")],
                [0], [], [], [], [], [],
                ["watanabe", "calcomp", "tektronix"],
                Teletype: true, HostedTerminal: true, HostedStorage: true, StandaloneStorage: false)
            : new PeripheralProfileData(profile, [], [], [], [], [], [], [], [],
                Teletype: false, HostedTerminal: false, HostedStorage: false, StandaloneStorage: false);

    private static PeripheralProfileData CreateStandaloneProfile(string profile,
        MachineJobConfiguration configuration, bool nativeOs, bool dispak)
    {
        var devices = configuration.Devices ?? new MachineDeviceConfiguration();
        var printerKinds = new SortedDictionary<int, string>();
        if (nativeOs) printerKinds[0] = "adpu";
        foreach (int unit in devices.Printers) printerKinds[unit] = "adpu";
        foreach (int unit in devices.EsPrinters) printerKinds[unit] = "es";
        var printers = printerKinds.Select(pair =>
        {
            bool es = pair.Value == "es";
            string channel = es
                ? (pair.Key == 0 ? "esprint" : $"esprint:{pair.Key}")
                : (pair.Key == 0 ? "print" : $"print:{pair.Key}");
            return new PeripheralUnitData(pair.Value, pair.Key, channel);
        }).ToArray();
        var consoles = new SortedSet<int>(devices.Consoles);
        var serial = new SortedSet<int>(devices.SerialTerminals);
        if (nativeOs)
        {
            if (!dispak) consoles.Add(0);
            serial.Add(1);
        }
        var paperReaders = new SortedSet<int>(devices.PaperTapes.Select(tape => tape.Reader));
        var cardReaders = new SortedSet<int>();
        foreach (var media in devices.Media)
            if (string.Equals(media.Kind, "card", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(media.Kind, "vu", StringComparison.OrdinalIgnoreCase))
                cardReaders.Add(media.Unit);
        foreach (var job in configuration.Jobs)
        {
            string kind = (job.Kind ?? "").Trim().ToLowerInvariant();
            if (kind is "card" or "vu") cardReaders.Add(job.Unit);
            else if (kind is "papertape" or "paper-tape" or "tape" or "dispak") paperReaders.Add(job.Reader);
        }
        return new PeripheralProfileData(profile, printers,
            devices.CardPunches.Distinct().OrderBy(unit => unit).ToArray(),
            devices.PaperTapePunches.Distinct().OrderBy(unit => unit).ToArray(),
            paperReaders.ToArray(), cardReaders.ToArray(), consoles.ToArray(), serial.ToArray(),
            devices.Plotter ? ["clc"] : [],
            Teletype: false, HostedTerminal: false, HostedStorage: false, StandaloneStorage: true);
    }
}
