using Besm6.Runtime.Configuration;
using Besm6.Runtime.Devices;
using Besm6.Runtime.Machine;
using System.Security.Cryptography;
using System.Text;

namespace Besm6.Runtime.Loading;

/// <summary>Explicit startup attachments. File names resolve against the job file,
/// images remain in memory, and no media is written back to a host path.</summary>
public sealed class MachineDeviceConfiguration
{
    public List<MachineDiskImage> DiskImages { get; set; } = new();
    public List<MachineScratchDisk> ScratchDisks { get; set; } = new();
    public List<int> ScratchDrums { get; set; } = new();
    /// <summary>
    /// Explicit media attachments for the native supervisor. The list is the
    /// single source of device roles; no image filename is implied by code.
    /// </summary>
    public List<MachineMediaAttachment> Media { get; set; } = new();
    public List<int> SerialTerminals { get; set; } = new();
    public List<int> Printers { get; set; } = new();
    /// <summary>
    /// Printers configured as АЦПУ ЕС-7032/7033 (<c>set prnN es</c>). They use
    /// 033 070/071, 033 4027 and 04070/04071 instead of the АЦПУ-128 hammers;
    /// units not listed here stay regular. Empty by default.
    /// </summary>
    public List<int> EsPrinters { get; set; } = new();
    /// <summary>PI card-punch units 0..1 (033 0100/0101). Empty by default.</summary>
    public List<int> CardPunches { get; set; } = new();
    /// <summary>PL80 paper-tape punch units 0..1 (033 0170/0171). Empty by default.</summary>
    public List<int> PaperTapePunches { get; set; } = new();
    /// <summary>Parallel console channels 0..1 (033 0124/0125) to connect. Empty by default.</summary>
    public List<int> Consoles { get; set; } = new();
    /// <summary>Attach the single CalComp CLC plotter (002 035 / 033 0152).</summary>
    public bool Plotter { get; set; }
    /// <summary>
    /// Parallel operator-console terminal: "vidi" (Videoton-340, the state that
    /// reference <c>attach ttyN console</c> selects, and the reference card-run.ini
    /// line) or "consul" (plain Consul-254). Defaults to the reference VIDI line.
    /// </summary>
    public string ConsoleTerminal { get; set; } = "vidi";
    /// <summary>The reference console is configured with <c>authbs</c>.</summary>
    public bool ConsoleAuthenticBackspace { get; set; } = true;
    public List<MachinePaperTape> PaperTapes { get; set; } = new();
    public bool StartTimer { get; set; }
    public bool IncludeSlowClock { get; set; }
    public bool StartSerialClock { get; set; }
    public ulong TimerPeriodTicks { get; set; }
    public ulong SerialPeriodTicks { get; set; }

    internal Action<SupervisorIoController> Prepare(string directory, MachineExecutionModel model)
    {
        ArgumentNullException.ThrowIfNull(DiskImages); ArgumentNullException.ThrowIfNull(ScratchDisks);
        ArgumentNullException.ThrowIfNull(ScratchDrums); ArgumentNullException.ThrowIfNull(SerialTerminals);
        ArgumentNullException.ThrowIfNull(Printers); ArgumentNullException.ThrowIfNull(PaperTapes);
        ArgumentNullException.ThrowIfNull(Media);
        ArgumentNullException.ThrowIfNull(EsPrinters); ArgumentNullException.ThrowIfNull(CardPunches);
        ArgumentNullException.ThrowIfNull(PaperTapePunches); ArgumentNullException.ThrowIfNull(Consoles);
        // A job may define both calendars for CLI owner selection. Hardware uses
        // only timing.devices nanoseconds; these independent tick rates are dormant.
        if (model == MachineExecutionModel.Functional &&
            (StartTimer && TimerPeriodTicks == 0 || StartSerialClock && SerialPeriodTicks == 0))
            throw new ArgumentException("Enabled functional clocks require positive tick periods.");
        var units = new HashSet<int>();
        var disks = new List<(int Unit, byte[] Bytes, bool ReadOnly)>();
        foreach (var disk in DiskImages)
        {
            if (disk is null || disk.Unit is < 0 or > 15 || !units.Add(disk.Unit))
                throw new ArgumentException("Disk units must be unique and within 0..15.");
            var bytes = ReadAsset(directory, disk.File, disk.Sha256);
            if (bytes.Length == 0 || bytes.Length % (SupervisorIoController.ZoneWords * 8) != 0)
                throw new ArgumentException("Invalid disk image length.");
            disks.Add((disk.Unit, bytes, disk.ReadOnly));
        }
        foreach (var disk in ScratchDisks)
            if (disk is null || disk.Unit is < 0 or > 15 || !units.Add(disk.Unit) || disk.Volume is < 2048 or > 4095)
                throw new ArgumentException("Scratch disk unit/volume is invalid or duplicated.");
        ValidateUnits(ScratchDrums, 0, 1); ValidateUnits(SerialTerminals, 1, 24); ValidateUnits(Printers, 0, 1);
        ValidateUnits(EsPrinters, 0, 1); ValidateUnits(CardPunches, 0, 1); ValidateUnits(PaperTapePunches, 0, 1);
        ValidateUnits(Consoles, 0, 1);
        var peripherals = CreatePeripheralPlan();
        var readers = new HashSet<int>();
        var tapes = new List<(int Reader, string Text)>();
        foreach (var tape in PaperTapes)
        {
            if (tape is null || tape.Reader is < 0 or > 1 || !readers.Add(tape.Reader))
                throw new ArgumentException("Paper readers must be unique and within 0..1.");
            var bytes = ReadAsset(directory, tape.File, tape.Sha256);
            tapes.Add((tape.Reader, new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF')));
        }
        var media = ResolveMedia(directory);
        // Capture startup values so mutation of the DTO cannot change an admitted plan.
        var scratch = ScratchDisks.Select(disk => (disk.Unit, disk.Volume)).ToArray();
        var drums = ScratchDrums.ToArray();
        return io =>
        {
            foreach (var disk in disks) io.AttachDiskImage(disk.Unit, disk.Bytes, disk.ReadOnly);
            foreach (var disk in scratch) io.CreateScratchDisk(disk.Unit, disk.Volume);
            foreach (int drum in drums) io.CreateScratchDrum(drum);
            AttachResolved(io, media);
            foreach (var tape in tapes) io.AttachPaperTapeText(tape.Reader, tape.Text);
            peripherals.Apply(io, model);
        };
    }

    /// <summary>
    /// Apply only the non-media peripheral selections (terminals, consoles,
    /// printers, punches, plotter and optionally clocks). Native OS sessions call
    /// this after their boot defaults so profile JSON can add or replace devices.
    /// </summary>
    public void ConfigurePeripherals(SupervisorIoController io, MachineExecutionModel model,
        bool includeClocks = true)
    {
        ArgumentNullException.ThrowIfNull(io);
        ArgumentNullException.ThrowIfNull(SerialTerminals); ArgumentNullException.ThrowIfNull(Printers);
        ArgumentNullException.ThrowIfNull(EsPrinters); ArgumentNullException.ThrowIfNull(CardPunches);
        ArgumentNullException.ThrowIfNull(PaperTapePunches); ArgumentNullException.ThrowIfNull(Consoles);
        if (includeClocks && model == MachineExecutionModel.Functional &&
            (StartTimer && TimerPeriodTicks == 0 || StartSerialClock && SerialPeriodTicks == 0))
            throw new ArgumentException("Enabled functional clocks require positive tick periods.");
        ValidateUnits(SerialTerminals, 1, 24); ValidateUnits(Printers, 0, 1);
        ValidateUnits(EsPrinters, 0, 1); ValidateUnits(CardPunches, 0, 1);
        ValidateUnits(PaperTapePunches, 0, 1); ValidateUnits(Consoles, 0, 1);
        CreatePeripheralPlan(includeClocks).Apply(io, model);
    }

    private PeripheralPlan CreatePeripheralPlan(bool includeClocks = true)
    {
        ConsoleTerminalMode consoleTerminal = (ConsoleTerminal ?? "").Trim().ToLowerInvariant() switch
        {
            "vidi" or "vt" or "videoton" or "videoton-340" => ConsoleTerminalMode.Vidi,
            "consul" or "consul-254" => ConsoleTerminalMode.Consul,
            _ => throw new ArgumentException("consoleTerminal must be 'vidi' or 'consul'.")
        };
        var consoles = new bool[2];
        foreach (int channel in Consoles) consoles[channel] = true;
        return new PeripheralPlan(consoleTerminal, ConsoleAuthenticBackspace, consoles,
            SerialTerminals.ToArray(), Printers.ToArray(), EsPrinters.ToArray(),
            CardPunches.ToArray(), PaperTapePunches.ToArray(), Plotter,
            includeClocks && StartTimer, includeClocks && IncludeSlowClock, includeClocks && StartSerialClock,
            TimerPeriodTicks, SerialPeriodTicks);
    }

    private sealed record PeripheralPlan(
        ConsoleTerminalMode ConsoleTerminal, bool AuthBackspace, bool[] Consoles,
        int[] SerialTerminals, int[] Printers, int[] EsPrinters,
        int[] CardPunches, int[] PaperTapePunches, bool Plotter,
        bool StartTimer, bool IncludeSlowClock, bool StartSerialClock,
        ulong TimerPeriodTicks, ulong SerialPeriodTicks)
    {
        public void Apply(SupervisorIoController io, MachineExecutionModel model)
        {
            foreach (int terminal in SerialTerminals) io.ConfigureSerialTerminal(terminal);
            for (int channel = 0; channel < Consoles.Length; channel++)
            {
                // Channel 0 keeps its historical mode selection even when no
                // console is connected; configured channels are also connected.
                if (channel == 0 || Consoles[channel])
                    io.ConfigureConsoleTerminal(channel, ConsoleTerminal, AuthBackspace);
                if (Consoles[channel]) io.ConfigureConsole(channel);
            }
            foreach (int printer in Printers) io.ConfigurePrinter(printer);
            foreach (int printer in EsPrinters) io.ConfigurePrinter(printer, es: true);
            foreach (int unit in CardPunches) io.ConfigureCardPunch(unit);
            foreach (int unit in PaperTapePunches) io.ConfigurePaperTapePunch(unit);
            if (Plotter) io.ConfigurePlotter();
            if (model == MachineExecutionModel.Hardware)
            {
                if (StartSerialClock) io.StartHardwareSerialClock();
                if (StartTimer) io.StartHardwareTimer(IncludeSlowClock);
            }
            else
            {
                if (StartSerialClock) io.StartSerialClock(SerialPeriodTicks);
                if (StartTimer) io.StartTimer(TimerPeriodTicks, IncludeSlowClock);
            }
        }
    }

    /// <summary>
    /// Attach only the explicit media entries. Missing files, unsupported
    /// kinds and units outside the native controller range are reported as
    /// unavailable; they are never silently substituted by another filename.
    /// </summary>
    public IReadOnlyList<MachineMediaResolution> AttachMedia(SupervisorIoController io, string directory)
        => AttachResolved(io, ResolveMedia(directory));

    /// <summary>Attach explicit blank-scratch media for native sessions (same
    /// semantics as <see cref="Prepare"/> without host files, clocks or terminals).</summary>
    internal void AttachScratch(SupervisorIoController io)
    {
        ArgumentNullException.ThrowIfNull(ScratchDrums);
        ArgumentNullException.ThrowIfNull(ScratchDisks);
        ValidateUnits(ScratchDrums, 0, 1);
        var units = new HashSet<int>();
        foreach (var disk in ScratchDisks)
            if (disk is null || disk.Unit is < 0 or > 15 || !units.Add(disk.Unit) || disk.Volume is < 2048 or > 4095)
                throw new ArgumentException("Scratch disk unit/volume is invalid or duplicated.");
        foreach (int drum in ScratchDrums) io.CreateScratchDrum(drum);
        foreach (var disk in ScratchDisks) io.CreateScratchDisk(disk.Unit, disk.Volume);
    }

    /// <summary>Load prepared paper-tape text for a native OS session.
    /// SHA256 is optional for session-staged tapes and verified when present.</summary>
    internal IReadOnlyList<(int Reader, string Text)> LoadPaperTapeTexts(string directory)
    {
        ArgumentNullException.ThrowIfNull(PaperTapes);
        var readers = new HashSet<int>();
        var result = new List<(int Reader, string Text)>();
        foreach (var tape in PaperTapes)
        {
            if (tape is null || tape.Reader is < 0 or > 1 || !readers.Add(tape.Reader))
                throw new ArgumentException("Paper readers must be unique and within 0..1.");
            if (string.IsNullOrWhiteSpace(tape.File))
                throw new ArgumentException("A paper tape requires a file.");
            string tapePath = Path.GetFullPath(tape.File, directory);
            if (RepositoryPaths.TryRoot is not null && !RepositoryPaths.IsInsideRepository(tapePath))
                throw new ArgumentException("Paper tape files must stay inside the repository.");
            var bytes = File.ReadAllBytes(tapePath);
            if (!string.IsNullOrWhiteSpace(tape.Sha256))
            {
                if (tape.Sha256.Length != 64 || !tape.Sha256.All(Uri.IsHexDigit))
                    throw new ArgumentException("Paper tape SHA256 must be a 64-digit hexadecimal string.");
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(tape.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Paper tape SHA256 mismatch.");
            }
            result.Add((tape.Reader, new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF')));
        }
        return result;
    }

    private List<ResolvedMedia> ResolveMedia(string directory)
    {
        var result = new List<ResolvedMedia>();
        var roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unitFiles = new Dictionary<(string Kind, int Unit), string>();
        foreach (var media in Media)
        {
            if (media is null || string.IsNullOrWhiteSpace(media.Role))
                throw new ArgumentException("Every media entry requires a role.");
            if (!roles.Add(media.Role))
                throw new ArgumentException($"Duplicate media role '{media.Role}'.");
            string kind = (media.Kind ?? "").Trim().ToLowerInvariant();
            if (kind == "vu") kind = "card";
            if (kind is not ("disk" or "drum" or "tape" or "card"))
                throw new ArgumentException("Media kind must be 'disk', 'drum', 'tape', 'card' or 'vu'.");
            string pathKey = string.IsNullOrWhiteSpace(media.File) ? "" : Path.GetFullPath(media.File, directory);
            if (unitFiles.TryGetValue((kind, media.Unit), out string? previous) && previous != pathKey)
                throw new ArgumentException(
                    $"Roles for {kind} unit {media.Unit} must reference the same image file.");
            unitFiles[(kind, media.Unit)] = pathKey;
            if (string.IsNullOrWhiteSpace(media.File))
            {
                result.Add(new(media, kind, null, "media file is not specified"));
                continue;
            }
            string fullPath = pathKey;
            if (RepositoryPaths.TryRoot is not null && !RepositoryPaths.IsInsideRepository(fullPath))
            {
                result.Add(new(media, kind, null, $"media file must stay inside the repository: {fullPath}"));
                continue;
            }
            if (!File.Exists(fullPath))
            {
                result.Add(new(media, kind, null, $"media file not found: {fullPath}"));
                continue;
            }
            byte[] bytes = File.ReadAllBytes(fullPath);
            if (!string.IsNullOrWhiteSpace(media.Sha256))
            {
                if (media.Sha256.Length != 64 || !media.Sha256.All(Uri.IsHexDigit))
                    throw new ArgumentException($"Media role '{media.Role}' has an invalid SHA256.");
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(media.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(new(media, kind, null, "media SHA256 mismatch"));
                    continue;
                }
            }
            result.Add(new(media, kind, bytes, null));
        }
        return result;
    }

    private static IReadOnlyList<MachineMediaResolution> AttachResolved(
        SupervisorIoController io, IReadOnlyList<ResolvedMedia> media)
    {
        var result = new List<MachineMediaResolution>();
        var attached = new Dictionary<(string Kind, int Unit), (bool Attached, int Words, string? Reason)>();
        foreach (var entry in media)
        {
            var item = entry.Attachment;
            if (entry.Bytes is null)
            {
                result.Add(new(item.Role, entry.Kind, item.Unit, item.VolumeId, false, entry.Reason, 0));
                continue;
            }
            if (attached.TryGetValue((entry.Kind, item.Unit), out var existing))
            {
                result.Add(new(item.Role, entry.Kind, item.Unit, item.VolumeId,
                    existing.Attached, existing.Reason, existing.Words));
                continue;
            }
            try
            {
                if (entry.Kind == "drum")
                {
                    if (item.Unit is < 0 or > 1)
                        throw new ArgumentOutOfRangeException(nameof(item.Unit),
                            "Native drum controllers are 0 and 1 (033 1/033 2).");
                    io.AttachDrumImage(item.Unit, entry.Bytes, item.ReadOnly, item.AllowUnwritten);
                    int words = io.SnapshotDrum(item.Unit).Length;
                    attached[(entry.Kind, item.Unit)] = (true, words, null);
                    result.Add(new(item.Role, entry.Kind, item.Unit, item.VolumeId, true, null, words));
                }
                else if (entry.Kind == "disk")
                {
                    io.AttachDiskImage(item.Unit, entry.Bytes, item.ReadOnly, item.AllowUnwritten);
                    int words = io.SnapshotDisk(item.Unit).Length;
                    attached[(entry.Kind, item.Unit)] = (true, words, null);
                    result.Add(new(item.Role, entry.Kind, item.Unit, item.VolumeId, true, null, words));
                }
                else if (entry.Kind == "card")
                {
                    if (item.Unit is < 0 or > 1)
                        throw new ArgumentOutOfRangeException(nameof(item.Unit),
                            "Native card readers are 0 and 1 (033 0150/0151).");
                    io.AttachCardDeck(item.Unit, System.Text.Encoding.UTF8.GetString(entry.Bytes));
                    attached[(entry.Kind, item.Unit)] = (true, 0, null);
                    result.Add(new(item.Role, entry.Kind, item.Unit, item.VolumeId, true, null, 0));
                }
                else if (entry.Kind == "tape")
                {
                    if (item.Unit is < 0 or > 31)
                        throw new ArgumentOutOfRangeException(nameof(item.Unit),
                            "Native MG tape units are 0..31 (controller*8+unit).");
                    io.AttachTapeImage(item.Unit, entry.Bytes, item.ReadOnly);
                    attached[(entry.Kind, item.Unit)] = (true, 0, null);
                    result.Add(new(item.Role, entry.Kind, item.Unit, item.VolumeId, true, null, 0));
                }
                else
                {
                    const string reason = "unsupported native media kind";
                    attached[(entry.Kind, item.Unit)] = (false, 0, reason);
                    result.Add(new(item.Role, entry.Kind, item.Unit, item.VolumeId, false, reason, 0));
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                attached[(entry.Kind, item.Unit)] = (false, 0, error.Message);
                result.Add(new(item.Role, entry.Kind, item.Unit, item.VolumeId, false, error.Message, 0));
            }
        }
        return result;
    }

    private sealed record ResolvedMedia(MachineMediaAttachment Attachment, string Kind, byte[]? Bytes, string? Reason);

    private static void ValidateUnits(IEnumerable<int> units, int first, int last)
    {
        var seen = new HashSet<int>();
        foreach (int unit in units)
            if (unit < first || unit > last || !seen.Add(unit))
                throw new ArgumentException("Device units are invalid or duplicated.");
    }

    private static byte[] ReadAsset(string directory, string file, string sha256)
    {
        if (string.IsNullOrWhiteSpace(file) || sha256 is null || sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
            throw new ArgumentException("An attachment requires a file and a 64-digit SHA256.");
        var bytes = System.IO.File.ReadAllBytes(Path.GetFullPath(file, directory));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Attachment SHA256 mismatch.");
        return bytes;
    }
}

public sealed class MachineDiskImage
{
    public int Unit { get; set; }
    public string File { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public bool ReadOnly { get; set; } = true;
}

public sealed class MachineScratchDisk
{
    public int Unit { get; set; }
    public int Volume { get; set; } = 2052;
}

public sealed class MachinePaperTape
{
    public int Reader { get; set; }
    public string File { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

/// <summary>
/// One explicit media attachment. The role is an operator label (for example
/// "dd-drum25", "ms-drum21", "disk3", "job-drum1"); the actual attach uses
/// <see cref="Kind"/>/<see cref="Unit"/>. No filename or directory convention
/// is implied by the runtime.
/// </summary>
public sealed class MachineMediaAttachment
{
    public string Role { get; set; } = "";
    /// <summary>"disk", "drum", "tape" or "card" ("vu").</summary>
    public string Kind { get; set; } = "";
    /// <summary>Native controller/unit: disk 0..15, drum 0..1.</summary>
    public int Unit { get; set; }
    public long VolumeId { get; set; }
    public string File { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public bool ReadOnly { get; set; } = true;
    /// <summary>Accept raw-zero (parity class 0) slots in pristine images.</summary>
    public bool AllowUnwritten { get; set; }
}

/// <summary>Result of one configured media attachment.</summary>
public sealed record MachineMediaResolution(string Role, string Kind, int Unit, long VolumeId,
    bool Attached, string? Reason, int Words);
