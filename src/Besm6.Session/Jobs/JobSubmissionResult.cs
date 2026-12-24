namespace Besm6.Session.Jobs;

/// <summary>Result of handing a job to the runtime adapter.</summary>
public sealed record JobSubmissionResult(
    bool Succeeded,
    int? RuntimeJobIndex,
    string? ErrorMessage)
{
    /// <summary>Creates a successful submission bound to the runtime job index.</summary>
    public static JobSubmissionResult Accepted(int runtimeJobIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(runtimeJobIndex);
        return new(true, runtimeJobIndex, null);
    }

    /// <summary>Creates a failed submission with an explanation.</summary>
    public static JobSubmissionResult Failed(string errorMessage) => new(false, null, errorMessage);
}
