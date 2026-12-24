namespace Besm6.Session.Launch;

/// <summary>Typed launch request. Contains only explicit overrides and portable resource references.</summary>
public sealed record LaunchRequest
{
    /// <summary>Selected scenario; <c>null</c> uses a preset scenario or defaults to <see cref="LaunchScenario.HostedDubna"/>.</summary>
    public LaunchScenario? Scenario { get; init; }

    /// <summary>Stable preset/profile ID or alias.</summary>
    public string? PresetId { get; init; }

    /// <summary>Optional preset schema version; when set it must match the resolved preset version.</summary>
    public int? PresetVersion { get; init; }

    /// <summary>Explicitly set call-level overrides.</summary>
    public LaunchOverrides Overrides { get; init; } = new();

    /// <summary>Explicit action; <c>null</c> resolves the scenario default (queue action for OS with jobs).</summary>
    public LaunchAction? Action { get; init; }

    /// <summary>Explicit keep-OS-ready flag; <c>null</c> resolves to <c>false</c> by default.</summary>
    public bool? KeepOsReady { get; init; }

    /// <summary>Ordered input resource references by stable ID (programs, jobs, machine config, media).</summary>
    public IReadOnlyList<LaunchResourceReference> Resources { get; init; } = [];

    /// <summary>Explicit machine JSON parameters, when a machine configuration resource is used.</summary>
    public MachineFileParameters? MachineFile { get; init; }

    /// <summary>Set only by the legacy adapter; enables legacy compatibility rules and warnings.</summary>
    public LaunchLegacySource? LegacySource { get; init; }
}
