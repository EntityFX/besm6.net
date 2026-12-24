using Besm6.Runtime.Configuration;
using Besm6.Session.Hosting;
using Besm6.Session.Launch;

namespace Besm6.Android.Services;

/// <summary>
/// Shared launch planning for the Android app. The app remains a local executor:
/// it resolves presets/capabilities through the common planner and never starts
/// a Web server or a child worker process.
/// </summary>
public static class LaunchPresetService
{
    public static LaunchContext AndroidContext() => new()
    {
        Host = new HostCapabilities(
            Platform: HostPlatform.Android,
            JitAvailable: false,
            DebugAvailable: true,
            HardwareDebugAvailable: false),
    };

    /// <summary>Resolves a catalog preset using Android host capabilities.</summary>
    public static LaunchResolution Resolve(MachineProfileCatalog catalog, string presetId,
        long? instructionLimit = null, bool keepOsReady = false, LaunchContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(presetId);
        LaunchOverrides overrides = new() { Jit = false };
        if (instructionLimit is { } limit)
        {
            overrides = overrides with
            {
                HostedInstructionLimit = limit,
                NativeInstructionBudget = limit,
            };
        }
        LaunchRequest request = LegacyLaunchAdapter.FromProfile(catalog, presetId,
            callOverrides: overrides, keepOsReady: keepOsReady ? true : null);
        return new LaunchPlanner(catalog).Resolve(request, context ?? AndroidContext());
    }

    /// <summary>Validated settings for a host-owned Android preset.</summary>
    public static RunSettings ToRunSettings(LaunchResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        if (!resolution.Succeeded || resolution.Plan is null)
            throw new ArgumentException("The launch plan has unresolved errors.");
        ResolvedLaunchPlan plan = resolution.Plan;
        MachineModel model = plan.Machine.Id switch
        {
            MachineConfigurationId.DubnaBufferedFunctional => MachineModel.DubnaBuffered,
            MachineConfigurationId.SupervisorFunctionalHosted => MachineModel.SupervisorFunctional,
            MachineConfigurationId.SupervisorHardwareClassical or MachineConfigurationId.SupervisorHardwareHosted =>
                MachineModel.SupervisorHardware,
            _ => MachineModel.Dubna,
        };
        return new RunSettings(
            Speed: plan.Tempo,
            InstructionLimit: plan.Limits.HostedInstructionLimit.EffectiveValue,
            WallClockLimitMs: plan.Limits.WallClockTimeoutMs.EffectiveValue,
            Model: model,
            GuestClock: plan.GuestClock,
            CollectStatistics: plan.CollectStatistics,
            DebugMode: plan.WorkMode == LaunchWorkMode.Debug);
    }
}
