using Besm6.Runtime.Configuration;
using Besm6.Session.Hosting;

namespace Besm6.Tui;

/// <summary>Command line entry point for the SharpConsoleUI TUI.</summary>
public static class TuiApplication
{
    public const string HelpText =
        "BESM-6 TUI (SharpConsoleUI) — full console frontend\n" +
        "\n" +
        "Usage: besm6-tui [job-file.dub|json] [options]\n" +
        "\n" +
        "Options:\n" +
        "  --config <path>   Path to besm6.json (default: ./besm6.json)\n" +
        "  --help, -h        Show this help and exit\n" +
        "\n" +
        "Interactive features:\n" +
        "  load <file.dub>   Load a .dub job or machine .json via the Job tab\n" +
        "  Run / Pause / Resume / Step / Stop / Reset execution controls\n" +
        "  profiles: Hosted, Dubna, buffers, Supervisor functional/hardware, Native, OS Dubna, DISPAK\n" +
        "  registers, memory, lamp panel, printers, terminal input, storage/media,\n" +
        "  punch cards, paper tape, card reader, plotter, examples, editor and instruction codec\n" +
        "  F1 help, F5 snapshot, Ctrl+Q quit\n";

    public static int Run(string[] args)
    {
        string? configPath = null;
        string? jobFile = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--help" or "-h")
            {
                Console.Write(HelpText);
                return 0;
            }
            if (arg == "--config")
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("--config requires a path");
                    return 1;
                }
                configPath = args[++i];
                continue;
            }
            if (arg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase))
            {
                configPath = arg.Substring("--config=".Length);
                continue;
            }
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Unknown option: " + arg);
                Console.Error.WriteLine("Run 'besm6-tui --help' for usage.");
                return 1;
            }
            if (jobFile != null)
            {
                Console.Error.WriteLine("Only one job file is allowed");
                return 1;
            }
            jobFile = arg;
        }

        Config config;
        try { config = Config.Load(configPath); }
        catch (Exception ex)
        {
            Console.Error.WriteLine("config error: " + ex.Message);
            return 1;
        }

        MachineProfileCatalog profiles;
        try { profiles = MachineProfileCatalog.Load(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine("profile config error: " + ex.Message);
            return 1;
        }

        var store = new TuiSessionStore();
        var client = new TuiSessionClient(config, store, profiles);
        try
        {
            if (jobFile != null)
            {
                try
                {
                    string defaultProfile = new TuiLaunchScenarioCatalog(profiles).DefaultProfileId;
                    client.UploadFileAsync(jobFile, defaultProfile).GetAwaiter().GetResult();
                }
                catch (Exception ex) { store.MarkError(ex.Message); }
            }
            return new TuiScreen(client, store, profiles).Run();
        }
        finally
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
