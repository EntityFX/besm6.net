namespace Besm6.Session.Launch;

/// <summary>Identifies a request produced by the legacy compatibility adapter (never set for new callers).</summary>
public enum LaunchLegacySource
{
    /// <summary>Legacy profile ID or profile JSON (TUI/Web profile defaults).</summary>
    LegacyProfile,
    /// <summary>Legacy WebJobPreset / JobOptions import.</summary>
    LegacyWebJob,
    /// <summary>Legacy CLI `run` options and besm6.json defaults.</summary>
    LegacyCliRun,
    /// <summary>Legacy CLI `machine` command options.</summary>
    LegacyCliMachine,
    /// <summary>Legacy CLI `os` command options.</summary>
    LegacyCliOs,
}
