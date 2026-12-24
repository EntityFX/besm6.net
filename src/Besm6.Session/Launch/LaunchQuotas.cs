namespace Besm6.Session.Launch;

/// <summary>Design defaults for queue/resource quotas before host tightening.</summary>
public static class LaunchQuotas
{
    public const int DefaultMaxPendingJobs = 100;
    public const long DefaultMaxJobBytes = 10_000_000;
    public const long DefaultMaxStagedInputBytesPerSession = 100_000_000;
}
