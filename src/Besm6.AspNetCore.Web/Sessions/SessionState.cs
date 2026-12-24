using Besm6.AspNetCore.Web.Hosting;
using Besm6.Session.Protocol;

namespace Besm6.AspNetCore.Web.Sessions;

/// <summary>Live worker-session state tracked on the trusted server side.</summary>
public sealed class SessionState
{
    private volatile string _state = "Idle";
    private volatile bool _nativeOs;

    public SessionState(string id, string directory, WorkerProcessHost worker)
    {
        Id = id;
        Directory = directory;
        Worker = worker;
    }

    public string Id { get; }
    public string Directory { get; }
    public WorkerProcessHost Worker { get; }

    public bool NativeOsRunning => _nativeOs;
    public string State => _state;

    /// <summary>The native OS machine exists and can accept queued .dub tasks.</summary>
    public bool CanQueueLive =>
        _nativeOs && _state is "Loading" or "Running" or "Paused" or "WaitingInput" or "Completed";

    /// <summary>Observe worker events on the server before forwarding them to the browser.</summary>
    public void Observe(WorkerEvent value)
    {
        if (value.Type == "state" && value.Data is StateData state)
        {
            _state = state.Status;
        }
        else if (value.Type == "peripherals" && value.Data is PeripheralProfileData profile)
        {
            _nativeOs = profile.Profile is "os-boot" or "native-boot";
        }
        else if (value.Type == "reset")
        {
            _state = "Idle";
            _nativeOs = false;
        }
    }
}
