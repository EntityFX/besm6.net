using Besm6.Session.Launch;
using Besm6.Session.Resources;

namespace Besm6.Session.Jobs;

/// <summary>
/// Captures prepared content from files staged inside a single session directory.
/// Content IDs are bare staged file names; host paths and traversal are rejected.
/// </summary>
public sealed class StagedFileJobContentSource : IJobContentSource
{
    private readonly string _root;
    private readonly long _maxBytes;

    public StagedFileJobContentSource(string directory, long maxBytes = LaunchQuotas.DefaultMaxJobBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _root = Path.GetFullPath(directory);
        // The host may tighten the per-input limit but must not loosen the design default.
        _maxBytes = Math.Min(maxBytes, LaunchQuotas.DefaultMaxJobBytes);
    }

    /// <summary>Effective per-input byte limit after host tightening and design defaults.</summary>
    public long MaxBytes => _maxBytes;

    public JobContentCaptureResult Capture(string contentId)
    {
        if (string.IsNullOrWhiteSpace(contentId))
            return JobContentCaptureResult.Failed("A content id is required.");
        if (!string.Equals(contentId, Path.GetFileName(contentId), StringComparison.Ordinal) ||
            contentId is "." or "..")
            return JobContentCaptureResult.Failed("Content id must be a staged session file name.");
        string prefix = _root.EndsWith(Path.DirectorySeparatorChar)
            ? _root
            : _root + Path.DirectorySeparatorChar;
        string path = Path.GetFullPath(Path.Combine(_root, contentId));
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return JobContentCaptureResult.Failed("The content is outside the session directory.");
        if (!File.Exists(path))
            return JobContentCaptureResult.Failed("The staged task file does not exist.");
        try
        {
            long length = new FileInfo(path).Length;
            if (length == 0) return JobContentCaptureResult.Failed("The .dub task is empty.");
            if (length > _maxBytes)
                return QuotaFailure(length);
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) return JobContentCaptureResult.Failed("The .dub task is empty.");
            if (bytes.Length > _maxBytes)
                return QuotaFailure(bytes.Length);
            return JobContentCaptureResult.Ok(new JobContentSnapshot(contentId, bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return JobContentCaptureResult.Failed("Cannot read staged task: " + ex.Message);
        }
    }

    private JobContentCaptureResult QuotaFailure(long actual) =>
        JobContentCaptureResult.Failed($"The .dub task exceeds {_maxBytes} bytes.",
            new ResourceQuotaViolation(ResourceQuotaKind.JobBytes, "contentId", _maxBytes, actual));
}
