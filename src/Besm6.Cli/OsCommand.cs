using System.Text.Json;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;

namespace Besm6.Cli;

/// <summary>
/// Cold-boot a native OS Dubna machine from an explicit machine configuration,
/// reach the operator console and optionally run an attached card job.
/// </summary>
public sealed class OsCommand : ICommand
{
    public string Name => "os";
    public string Description => "Cold-boot native OS Dubna and optionally run an attached card job";
    public string Usage =>
        "besm6 os <machine.json> [--job FILE]... [--execution functional|hardware] [--hardware] [--speed original|max|virtual] [--limit N] [--timer N] [--serial N] " +
        "[--clock-profile book110|toii100] [--device-profile transcript|historical] " +
        "[--drum25] [--printer 0|1|2] [--chunk N] [--no-card] [--printer-out FILE] [--json] [--quiet]";

    public int Execute(string[] args)
    {
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        }
        catch (IOException) { }
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Console.WriteLine($"Usage: {Usage}");
            return args.Length == 0 ? 1 : 0;
        }

        string? configPath = null;
        string? printerOut = null;
        ExecutionSpeed? speed = null;
        MachineExecutionModel executionModel = MachineExecutionModel.Functional;
        long? limit = null;
        ulong? timer = null;
        ulong? serial = null;
        HardwareClockBasis? clockProfile = null;
        NativeOsDeviceTimingPreset? deviceProfile = null;
        long? chunk = null;
        var jobFiles = new List<string>();
        int printers = 1;
        bool drum25 = false;
        bool runCard = true;
        bool json = false;
        bool quiet = false;

        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "--config": configPath = args[++i]; break;
                    case "--job": jobFiles.Add(args[++i]); break;
                    case "--speed":
                        if (!ExecutionSpeedNames.TryParse(args[++i], out var parsedSpeed))
                            throw new ArgumentException("speed must be 'original', 'max' or 'virtual'.");
                        speed = parsedSpeed;
                        break;
                    case "--execution":
                        executionModel = ParseExecution(args[++i]);
                        break;
                    case "--hardware": executionModel = MachineExecutionModel.Hardware; break;
                    case "--limit": limit = long.Parse(args[++i]); break;
                    case "--timer": timer = ulong.Parse(args[++i]); break;
                    case "--serial": serial = ulong.Parse(args[++i]); break;
                    case "--clock-profile": clockProfile = HardwareSupervisorDefaults.ParseClockBasis(args[++i]); break;
                    case "--device-profile": deviceProfile = HardwareSupervisorDefaults.ParseDevicePreset(args[++i]); break;
                    case "--chunk": chunk = long.Parse(args[++i]); break;
                    case "--printer": printers = int.Parse(args[++i]); break;
                    case "--printer-out": printerOut = args[++i]; break;
                    case "--drum25": drum25 = true; break;
                    case "--no-card": runCard = false; break;
                    case "--json": json = true; break;
                    case "--quiet": quiet = true; break;
                    default:
                        if (arg.StartsWith("--", StringComparison.Ordinal))
                            throw new ArgumentException($"Unknown option {arg}.");
                        configPath = arg;
                        break;
                }
            }
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException
                                           or IndexOutOfRangeException)
        {
            Console.Error.WriteLine(error is IndexOutOfRangeException ? $"Usage: {Usage}" : $"Error: {error.Message}");
            return 1;
        }

        if (configPath is null)
        {
            Console.Error.WriteLine($"Usage: {Usage}");
            return 1;
        }

        try
        {
            var configuration = MachineJobConfiguration.Load(configPath);
            bool dispak = string.Equals(configuration.NativeOs, "dispak", StringComparison.OrdinalIgnoreCase);
            var additionalJobs = new List<NativeOsJobInput>();
            if (jobFiles.Count > 0)
            {
                configuration.Devices ??= new();
                if (dispak)
                {
                    configuration.Devices.PaperTapes.RemoveAll(tape => tape.Reader == 0);
                    foreach (string file in jobFiles)
                        additionalJobs.Add(new NativeOsJobInput("paperTape",
                            DispakJobTape.Encode(File.ReadAllText(file)), 0, Path.GetFileName(file)));
                }
                else
                {
                    configuration.Devices.Media.RemoveAll(entry =>
                        string.Equals(entry.Kind, "card", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(entry.Kind, "vu", StringComparison.OrdinalIgnoreCase));
                    foreach (string file in jobFiles)
                        additionalJobs.Add(new NativeOsJobInput("card", File.ReadAllText(file), 0, Path.GetFileName(file)));
                }
            }
            long budget = limit is > 0
                ? limit.Value
                : configuration.InstructionLimit > 0
                    ? configuration.InstructionLimit
                    : NativeOsBootSession.DefaultInstructionBudget;
            var options = new NativeOsBootOptions
            {
                TimerPeriodTicks = timer ?? NativeOsBootSession.DefaultTimerPeriodTicks,
                SerialPeriodTicks = serial ?? NativeOsBootSession.DefaultSerialPeriodTicks,
                Drum25 = drum25,
                PrinterUnits = printers,
                Speed = speed ?? configuration.ParseSpeed(),
                ExecutionModel = executionModel,
                ClockBasis = clockProfile,
                DeviceTimingPreset = deviceProfile,
                InstructionBudget = budget,
                ChunkInstructions = chunk is > 0 ? chunk.Value : 10_000,
                RunCardJob = runCard ? null : false,
                AdditionalJobs = additionalJobs.Count > 0 ? additionalJobs : null,
            };
            var session = NativeOsBootSession.Create(configuration, options);
            string lastProgress = "";
            Action<NativeOsBootProgress> progress = quiet
                ? _ => { }
                : sample =>
                {
                    string key = $"{sample.Phase}/{sample.State}";
                    if (key == lastProgress) return;
                    lastProgress = key;
                    Console.Error.WriteLine(
                        $"[os] {sample.Phase,-11} instr={sample.Instructions,12} {sample.State}");
                };
            var steps = session.Prepare(progress);
            if (!quiet)
                foreach (var step in steps)
                    Console.Error.WriteLine($"[os] {step.Name,-15} stopped={step.Stopped} " +
                        $"instr={step.Instructions,10} K=0{step.K:X} {step.ErrorMessage}".TrimEnd());

            var result = session.RunOperator(budget, progress);
            if (!quiet && result.ErrorMessage is not null)
                Console.Error.WriteLine($"[os] {result}");

            Console.Write(session.ConsoleText);
            if (!session.ConsoleText.EndsWith('\n')) Console.WriteLine();

            if (printerOut is not null)
                File.WriteAllText(printerOut, string.Join(Environment.NewLine, session.PrinterLines));
            if (!quiet && printerOut is null)
                foreach (string line in session.PrinterLines) Console.Write(line);

            if (json)
            {
                var report = new
                {
                    mode = "native-os-dubna",
                    config = Path.GetFullPath(configPath),
                    phase = session.Phase.ToString(),
                    plannerReached = session.PlannerReached,
                    cardJobRequested = session.RunCardJob,
                    cardJobStarted = session.CardJobStarted,
                    cardJobCompleted = session.CardJobCompleted,
                    jobCount = session.Jobs.Count,
                    completedJobs = session.Jobs.Count(job => job.Completed),
                    jobs = session.Jobs,
                    drumsAttached = session.DrumsAttached,
                    disksAttached = session.DisksAttached,
                    media = session.MediaResolutions,
                    steps,
                    instructions = session.Instructions,
                    speed = options.Speed.ToString(),
                    executionModel = options.ExecutionModel.ToString(),
                    clockProfile = session.ClockBasis.ToString(),
                    deviceProfile = session.DeviceTimingPreset.ToString(),
                    timerPeriodTicks = options.TimerPeriodTicks,
                    serialPeriodTicks = options.SerialPeriodTicks,
                    console = session.ConsoleText,
                    printerLines = session.PrinterLines,
                    result = result.ToString(),
                };
                Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            }

            if (result.ErrorMessage is not null || session.Phase == NativeOsBootPhase.Failed) return 1;
            if (!session.PlannerReached) return 2;
            if (!session.AllJobsCompleted) return 3;
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Error: {error.Message}");
            return 1;
        }
    }

    private static MachineExecutionModel ParseExecution(string value) => value switch
    {
        "functional" => MachineExecutionModel.Functional,
        "hardware" => MachineExecutionModel.Hardware,
        _ => throw new ArgumentException("execution model must be 'functional' or 'hardware'.")
    };
}
