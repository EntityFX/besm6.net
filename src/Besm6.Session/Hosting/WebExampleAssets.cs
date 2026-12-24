using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Devices;
using Besm6.Runtime.Loading;
using Besm6.Session.Launch;
using Besm6.Session.Resources;

namespace Besm6.Session.Hosting;

/// <summary>
/// Stage media files referenced by bundled example configurations into the
/// session directory as ordinary uploaded media. Only files inside this
/// repository are accepted; repository-relative media such as
/// <c>media/os-dubna</c> and <c>media/dispak</c> are copied into the session.
/// </summary>
public static class WebExampleAssets
{
    public static Task<byte[]> StageAsync(byte[] content, string examplePath, string examplesRoot,
        string sessionDirectory, string? dispakMediaDirectory = null) =>
        StageAsync(content, examplePath, examplesRoot, sessionDirectory, dispakMediaDirectory, null,
            CancellationToken.None);

    /// <summary>
    /// Cancellable/progress-reporting overload of <see cref="StageAsync(byte[], string, string, string, string?)"/>.
    /// Large repository media are streamed into session working copies through the resource workspace.
    /// </summary>
    public static async Task<byte[]> StageAsync(byte[] content, string examplePath, string examplesRoot,
        string sessionDirectory, string? dispakMediaDirectory, IProgress<ResourceCopyProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(examplePath);
        ArgumentNullException.ThrowIfNull(examplesRoot);
        ArgumentNullException.ThrowIfNull(sessionDirectory);
        cancellationToken.ThrowIfCancellationRequested();

        string exampleDirectory = Path.GetDirectoryName(Path.GetFullPath(examplePath))
            ?? throw new ArgumentException("Example path has no directory.", nameof(examplePath));
        string text = Encoding.UTF8.GetString(content).TrimStart('\uFEFF');
        JsonNode? rootNode;
        try { rootNode = JsonNode.Parse(text); }
        catch (JsonException) { return content; }
        if (rootNode is not JsonObject document) return content;

        bool dispak = ReadString(document["nativeOs"])?.Trim().ToLowerInvariant() is "dispak" or "os-dispak";
        var staged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var created = new List<string>();
        bool changed = false;

        string? repositoryRoot = RepositoryPaths.TryRoot;
        var workspaceOptions = new SessionResourceWorkspaceOptions
        {
            AllowedSourceRoots = repositoryRoot is null ? null : [repositoryRoot],
            DeleteOwnedResourcesOnDispose = false,
        };
        await using SessionResourceWorkspace workspace = SessionResourceWorkspace.Open(
            sessionDirectory, workspaceOptions);

        async Task<string> StageFileAsync(string fullPath)
        {
            if (staged.TryGetValue(fullPath, out string? existing)) return existing;
            StagedResource resource = await workspace.StageAsync(fullPath, progress: progress,
                cancellationToken: cancellationToken);
            if (!resource.Reused) created.Add(resource.Name);
            staged[fullPath] = resource.Name;
            return resource.Name;
        }

        string? ResolveMediaFile(string file)
        {
            string resolved = Path.GetFullPath(file, exampleDirectory);
            if (File.Exists(resolved) && RepositoryPaths.IsInsideRepository(resolved))
                return resolved;
            if (!dispak) return null;
            string? mediaRoot = NativeDubnaBoot.FindDispakMediaDirectory(dispakMediaDirectory);
            if (mediaRoot is null) return null;
            string candidate = Path.GetFullPath(Path.Combine(mediaRoot, Path.GetFileName(file)));
            return File.Exists(candidate) && RepositoryPaths.IsInsideRepository(candidate) ? candidate : null;
        }

        try
        {
            if (document["devices"] is JsonObject devices && devices["media"] is JsonArray media)
                foreach (JsonNode? node in media)
                {
                    if (node is not JsonObject entry) continue;
                    string? file = ReadString(entry["file"]);
                    if (string.IsNullOrWhiteSpace(file)) continue;
                    // Allow relative paths such as ../decks/hello.dub inside the bundled
                    // examples tree, and trusted DISPAK media resolved by discovery.
                    string? full = ResolveMediaFile(file);
                    if (full is null) continue;
                    entry["file"] = await StageFileAsync(full);
                    changed = true;
                }

            if (document["jobs"] is JsonArray jobs)
                foreach (JsonNode? node in jobs)
                {
                    if (node is not JsonObject entry) continue;
                    string? file = ReadString(entry["file"]);
                    if (string.IsNullOrWhiteSpace(file)) continue;
                    string? full = ResolveMediaFile(file);
                    if (full is null) continue;
                    entry["file"] = await StageFileAsync(full);
                    changed = true;
                }

            if (document["devices"] is JsonObject deviceObject && deviceObject["paperTapes"] is JsonArray paperTapes)
                foreach (JsonNode? node in paperTapes)
                {
                    if (node is not JsonObject entry) continue;
                    string? file = ReadString(entry["file"]);
                    if (string.IsNullOrWhiteSpace(file)) continue;
                    string? full = ResolveMediaFile(file);
                    if (full is null) continue;
                    entry["file"] = await StageFileAsync(full);
                    changed = true;
                }

            if (document["bootImage"] is JsonObject bootImage)
            {
                string? file = ReadString(bootImage["file"]);
                if (!string.IsNullOrWhiteSpace(file))
                {
                    string full = Path.GetFullPath(file, exampleDirectory);
                    if (RepositoryPaths.IsInsideRepository(full) && File.Exists(full))
                    {
                        bootImage["file"] = await StageFileAsync(full);
                        changed = true;
                    }
                }
            }

            if (!changed) return content;
            return Encoding.UTF8.GetBytes(document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            foreach (string name in created)
                await RollbackAsync(workspace, name);
            throw;
        }
    }

    /// <summary>
    /// Attach a textual .dub card deck to a staged native OS Dubna machine
    /// configuration. The deck becomes a session media file and replaces card
    /// media entries so the cold boot card-job path reads the uploaded job.
    /// </summary>
    public static async Task<byte[]> AttachCardDeckAsync(byte[] machineContent, byte[] deckContent,
        string sessionDirectory)
    {
        ArgumentNullException.ThrowIfNull(machineContent);
        ArgumentNullException.ThrowIfNull(deckContent);
        ArgumentNullException.ThrowIfNull(sessionDirectory);
        if (deckContent.Length is 0 or > 10_000_000)
            throw new ArgumentException("Card deck must be between 1 byte and 10 MB.", nameof(deckContent));
        string? deckError = NativeCardDeckText.ValidateDeck(
            Encoding.UTF8.GetString(deckContent).TrimStart('\uFEFF'));
        if (deckError is not null)
            throw new ArgumentException("Card deck cannot be punched for OS Dubna: " + deckError, nameof(deckContent));

        string text = Encoding.UTF8.GetString(machineContent).TrimStart('\uFEFF');
        JsonNode? rootNode;
        try { rootNode = JsonNode.Parse(text); }
        catch (JsonException ex)
        {
            throw new ArgumentException("Native OS machine configuration is invalid JSON: " + ex.Message,
                nameof(machineContent), ex);
        }
        if (rootNode is not JsonObject document)
            throw new ArgumentException("Native OS machine configuration must be a JSON object.",
                nameof(machineContent));

        string? nativeOs = ReadString(document["nativeOs"])?.Trim().ToLowerInvariant();
        if (nativeOs is "dispak" or "os-dispak")
            throw new ArgumentException(
                "DISPAK cold boot does not support card deck jobs; select an OS Dubna profile or use a machine JSON.");
        if (nativeOs is not ("dubna" or "os" or "os-dubna"))
            throw new ArgumentException(
                "Native OS card job requires a machine configuration with nativeOs: \"dubna\".");

        await using SessionResourceWorkspace workspace = OpenSessionWorkspace(sessionDirectory);
        StagedResource staged = await workspace.StageBytesAsync(deckContent, "card-deck");
        string mediaName = staged.Name;
        try
        {
            if (document["devices"] is not JsonObject devices)
            {
                devices = new JsonObject();
                document["devices"] = devices;
            }
            if (devices["media"] is not JsonArray media)
            {
                media = new JsonArray();
                devices["media"] = media;
            }

            string role = "job-card";
            int unit = 0;
            long volumeId = 0;
            bool captured = false;
            for (int index = media.Count - 1; index >= 0; index--)
            {
                if (media[index] is not JsonObject entry || !IsCard(entry)) continue;
                if (!captured)
                {
                    if (ReadString(entry["role"]) is { Length: > 0 } existingRole) role = existingRole;
                    if (TryGetInteger(entry["unit"], out long existingUnit) && existingUnit is >= 0 and <= 1)
                        unit = (int)existingUnit;
                    if (TryGetInteger(entry["volumeId"], out long existingVolume) ||
                        TryGetInteger(entry["volume"], out existingVolume))
                        volumeId = existingVolume;
                    captured = true;
                }
                media.RemoveAt(index);
            }
            media.Add(new JsonObject
            {
                ["role"] = role,
                ["kind"] = "card",
                ["unit"] = unit,
                ["volumeId"] = volumeId,
                ["file"] = mediaName,
                ["sha256"] = "",
                ["readOnly"] = true,
                ["allowUnwritten"] = true,
            });
            // A new primary upload starts a fresh queue; extra jobs are added by AppendCardJobAsync.
            document.Remove("jobs");

            return Encoding.UTF8.GetBytes(document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            await RollbackAsync(workspace, mediaName);
            throw;
        }
    }

    /// <summary>True when the staged machine configuration describes a DISPAK
    /// cold boot and therefore takes paper-tape jobs instead of card decks.</summary>
    public static bool IsDispakConfiguration(byte[] machineContent)
    {
        ArgumentNullException.ThrowIfNull(machineContent);
        string text = Encoding.UTF8.GetString(machineContent).TrimStart('\uFEFF');
        JsonNode? rootNode;
        try { rootNode = JsonNode.Parse(text); }
        catch (JsonException) { return false; }
        return rootNode is JsonObject document &&
            ReadString(document["nativeOs"])?.Trim().ToLowerInvariant() is "dispak" or "os-dispak";
    }

    /// <summary>
    /// Attach a textual .dub job to a staged native DISPAK configuration. The
    /// deck is wrapped in the DISPAK paper-tape envelope, written as a session
    /// media file, and installed as reader 0 in devices.paperTapes.
    /// </summary>
    public static async Task<byte[]> AttachDispakJobAsync(byte[] machineContent, byte[] jobContent,
        string sessionDirectory)
    {
        ArgumentNullException.ThrowIfNull(machineContent);
        ArgumentNullException.ThrowIfNull(jobContent);
        ArgumentNullException.ThrowIfNull(sessionDirectory);
        if (jobContent.Length is 0 or > 10_000_000)
            throw new ArgumentException("DISPAK job must be between 1 byte and 10 MB.", nameof(jobContent));

        string text = Encoding.UTF8.GetString(machineContent).TrimStart('\uFEFF');
        JsonNode? rootNode;
        try { rootNode = JsonNode.Parse(text); }
        catch (JsonException ex)
        {
            throw new ArgumentException("Native OS machine configuration is invalid JSON: " + ex.Message,
                nameof(machineContent), ex);
        }
        if (rootNode is not JsonObject document)
            throw new ArgumentException("Native OS machine configuration must be a JSON object.",
                nameof(machineContent));
        string? nativeOs = ReadString(document["nativeOs"])?.Trim().ToLowerInvariant();
        if (nativeOs is not ("dispak" or "os-dispak"))
            throw new ArgumentException(
                "DISPAK job requires a machine configuration with nativeOs: \"dispak\".");

        string jobText = Encoding.UTF8.GetString(jobContent).TrimStart('\uFEFF');
        string prepared = DispakJobTape.Encode(jobText);
        byte[] bytes = new UTF8Encoding(false).GetBytes(prepared);

        await using SessionResourceWorkspace workspace = OpenSessionWorkspace(sessionDirectory);
        StagedResource staged = await workspace.StageBytesAsync(bytes, "dispak-job");
        string mediaName = staged.Name;
        try
        {
            if (document["devices"] is not JsonObject devices)
            {
                devices = new JsonObject();
                document["devices"] = devices;
            }
            if (devices["paperTapes"] is not JsonArray tapes)
            {
                tapes = new JsonArray();
                devices["paperTapes"] = tapes;
            }
            for (int index = tapes.Count - 1; index >= 0; index--)
            {
                if (tapes[index] is not JsonObject entry) continue;
                if (!TryGetInteger(entry["reader"], out long reader) || reader == 0)
                    tapes.RemoveAt(index);
            }
            tapes.Add(new JsonObject
            {
                ["reader"] = 0,
                ["file"] = mediaName,
                ["sha256"] = staged.Sha256,
            });
            document.Remove("jobs");

            return Encoding.UTF8.GetBytes(document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            await RollbackAsync(workspace, mediaName);
            throw;
        }
    }

    /// <summary>Append one text .dub card deck to a native OS Dubna job queue.</summary>
    public static async Task<byte[]> AppendCardJobAsync(byte[] machineContent, byte[] deckContent,
        string jobName, string sessionDirectory)
    {
        ArgumentNullException.ThrowIfNull(machineContent);
        ArgumentNullException.ThrowIfNull(deckContent);
        ArgumentNullException.ThrowIfNull(sessionDirectory);
        if (deckContent.Length is 0 or > 10_000_000)
            throw new ArgumentException("Card deck must be between 1 byte and 10 MB.", nameof(deckContent));
        string? deckError = NativeCardDeckText.ValidateDeck(
            Encoding.UTF8.GetString(deckContent).TrimStart('\uFEFF'));
        if (deckError is not null)
            throw new ArgumentException("Card deck cannot be punched for OS Dubna: " + deckError, nameof(deckContent));
        var document = ParseMachine(machineContent, nameof(machineContent));
        string? nativeOs = ReadString(document["nativeOs"])?.Trim().ToLowerInvariant();
        if (nativeOs is "dispak" or "os-dispak")
            throw new ArgumentException("DISPAK cold boot takes paper-tape jobs, not card decks.");
        if (nativeOs is not ("dubna" or "os" or "os-dubna"))
            throw new ArgumentException("Native OS card job requires nativeOs: \"dubna\".");

        await using SessionResourceWorkspace workspace = OpenSessionWorkspace(sessionDirectory);
        StagedResource staged = await workspace.StageBytesAsync(deckContent, "card-job",
            maxBytes: LaunchQuotas.DefaultMaxJobBytes);
        string mediaName = staged.Name;
        try
        {
            AppendJob(document, new JsonObject
            {
                ["kind"] = "card",
                ["unit"] = 0,
                ["file"] = mediaName,
                ["sha256"] = "",
                ["name"] = string.IsNullOrWhiteSpace(jobName) ? mediaName : jobName,
            });
            return Encoding.UTF8.GetBytes(document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            await RollbackAsync(workspace, mediaName);
            throw;
        }
    }

    /// <summary>Append one text .dub job (wrapped in DISPAK tape envelope) to a native DISPAK queue.</summary>
    public static async Task<byte[]> AppendDispakJobAsync(byte[] machineContent, byte[] jobContent,
        string jobName, string sessionDirectory)
    {
        ArgumentNullException.ThrowIfNull(machineContent);
        ArgumentNullException.ThrowIfNull(jobContent);
        ArgumentNullException.ThrowIfNull(sessionDirectory);
        if (jobContent.Length is 0 or > 10_000_000)
            throw new ArgumentException("DISPAK job must be between 1 byte and 10 MB.", nameof(jobContent));
        var document = ParseMachine(machineContent, nameof(machineContent));
        string? nativeOs = ReadString(document["nativeOs"])?.Trim().ToLowerInvariant();
        if (nativeOs is not ("dispak" or "os-dispak"))
            throw new ArgumentException("DISPAK job requires nativeOs: \"dispak\".");
        string jobText = Encoding.UTF8.GetString(jobContent).TrimStart('\uFEFF');
        string prepared = DispakJobTape.Encode(jobText);
        byte[] bytes = new UTF8Encoding(false).GetBytes(prepared);

        await using SessionResourceWorkspace workspace = OpenSessionWorkspace(sessionDirectory);
        StagedResource staged = await workspace.StageBytesAsync(bytes, "dispak-job");
        string mediaName = staged.Name;
        try
        {
            AppendJob(document, new JsonObject
            {
                ["kind"] = "paperTape",
                ["reader"] = 0,
                ["file"] = mediaName,
                ["sha256"] = staged.Sha256,
                ["name"] = string.IsNullOrWhiteSpace(jobName) ? mediaName : jobName,
            });
            return Encoding.UTF8.GetBytes(document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            await RollbackAsync(workspace, mediaName);
            throw;
        }
    }

    private static SessionResourceWorkspace OpenSessionWorkspace(string sessionDirectory) =>
        SessionResourceWorkspace.Open(sessionDirectory, new SessionResourceWorkspaceOptions
        {
            DeleteOwnedResourcesOnDispose = false,
        });

    private static async Task RollbackAsync(SessionResourceWorkspace workspace, string stagedName)
    {
        try
        {
            await workspace.RemoveOwnedAsync(stagedName, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort rollback of an attempt that already failed; preserve the original error.
        }
    }

    private static JsonObject ParseMachine(byte[] machineContent, string parameterName)
    {
        string text = Encoding.UTF8.GetString(machineContent).TrimStart('\uFEFF');
        try
        {
            JsonNode? node = JsonNode.Parse(text);
            return node as JsonObject ?? throw new ArgumentException("Machine configuration must be a JSON object.", parameterName);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("Machine configuration is invalid JSON: " + ex.Message, parameterName, ex);
        }
    }

    private static void AppendJob(JsonObject document, JsonObject job)
    {
        if (document["jobs"] is not JsonArray jobs)
        {
            jobs = new JsonArray();
            document["jobs"] = jobs;
        }
        jobs.Add(job);
    }

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out string? text) ? text : null;

    private static bool TryGetInteger(JsonNode? node, out long value)
    {
        if (node is JsonValue json && json.TryGetValue<long>(out value)) return true;
        if (node is JsonValue jsonInt && jsonInt.TryGetValue<int>(out int intValue))
        {
            value = intValue;
            return true;
        }
        value = 0;
        return false;
    }

    private static bool IsCard(JsonObject entry) =>
        ReadString(entry["kind"])?.Trim().ToLowerInvariant() is "card" or "vu";
}
