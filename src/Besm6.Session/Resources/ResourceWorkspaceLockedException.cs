namespace Besm6.Session.Resources;

/// <summary>Raised when a persistent session resource workspace is already owned exclusively.</summary>
public sealed class ResourceWorkspaceLockedException : IOException
{
    /// <summary>Creates the exception for an already locked workspace directory.</summary>
    public ResourceWorkspaceLockedException(string workspaceDirectory, string lockPath, Exception innerException)
        : base($"Resource workspace '{workspaceDirectory}' is already in use by another owner.", innerException)
    {
        WorkspaceDirectory = workspaceDirectory;
        LockPath = lockPath;
    }

    /// <summary>Workspace directory that could not be locked.</summary>
    public string WorkspaceDirectory { get; }

    /// <summary>Lock file path used for exclusive ownership.</summary>
    public string LockPath { get; }
}
