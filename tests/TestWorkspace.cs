using System;
using System.IO;

internal static class TestWorkspace
{
    private static readonly Lazy<string> s_root = new(FindRoot);

    public static string Root => s_root.Value;

    public static string NewPath(string name) =>
        Path.Combine(Root, "tests-run", "test-temp", name + "-" + Guid.NewGuid().ToString("N"));

    public static string NewDirectory(string name)
    {
        string path = NewPath(name);
        Directory.CreateDirectory(path);
        return path;
    }

    public static string NewFile(string name)
    {
        string path = Path.Combine(Root, "tests-run", "test-temp", name + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Array.Empty<byte>());
        return path;
    }

    private static string FindRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (DirectoryInfo? directory = new(Path.GetFullPath(start)); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "Besm6.sln")))
                    return directory.FullName;
        }
        return Directory.GetCurrentDirectory();
    }
}
