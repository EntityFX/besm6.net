using Besm6.Runtime.Machine;

namespace Besm6.Session.Launch;

public sealed partial class LaunchPlanner
{
    private static LaunchCapabilities BuildCapabilities(LaunchEffectiveState state, LaunchContext context,
        ResolvedLaunchQuotas quotas)
    {
        HostCapabilities host = context.Host;
        var options = new List<LaunchOptionCapability>();
        bool isOsScenario = state.Scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;
        bool nativePath = state.Machine.Environment == LaunchEnvironment.NativeOsSession;

        LaunchMachineConfiguration? functional = LaunchMachineConfigurations.WithExecutionModel(
            state.Machine, MachineExecutionModel.Functional);
        bool functionalAvailable = state.Machine.ExecutionModel == MachineExecutionModel.Functional ||
            functional is not null;
        options.Add(functionalAvailable
            ? Capability(LaunchOption.FunctionalExecutionModel, true)
            : Capability(LaunchOption.FunctionalExecutionModel, false,
                LaunchIssueCode.IncompatibleConfiguration, "executionModel",
                ("configuration", state.Machine.Id.ToString())));

        LaunchMachineConfiguration? hardware = LaunchMachineConfigurations.WithExecutionModel(
            state.Machine, MachineExecutionModel.Hardware);
        if (state.Machine.ExecutionModel == MachineExecutionModel.Hardware)
        {
            options.Add(Capability(LaunchOption.HardwareExecutionModel, true));
        }
        else if (hardware is null)
        {
            options.Add(Capability(LaunchOption.HardwareExecutionModel, false,
                LaunchIssueCode.IncompatibleConfiguration, "executionModel",
                ("configuration", state.Machine.Id.ToString())));
        }
        else if (hardware.Id == MachineConfigurationId.StandaloneMachineFile &&
                 !hardware.Timing.HasExplicitMachineTiming)
        {
            options.Add(Capability(LaunchOption.HardwareExecutionModel, false,
                LaunchIssueCode.HardwareRequiresTiming, "timing"));
        }
        else
        {
            options.Add(Capability(LaunchOption.HardwareExecutionModel, true));
        }

        if (!host.JitAvailable)
            options.Add(Capability(LaunchOption.Jit, false, LaunchIssueCode.JitUnavailableOnHost, "jit",
                ("platform", host.Platform.ToString())));
        else if (state.WorkMode != LaunchWorkMode.Full)
            options.Add(Capability(LaunchOption.Jit, false, LaunchIssueCode.JitRequiresFullMode, "jit"));
        else
            options.Add(Capability(LaunchOption.Jit, true));

        if (nativePath)
            options.Add(Capability(LaunchOption.DebugMode, false, LaunchIssueCode.DebugUnsupportedForNativeOs,
                "workMode"));
        else if (!host.DebugAvailable)
            options.Add(Capability(LaunchOption.DebugMode, false, LaunchIssueCode.DebugUnavailableOnHost,
                "workMode", ("platform", host.Platform.ToString())));
        else
            options.Add(Capability(LaunchOption.DebugMode, true));

        if (nativePath)
            options.Add(Capability(LaunchOption.HardwareDebugMode, false,
                LaunchIssueCode.DebugUnsupportedForNativeOs, "workMode"));
        else if (!host.DebugAvailable)
            options.Add(Capability(LaunchOption.HardwareDebugMode, false, LaunchIssueCode.DebugUnavailableOnHost,
                "workMode", ("platform", host.Platform.ToString())));
        else if (!host.HardwareDebugAvailable)
            options.Add(Capability(LaunchOption.HardwareDebugMode, false,
                LaunchIssueCode.HardwareDebugUnavailableOnHost, "workMode",
                ("platform", host.Platform.ToString())));
        else
            options.Add(Capability(LaunchOption.HardwareDebugMode, true));

        bool osQueueAvailable = isOsScenario && host.LiveOsQueueAvailable;
        options.Add(isOsScenario
            ? host.LiveOsQueueAvailable
                ? Capability(LaunchOption.KeepOsReady, true)
                : Capability(LaunchOption.KeepOsReady, false, LaunchIssueCode.LiveOsQueueUnavailableOnHost,
                    "keepOsReady", ("platform", host.Platform.ToString()))
            : Capability(LaunchOption.KeepOsReady, false, LaunchIssueCode.OsScenarioRequired, "keepOsReady"));
        options.Add(isOsScenario
            ? host.LiveOsQueueAvailable
                ? Capability(LaunchOption.LiveJobQueue, true)
                : Capability(LaunchOption.LiveJobQueue, false, LaunchIssueCode.LiveOsQueueUnavailableOnHost,
                    "action", ("platform", host.Platform.ToString()))
            : Capability(LaunchOption.LiveJobQueue, false, LaunchIssueCode.OsScenarioRequired, "action"));

        options.Add(nativePath
            ? Capability(LaunchOption.WallClockTimeout, false, LaunchIssueCode.UnsupportedLimitForPath,
                "limits.wallClockTimeoutMs")
            : Capability(LaunchOption.WallClockTimeout, true));
        options.Add(nativePath
            ? Capability(LaunchOption.HostedInstructionLimit, false, LaunchIssueCode.UnsupportedLimitForPath,
                "limits.hostedInstructionLimit")
            : Capability(LaunchOption.HostedInstructionLimit, true));
        options.Add(nativePath
            ? Capability(LaunchOption.NativeInstructionBudget, true)
            : Capability(LaunchOption.NativeInstructionBudget, false, LaunchIssueCode.UnsupportedLimitForPath,
                "limits.nativeInstructionBudget"));

        options.Add(quotas.MaxPendingJobs > 1
            ? Capability(LaunchOption.MultiplePendingJobs, true)
            : Capability(LaunchOption.MultiplePendingJobs, false, LaunchIssueCode.InvalidHostPolicy,
                "quotas.maxPendingJobs", ("limit", quotas.MaxPendingJobs.ToString())));

        foreach (LaunchOption option in new[]
                 {
                     LaunchOption.PreloadJobsBeforeOsBoot,
                     LaunchOption.AddJobsWhileOsBooting,
                     LaunchOption.AddJobsWhileOsBusy,
                     LaunchOption.ReuseOsAfterQueue,
                 })
        {
            options.Add(isOsScenario
                ? host.LiveOsQueueAvailable
                    ? Capability(option, true)
                    : Capability(option, false, LaunchIssueCode.LiveOsQueueUnavailableOnHost, "action",
                        ("platform", host.Platform.ToString()))
                : Capability(option, false, LaunchIssueCode.OsScenarioRequired, "action"));
        }

        var session = new LaunchSessionCapabilities(
            SupportsLiveQueue: osQueueAvailable,
            CanAcceptJobsBeforeBoot: osQueueAvailable,
            CanAcceptJobsWhileBooting: osQueueAvailable,
            CanAcceptJobsWhileBusy: osQueueAvailable,
            CanReuseAfterQueue: osQueueAvailable,
            IsLive: false,
            Revision: 0);
        return new LaunchCapabilities(options, session);
    }

    private static LaunchOptionCapability Capability(LaunchOption option, bool available,
        LaunchIssueCode? reasonCode = null, string? field = null,
        params (string Key, string Value)[] parameters)
    {
        if (parameters.Length == 0) return new LaunchOptionCapability(option, available, reasonCode, field);
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in parameters) map[key] = value;
        return new LaunchOptionCapability(option, available, reasonCode, field, map);
    }
}
