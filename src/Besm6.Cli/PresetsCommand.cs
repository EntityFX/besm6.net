using System.Text.Json;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Cli;

/// <summary>Lists built-in launch presets and explains a resolved launch plan without running a machine.</summary>
public sealed class PresetsCommand : ICommand
{
    public string Name => "presets";
    public string Description => "List launch presets or explain a resolved preset plan";
    public string Usage => "besm6 presets list [--json] | besm6 presets explain <preset> [--json]";

    public int Execute(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Console.WriteLine($"Usage: {Usage}");
            return args.Length == 0 ? 1 : 0;
        }
        try
        {
            MachineProfileCatalog catalog = MachineProfileCatalog.Load();
            switch (args[0])
            {
                case "list":
                {
                    bool json = args.Skip(1).Contains("--json");
                    if (json)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            schemaVersion = catalog.SchemaVersion,
                            profiles = catalog.Profiles.Select(profile => new
                            {
                                id = profile.Id,
                                label = profile.Label,
                                shortLabel = profile.ShortLabel,
                                group = profile.Group,
                                scenario = profile.Scenario,
                                environment = profile.Environment,
                                osFamily = profile.OsFamily,
                                executionModel = profile.ExecutionModel,
                                machineModel = profile.MachineModel,
                                speed = profile.Speed,
                                mode = profile.Mode,
                                instructionLimit = profile.InstructionLimit,
                                liveOs = profile.LiveOs,
                                keepOsReady = profile.KeepOsReady,
                                defaultExample = profile.DefaultExample,
                                aliases = profile.Aliases ?? [],
                            }),
                        }, new JsonSerializerOptions { WriteIndented = true }));
                    }
                    else
                    {
                        Console.WriteLine($"Presets (schema {catalog.SchemaVersion}):");
                        foreach (MachineProfile profile in catalog.Profiles)
                        {
                            string aliases = profile.Aliases is { Length: > 0 }
                                ? " aliases=" + string.Join(",", profile.Aliases) : "";
                            Console.WriteLine($"  {profile.Id,-20} {profile.ShortLabel ?? profile.Label} " +
                                $"[{profile.Scenario ?? "legacy"}/{profile.MachineModel}] " +
                                $"speed={profile.Speed} limit={profile.InstructionLimit} " +
                                $"live={(profile.LiveOs || profile.KeepOsReady == true ? "yes" : "no")}{aliases}");
                        }
                    }
                    return 0;
                }
                case "explain":
                {
                    if (args.Length < 2)
                    {
                        Console.Error.WriteLine($"Usage: {Usage}");
                        return 1;
                    }
                    bool json = args.Skip(2).Contains("--json");
                    var planner = new LaunchPlanner(catalog);
                    var request = LegacyLaunchAdapter.FromProfile(catalog, args[1]);
                    if (json) Console.WriteLine(planner.ExplainJson(request));
                    else Console.Write(planner.ExplainText(request));
                    LaunchResolution resolution = planner.Explain(request);
                    foreach (LaunchIssue issue in resolution.Errors)
                        Console.Error.WriteLine($"Error {issue.Code}@{issue.Field}: " +
                            string.Join(", ", (issue.Parameters ?? new Dictionary<string, string>())
                                .Select(pair => pair.Key + "=" + pair.Value)));
                    return resolution.Succeeded ? 0 : 1;
                }
                default:
                    Console.Error.WriteLine($"Usage: {Usage}");
                    return 1;
            }
        }
        catch (Exception error) when (error is IOException or JsonException or ArgumentException)
        {
            Console.Error.WriteLine("Error: " + error.Message);
            return 1;
        }
    }
}
