using System.Text.Json.Serialization;

namespace Besm6.Session.Jobs;

/// <summary>Lifecycle state of a job accepted into a session queue.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobStatus>))]
public enum JobStatus
{
    /// <summary>Accepted and waiting; content is fixed and owned by the coordinator.</summary>
    Pending,
    /// <summary>Handed to the runtime; the runtime job state is authoritative from now on.</summary>
    Submitted,
    /// <summary>The runtime reports that the job is executing.</summary>
    Running,
    /// <summary>The job execution ended and final device/output draining is in progress.</summary>
    DrainingOutput,
    /// <summary>The runtime reported successful completion.</summary>
    Succeeded,
    /// <summary>The runtime reported failure.</summary>
    Failed,
    /// <summary>Removed from the pending queue before submission.</summary>
    Cancelled,
    /// <summary>The session stopped or failed with an unconfirmed job outcome.</summary>
    Interrupted,
}
