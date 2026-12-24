using Besm6.Session.Protocol;
using Besm6.AspNetCore.Web.Sessions;
using Microsoft.AspNetCore.SignalR;
using Besm6.Session.Hosting;

namespace Besm6.AspNetCore.Web.Hubs;

public sealed class EmulatorHub(SessionRegistry sessions, ExampleCatalog examples) : Hub
{
    public override async Task OnConnectedAsync()
    {
        var session = await sessions.CreateAsync(Context.ConnectionId);
        await Clients.Caller.SendAsync("sessionReady", session.Id);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await sessions.RemoveAsync(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    public Task Upload(byte[] content, string fileName) => UploadWithModel(content, fileName, null);

    public async Task UploadWithModel(byte[] content, string fileName, string? machineModel)
    {
        if (Path.GetExtension(fileName).ToLowerInvariant() is not (".dub" or ".json"))
            throw new HubException("Select a .dub job or a machine .json configuration.");
        if (content.Length is 0 or > 10_000_000) throw new HubException("File must be between 1 byte and 10 MB.");
        await StoreJobAsync(content, fileName, Path.GetExtension(fileName).Equals(".json", StringComparison.OrdinalIgnoreCase),
            machineModel: machineModel);
    }

    public Task Command(WorkerCommand command)
    {
        if (command.Type == "start")
            command = command with { JobPath = Path.Combine(sessions.Get(Context.ConnectionId).Directory, "job.dub") };
        return sessions.Get(Context.ConnectionId).Worker.SendAsync(command);
    }

    public Task LoadExample(string id) => LoadExampleWithModel(id, null);

    public async Task LoadExampleWithModel(string id, string? machineModel)
    {
        if (!examples.TryGetPath(id, out string path)) throw new HubException("Example not found.");
        await StoreJobAsync(await File.ReadAllBytesAsync(path), id, Path.GetExtension(path) == ".json",
            path, machineModel);
    }

    public Task UploadText(string text) => UploadTextWithModel(text, null);

    public async Task UploadTextWithModel(string text, string? machineModel)
    {
        if (string.IsNullOrWhiteSpace(text) || System.Text.Encoding.UTF8.GetByteCount(text) > 1_000_000)
            throw new HubException("Enter a .dub program or JSON configuration up to 1 MB.");
        bool json = text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[');
        await StoreJobAsync(System.Text.Encoding.UTF8.GetBytes(text), json ? "editor.json" : "editor.dub", json,
            machineModel: machineModel);
    }

    private async Task StoreJobAsync(byte[] content, string name, bool json, string? examplePath = null,
        string? machineModel = null)
    {
        var session = sessions.Get(Context.ConnectionId);
        string? dispakMediaDirectory = ConfiguredDispakMediaDirectory();
        if (json && examplePath is not null)
            content = await WebExampleAssets.StageAsync(content, examplePath, examples.Root, session.Directory,
                dispakMediaDirectory);
        if (!json && machineModel is "os-boot" or "native-boot")
        {
            string machinePath = Path.Combine(session.Directory, "machine.json");
            byte[] machineContent;
            if (File.Exists(machinePath))
                machineContent = await File.ReadAllBytesAsync(machinePath);
            else
            {
                if (!examples.TryGetPath("machines/native-dubna-card.json", out string fallback))
                    throw new HubException("Native OS Dubna machine profile is not available.");
                machineContent = await WebExampleAssets.StageAsync(
                    await File.ReadAllBytesAsync(fallback), fallback, examples.Root, session.Directory,
                    dispakMediaDirectory);
            }
            try
            {
                content = WebExampleAssets.IsDispakConfiguration(machineContent)
                    ? await WebExampleAssets.AttachDispakJobAsync(machineContent, content, session.Directory)
                    : await WebExampleAssets.AttachCardDeckAsync(machineContent, content, session.Directory);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or System.Text.Json.JsonException)
            { throw new HubException(ex.Message); }
            json = true;
        }
        ResolvedWebJob job;
        try { job = WebJobPreset.Resolve(content, json, examples); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
        { throw new HubException("Invalid JSON configuration: " + ex.Message); }
        string jobPath = Path.Combine(session.Directory, "job.dub");
        await File.WriteAllBytesAsync(jobPath, job.Content);
        if (json)
            await File.WriteAllBytesAsync(Path.Combine(session.Directory, "machine.json"), job.Content);
        await Clients.Caller.SendAsync("jobOptions", job.Options);
        await Clients.Caller.SendAsync("uploaded", name);
    }

    private static string? ConfiguredDispakMediaDirectory()
    {
        var config = Besm6.Runtime.Configuration.Config.Load();
        return string.IsNullOrWhiteSpace(config.DispakImages) ? null : config.ResolvePath(config.DispakImages);
    }

    /// <summary>Submit a catalog .dub example to a live native OS session (Dubna or Dispak).</summary>
    public async Task SubmitLiveJob(string exampleId)
    {
        if (!examples.TryGetPath(exampleId, out string path) ||
            !string.Equals(Path.GetExtension(path), ".dub", StringComparison.OrdinalIgnoreCase))
            throw new HubException("Select a .dub example to submit to the loaded OS.");
        byte[] content = await File.ReadAllBytesAsync(path);
        if (content.Length is 0 or > 10_000_000)
            throw new HubException("Select a .dub example up to 10 MB.");
        var session = sessions.Get(Context.ConnectionId);
        string mediaPath = Path.Combine(session.Directory, "media-" + Guid.NewGuid().ToString("N") + ".bin");
        await File.WriteAllBytesAsync(mediaPath, content);
        await session.Worker.SendAsync(new WorkerCommand("submitJob", JobPath: mediaPath,
            Text: Path.GetFileName(path)));
        await Clients.Caller.SendAsync("uploaded", Path.GetFileName(path));
    }

    /// <summary>Append a .dub task to the current native OS (card/paper-tape) job queue.</summary>
    public async Task QueueJob(byte[] content, string fileName, string? selectedProfile)
    {
        if (!string.Equals(Path.GetExtension(fileName), ".dub", StringComparison.OrdinalIgnoreCase))
            throw new HubException("Queue accepts only .dub task files.");
        if (content.Length is 0 or > 10_000_000)
            throw new HubException("File must be between 1 byte and 10 MB.");
        var session = sessions.Get(Context.ConnectionId);
        if (session.CanQueueLive)
        {
            // The same guest OS instance accepts more tasks before boot, while booting,
            // while busy and after the previous queue has drained.
            string mediaPath = Path.Combine(session.Directory, "media-" + Guid.NewGuid().ToString("N") + ".bin");
            await File.WriteAllBytesAsync(mediaPath, content);
            await session.Worker.SendAsync(new WorkerCommand("submitJob", JobPath: mediaPath,
                Text: Path.GetFileName(fileName)));
            await Clients.Caller.SendAsync("jobQueued", Path.GetFileName(fileName));
            return;
        }
        string machinePath = Path.Combine(session.Directory, "machine.json");
        byte[] machineContent;
        if (File.Exists(machinePath))
            machineContent = await File.ReadAllBytesAsync(machinePath);
        else
        {
            string profile = selectedProfile switch
            {
                "dispak" => "machines/native-dispak.json",
                "os-dubna-card" => "machines/native-dubna-card.json",
                _ => "machines/native-dubna-media.json",
            };
            if (!examples.TryGetPath(profile, out string path))
                throw new HubException("Native OS profile is not available.");
            machineContent = await WebExampleAssets.StageAsync(await File.ReadAllBytesAsync(path), path,
                examples.Root, session.Directory, ConfiguredDispakMediaDirectory());
        }
        try
        {
            byte[] merged = WebExampleAssets.IsDispakConfiguration(machineContent)
                ? await WebExampleAssets.AppendDispakJobAsync(machineContent, content, Path.GetFileName(fileName), session.Directory)
                : await WebExampleAssets.AppendCardJobAsync(machineContent, content, Path.GetFileName(fileName), session.Directory);
            await File.WriteAllBytesAsync(machinePath, merged);
            await File.WriteAllBytesAsync(Path.Combine(session.Directory, "job.dub"), merged);
            await Clients.Caller.SendAsync("jobQueued", Path.GetFileName(fileName));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or System.Text.Json.JsonException)
        {
            throw new HubException(ex.Message);
        }
    }

    public async Task UploadMedia(byte[] content, string fileName)
    {
        if (content.Length is 0 or > 8_000_000 || content.Length % 6 != 0)
            throw new HubException("Use a dense image of 48-bit words (6 bytes each), up to 8 MB.");
        string id = Guid.NewGuid().ToString("N");
        var session = sessions.Get(Context.ConnectionId);
        await File.WriteAllBytesAsync(Path.Combine(session.Directory, "media-" + id + ".bin"), content);
        await Clients.Caller.SendAsync("mediaUploaded", new MediaEntry("upload:" + id, Path.GetFileName(fileName), "000000000000", content.Length / 6));
    }
}
