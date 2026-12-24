namespace Besm6.Session.Jobs;

/// <summary>
/// Runtime adapter that accepts a job on the executor thread. Implementations must not call
/// back into the coordinator and must not touch devices from a pipe/UI thread.
/// </summary>
public interface IJobSubmitter
{
    /// <summary>Submits one job to the runtime and returns its runtime job index or an error.</summary>
    JobSubmissionResult Submit(JobSubmission submission);
}
