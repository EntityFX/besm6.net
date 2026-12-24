using System.Text.Json.Serialization;

namespace Besm6.Session.Jobs;

/// <summary>Stable structured issue codes for queue commands. Decisions use codes, not messages.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<QueueIssueCode>))]
public enum QueueIssueCode
{
    InvalidRequest,
    SessionNotStarted,
    RuntimeFailed,
    SessionClosing,
    SessionClosed,
    CommandConflict,
    DuplicateClientJobId,
    QuotaExceeded,
    ContentUnavailable,
    ContentRejected,
    JobNotFound,
    JobNotPending,
}
