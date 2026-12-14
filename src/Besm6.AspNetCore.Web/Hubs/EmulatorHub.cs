using Besm6.AspNetCore.Web.Protocol;
using Besm6.AspNetCore.Web.Sessions;
using Microsoft.AspNetCore.SignalR;
using Besm6.AspNetCore.Web.Hosting;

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

    public async Task Upload(byte[] content, string fileName)
    {
        if (Path.GetExtension(fileName).ToLowerInvariant() is not (".dub" or ".json"))
            throw new HubException("Select a .dub job or a machine .json configuration.");
        if (content.Length is 0 or > 10_000_000) throw new HubException("File must be between 1 byte and 10 MB.");
        await StoreJobAsync(content, fileName, Path.GetExtension(fileName).Equals(".json", StringComparison.OrdinalIgnoreCase));
    }

    public Task Command(WorkerCommand command)
    {
        if (command.Type == "start")
            command = command with { JobPath = Path.Combine(sessions.Get(Context.ConnectionId).Directory, "job.dub") };
        return sessions.Get(Context.ConnectionId).Worker.SendAsync(command);
    }

    public async Task LoadExample(string id)
    {
        if (!examples.TryGetPath(id, out string path)) throw new HubException("Example not found.");
        await StoreJobAsync(await File.ReadAllBytesAsync(path), id, Path.GetExtension(path) == ".json", path);
    }

    public async Task UploadText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || System.Text.Encoding.UTF8.GetByteCount(text) > 1_000_000)
            throw new HubException("Enter a .dub program or JSON configuration up to 1 MB.");
        bool json = text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[');
        await StoreJobAsync(System.Text.Encoding.UTF8.GetBytes(text), json ? "editor.json" : "editor.dub", json);
    }

    private async Task StoreJobAsync(byte[] content, string name, bool json, string? examplePath = null)
    {
        var session = sessions.Get(Context.ConnectionId);
        if (json && examplePath is not null)
            content = await WebExampleAssets.StageAsync(content, examplePath, examples.Root, session.Directory);
        ResolvedWebJob job;
        try { job = WebJobPreset.Resolve(content, json, examples); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
        { throw new HubException("Invalid JSON configuration: " + ex.Message); }
        await File.WriteAllBytesAsync(Path.Combine(session.Directory, "job.dub"), job.Content);
        await Clients.Caller.SendAsync("jobOptions", job.Options);
        await Clients.Caller.SendAsync("uploaded", name);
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
