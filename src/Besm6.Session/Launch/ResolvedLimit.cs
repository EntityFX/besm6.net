namespace Besm6.Session.Launch;

/// <summary>Concrete limit value with explicit scope and default/zero semantics.</summary>
/// <param name="Kind">Stable limit identity.</param>
/// <param name="Scope">Lifetime/aggregation scope.</param>
/// <param name="RequestedValue">Explicitly requested value; <c>null</c> when the value came from defaults only.</param>
/// <param name="EffectiveValue">Effective value passed to the execution adapter; 0 with <paramref name="IsUnlimited"/> means unlimited.</param>
/// <param name="IsUnlimited">True when the effective value means no bound.</param>
/// <param name="UsesDefault">True when the Runtime/default value is in effect (including native budget 0).</param>
/// <param name="AppliesToPlan">True when this limit applies to the selected execution path.</param>
public sealed record ResolvedLimit(
    LaunchLimitKind Kind,
    LaunchLimitScope Scope,
    long? RequestedValue,
    long EffectiveValue,
    bool IsUnlimited,
    bool UsesDefault,
    bool AppliesToPlan);
