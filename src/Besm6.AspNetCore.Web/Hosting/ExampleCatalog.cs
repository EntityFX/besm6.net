using Besm6.Runtime.Configuration;

namespace Besm6.AspNetCore.Web.Hosting;

public sealed record ExampleEntry(string Id, string Name, string Group);

public sealed class ExampleCatalog
{
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    public IReadOnlyList<ExampleEntry> Entries { get; }
    public string Root { get; }

    public ExampleCatalog(string? root = null)
    {
        string? repoExamples = RepositoryPaths.TryRoot is { } repositoryRoot
            ? Path.Combine(repositoryRoot, "examples") : null;
        string defaultRoot = repoExamples is not null && Directory.Exists(repoExamples)
            ? repoExamples
            : Path.Combine(AppContext.BaseDirectory, "examples");
        root = Path.GetFullPath(root ?? defaultRoot);
        Root = root;
        var entries = new List<ExampleEntry>();
        if (Directory.Exists(root))
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(file => Path.GetExtension(file) is ".dub" or ".json").OrderBy(x => x, StringComparer.Ordinal))
            {
                if (new FileInfo(file).Length > 10_000_000) continue;
                string id = Path.GetRelativePath(root, file).Replace('\\', '/');
                _files.Add(id, file);
                entries.Add(new(id, Path.GetFileName(file), id.Contains('/') ? id[..id.LastIndexOf('/')] : "Examples"));
            }
        Entries = entries;
    }

    public bool TryGetPath(string id, out string path) => _files.TryGetValue(id, out path!);
}
