using System.Text.Json.Serialization;

namespace Besm6.Session.Jobs;

/// <summary>State of queue dispatch. Pausing affects job submission, not CPU execution.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobQueueState>))]
public enum JobQueueState
{
    /// <summary>New jobs are accepted and pending jobs may be submitted to the runtime.</summary>
    Running,
    /// <summary>New jobs are accepted, but pending jobs are not submitted until resumed.</summary>
    Paused,
    /// <summary>The session queue no longer accepts jobs.</summary>
    Closed,
}
