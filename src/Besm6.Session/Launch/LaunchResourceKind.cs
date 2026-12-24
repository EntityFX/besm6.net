namespace Besm6.Session.Launch;

/// <summary>Kind of a launch resource reference.</summary>
public enum LaunchResourceKind
{
    /// <summary>Primary program resource for hosted/standalone run.</summary>
    Program,
    /// <summary>Queued job resource for a guest OS queue.</summary>
    Job,
    /// <summary>Machine JSON configuration resource.</summary>
    MachineConfiguration,
    /// <summary>Disk/drum/media image resource.</summary>
    Media,
    /// <summary>Machine boot image resource (for example DISPAK .b6).</summary>
    BootImage,
}
