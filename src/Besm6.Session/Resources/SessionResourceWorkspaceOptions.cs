using Besm6.Session.Launch;

namespace Besm6.Session.Resources;

/// <summary>
/// Options of a session resource workspace. Non-persistent workspaces delete only the files
/// they created on dispose by default; persistent workspaces are an explicit opt-in, retain
/// their copies and require exclusive ownership of the directory.
/// </summary>
public sealed record SessionResourceWorkspaceOptions
{
    /// <summary>
    /// Maximum total staged bytes retained by the workspace. Hosts may tighten the design
    /// default; values above <see cref="LaunchQuotas.DefaultMaxStagedInputBytesPerSession"/>
    /// are clamped to the design default and can never loosen it.
    /// </summary>
    public long MaxStagedInputBytes { get; init; } = LaunchQuotas.DefaultMaxStagedInputBytesPerSession;

    /// <summary>Explicit opt-in to a persistent workspace with exclusive lock ownership.</summary>
    public bool Persistent { get; init; }

    /// <summary>
    /// Delete resources created by a non-persistent workspace on dispose. Ignored for
    /// persistent workspaces, which retain their copies until an explicit cleanup.
    /// </summary>
    public bool DeleteOwnedResourcesOnDispose { get; init; } = true;

    /// <summary>
    /// Optional allow-list of source directories. When set, only files inside one of these
    /// directories may be staged; the host adapter remains responsible for resolving trusted
    /// sources before calling the workspace.
    /// </summary>
    public IReadOnlyList<string>? AllowedSourceRoots { get; init; }

    /// <summary>Streaming copy buffer size in bytes.</summary>
    public int CopyBufferSize { get; init; } = 81_920;
}
