using Besm6.Runtime.Configuration;
using Besm6.Runtime.Machine;

namespace Besm6.Session.Launch;

/// <summary>Legacy CLI `machine` command flags applied on top of machine JSON parameters.</summary>
public sealed record LegacyCliMachineOptions(
    MachineExecutionModel? ExecutionModel = null,
    ExecutionSpeed? Speed = null,
    long? Limit = null);
