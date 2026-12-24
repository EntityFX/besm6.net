namespace Besm6.Session.Launch;

/// <summary>Origin of a resolved plan value.</summary>
public enum LaunchValueOrigin
{
    ScenarioDefault,
    MachineFile,
    ProfileOverride,
    CallOverride,
    HostPolicy,
    Derived,
}
