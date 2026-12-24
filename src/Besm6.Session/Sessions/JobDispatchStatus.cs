using System.Text.Json.Serialization;

namespace Besm6.Session.Sessions;

/// <summary>Outcome of one safe-boundary dispatch attempt.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobDispatchStatus>))]
public enum JobDispatchStatus
{
    /// <summary>Nothing was submitted (paused, closed, active job exists or queue is empty).</summary>
    None,
    /// <summary>One pending job was submitted and bound to its runtime job index.</summary>
    Submitted,
    /// <summary>One pending job was rejected by the runtime adapter and marked failed.</summary>
    Failed,
}
