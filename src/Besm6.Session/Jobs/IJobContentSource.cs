namespace Besm6.Session.Jobs;

/// <summary>Resolves a prepared content ID to an immutable content snapshot.</summary>
public interface IJobContentSource
{
    /// <summary>Captures content for the given prepared content ID or returns a structured failure.</summary>
    JobContentCaptureResult Capture(string contentId);
}
