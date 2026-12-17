using System.Threading;

namespace Besm6.Runtime.Configuration;

/// <summary>
/// Canonical locations for runtime media and generated artifacts. Every path
/// exposed by this type is resolved strictly inside the BESM-6 repository.
/// </summary>
public static class RepositoryPaths
{
    private static readonly Lazy<string?> s_root = new(FindRoot, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string? TryRoot => s_root.Value;

    public static string Root => s_root.Value ??
        throw new InvalidOperationException(
            "The BESM-6 repository root (Besm6.sln with tapes/) was not found above the working or application directory.");

    public static string TapesDirectory => Path.Combine(Root, "tapes");
    public static string MediaDirectory => Path.Combine(Root, "media");
    public static string OsDubnaMediaDirectory => Path.Combine(MediaDirectory, "os-dubna");
    public static string DispakMediaDirectory => Path.Combine(MediaDirectory, "dispak");
    public static string ArtifactsDirectory => Path.Combine(Root, "artifacts");
    public static string TestsRunDirectory => Path.Combine(Root, "tests-run");
    public static string WebSessionsDirectory => Path.Combine(ArtifactsDirectory, "web-sessions");

    public static string ArtifactDirectory(params string[] parts)
    {
        string baseDirectory = s_root.Value is { } root
            ? Path.Combine(root, "artifacts")
            : Path.Combine(AppContext.BaseDirectory, "artifacts");
        string path = Path.GetFullPath(Path.Combine([baseDirectory, .. parts]));
        if (s_root.Value is not null && !IsInside(s_root.Value, path))
            throw new InvalidOperationException($"Artifact path must stay inside the repository: {path}");
        return path;
    }

    public static bool IsInsideRepository(string path)
    {
        string? root = s_root.Value;
        if (root is null) return false;
        return IsInside(root, path);
    }

    public static string EnsureInsideRepository(string path)
    {
        string full = Path.GetFullPath(path);
        if (!IsInside(Root, full))
            throw new InvalidOperationException($"Path must stay inside the repository: {full}");
        return full;
    }

    public static string? RestrictToRepositoryDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        string? root = s_root.Value;
        if (root is null) return null;
        string full = Path.GetFullPath(directory);
        return Directory.Exists(full) && IsInside(root, full) ? full : null;
    }

    private static bool IsInside(string root, string path)
    {
        string normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(full, normalizedRoot, StringComparison.OrdinalIgnoreCase)) return true;
        return full.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            DirectoryInfo? directory;
            try { directory = new DirectoryInfo(Path.GetFullPath(start)); }
            catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
            {
                continue;
            }
            for (int depth = 0; directory is not null && depth < 16; depth++, directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Besm6.sln")) &&
                    Directory.Exists(Path.Combine(directory.FullName, "tapes")))
                    return directory.FullName;
            }
        }
        return null;
    }
}
