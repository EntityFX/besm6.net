using Besm6.Session.Resources;

namespace Besm6.Session.Jobs;

/// <summary>Result of capturing prepared job content.</summary>
public sealed record JobContentCaptureResult(
    bool Succeeded,
    JobContentSnapshot? Content,
    string? ErrorMessage,
    ResourceQuotaViolation? QuotaViolation = null)
{
    /// <summary>Creates a successful capture result.</summary>
    public static JobContentCaptureResult Ok(JobContentSnapshot content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return new(true, content, null);
    }

    /// <summary>Creates a failed capture result with a human-readable reason.</summary>
    public static JobContentCaptureResult Failed(string message, ResourceQuotaViolation? quotaViolation = null) =>
        new(false, null, message, quotaViolation);
}
