using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Besm6.AspNetCore.Web.Hosting;

/// <summary>
/// Stage media files that live inside the bundled examples tree into the
/// session directory as ordinary uploaded media. Files outside that tree
/// (such as OS images) keep their existing basename discovery behavior.
/// </summary>
public static class WebExampleAssets
{
    public static async Task<byte[]> StageAsync(byte[] content, string examplePath, string examplesRoot, string sessionDirectory)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(examplePath);
        ArgumentNullException.ThrowIfNull(examplesRoot);
        ArgumentNullException.ThrowIfNull(sessionDirectory);

        string root = Path.GetFullPath(examplesRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string exampleDirectory = Path.GetDirectoryName(Path.GetFullPath(examplePath))
            ?? throw new ArgumentException("Example path has no directory.", nameof(examplePath));
        string text = Encoding.UTF8.GetString(content).TrimStart('\uFEFF');
        JsonNode? rootNode;
        try { rootNode = JsonNode.Parse(text); }
        catch (JsonException) { return content; }
        if (rootNode is not JsonObject document ||
            document["devices"] is not JsonObject devices ||
            devices["media"] is not JsonArray media)
            return content;

        // Existing session media are already legal and must not be copied twice.
        var staged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        foreach (JsonNode? node in media)
        {
            if (node is not JsonObject entry || entry["file"] is not JsonValue fileNode ||
                !fileNode.TryGetValue(out string? file) || string.IsNullOrWhiteSpace(file))
                continue;
            // Allow relative paths such as ../decks/hello.dub, but only when
            // the resolved file remains inside the bundled examples directory.
            string full = Path.GetFullPath(file, exampleDirectory);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) continue;
            if (staged.TryGetValue(full, out string? name) is false)
            {
                name = "media-" + Guid.NewGuid().ToString("N") + ".bin";
                await File.WriteAllBytesAsync(Path.Combine(sessionDirectory, name), await File.ReadAllBytesAsync(full));
                staged[full] = name;
            }
            entry["file"] = name;
            changed = true;
        }
        if (!changed) return content;
        return Encoding.UTF8.GetBytes(document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
