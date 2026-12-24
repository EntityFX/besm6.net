using System.Text.Json.Serialization;

namespace Besm6.Session.Sessions;

/// <summary>Outcome of a queue control command (pause, resume, remove pending).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<QueueOperationStatus>))]
public enum QueueOperationStatus
{
    /// <summary>The operation changed queue state.</summary>
    Applied,
    /// <summary>The queue was already in the requested state.</summary>
    Unchanged,
    /// <summary>The operation was refused; the queue state was not changed.</summary>
    Rejected,
}
