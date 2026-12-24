namespace Besm6.Session.Launch;

/// <summary>Immediate action of a launch session.</summary>
public enum LaunchAction
{
    /// <summary>Run a program or standalone machine configuration.</summary>
    RunProgram,
    /// <summary>Boot a guest OS to its operator/planner prompt.</summary>
    LoadOs,
    /// <summary>Boot a guest OS and execute the pending job queue.</summary>
    LoadOsAndRunQueue,
}
