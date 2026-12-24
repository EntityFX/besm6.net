using System.Globalization;

namespace Besm6.Session.Resources;

/// <summary>
/// Raised by host resource/staging adapters when a quota would be exceeded before any large
/// allocation or write. Derives from <see cref="IOException"/> so existing host adapters that
/// translate I/O failures keep handling it as a rejected staging operation.
/// </summary>
public sealed class ResourceQuotaExceededException : IOException
{
    /// <summary>Creates an exception from a structured quota violation.</summary>
    public ResourceQuotaExceededException(ResourceQuotaViolation violation)
        : base(FormatMessage(violation))
    {
        ArgumentNullException.ThrowIfNull(violation);
        Violation = violation;
    }

    /// <summary>Structured detail of the violated quota.</summary>
    public ResourceQuotaViolation Violation { get; }

    /// <summary>Quota identity.</summary>
    public ResourceQuotaKind Kind => Violation.Kind;

    /// <summary>Affected field name.</summary>
    public string Field => Violation.Field;

    /// <summary>Effective limit in bytes or items.</summary>
    public long Limit => Violation.Limit;

    /// <summary>Actual value that exceeded the limit.</summary>
    public long Actual => Violation.Actual;

    private static string FormatMessage(ResourceQuotaViolation violation)
    {
        ArgumentNullException.ThrowIfNull(violation);
        return string.Create(CultureInfo.InvariantCulture,
            $"Resource quota '{violation.Kind}' exceeded at '{violation.Field}': limit {violation.Limit}, actual {violation.Actual}.");
    }
}
