using Besm6.Session.Protocol;

namespace Besm6.AspNetCore.Web.Hosting;

/// <summary>Command sink of a worker process; abstracted so session queue routing is testable.</summary>
public interface IWorkerChannel
{
    Task SendAsync(WorkerCommand command);
}
