namespace Besm6.Session.Resources;

/// <summary>
/// Structured quota rejection detail: quota code, affected field, effective limit and actual value.
/// </summary>
public sealed record ResourceQuotaViolation(
    ResourceQuotaKind Kind,
    string Field,
    long Limit,
    long Actual);
