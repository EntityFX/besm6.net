using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Besm6.Session.Launch;

/// <summary>Versioned profile export/import with strict validation and no host paths or secrets.</summary>
public static class LaunchProfileSerializer
{
    public const int CurrentSchemaVersion = 1;

    private static readonly Regex IdPattern = new("^[a-z][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions ExportOptions = CreateOptions(indented: true, disallowUnknown: false);

    private static readonly JsonSerializerOptions ImportOptions = CreateOptions(indented: false, disallowUnknown: true);

    private static JsonSerializerOptions CreateOptions(bool indented, bool disallowUnknown)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = indented,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            UnmappedMemberHandling = disallowUnknown
                ? JsonUnmappedMemberHandling.Disallow
                : JsonUnmappedMemberHandling.Skip,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    /// <summary>Exports a validated profile document as deterministic JSON.</summary>
    public static string Export(LaunchProfileDocument profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var issues = Validate(profile);
        if (issues.Any(issue => issue.Severity == LaunchIssueSeverity.Error))
            throw new ArgumentException("Profile document is invalid: " +
                string.Join(", ", issues.Select(issue => issue.Code + "@" + issue.Field)), nameof(profile));
        return JsonSerializer.Serialize(profile, ExportOptions);
    }

    /// <summary>Imports JSON with structured validation issues; invalid input does not throw.</summary>
    public static bool TryImport(string json, out LaunchProfileDocument? profile,
        out IReadOnlyList<LaunchIssue> issues)
    {
        var list = new List<LaunchIssue>();
        profile = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            list.Add(LaunchIssue.Create(LaunchIssueCode.ProfileSchemaInvalid,
                LaunchIssueSeverity.Error, "json", ("reason", "empty")));
            issues = list;
            return false;
        }
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            list.Add(LaunchIssue.Create(LaunchIssueCode.ProfileSchemaInvalid,
                LaunchIssueSeverity.Error, "json", ("reason", "invalid-json")));
            issues = list;
            return false;
        }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                list.Add(LaunchIssue.Create(LaunchIssueCode.ProfileSchemaInvalid,
                    LaunchIssueSeverity.Error, "json", ("reason", "not-object")));
                issues = list;
                return false;
            }
            if (!document.RootElement.TryGetProperty("schemaVersion", out JsonElement versionElement) ||
                versionElement.ValueKind != JsonValueKind.Number ||
                !versionElement.TryGetInt32(out int version))
            {
                list.Add(LaunchIssue.Create(LaunchIssueCode.UnsupportedProfileSchemaVersion,
                    LaunchIssueSeverity.Error, "schemaVersion", ("version", "")));
                issues = list;
                return false;
            }
            if (version != CurrentSchemaVersion)
            {
                list.Add(LaunchIssue.Create(LaunchIssueCode.UnsupportedProfileSchemaVersion,
                    LaunchIssueSeverity.Error, "schemaVersion", ("version", version.ToString()),
                    ("supported", CurrentSchemaVersion.ToString())));
                issues = list;
                return false;
            }
        }
        LaunchProfileDocument? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<LaunchProfileDocument>(json, ImportOptions);
        }
        catch (JsonException)
        {
            list.Add(LaunchIssue.Create(LaunchIssueCode.ProfileFieldInvalid,
                LaunchIssueSeverity.Error, "json", ("reason", "invalid-field")));
            issues = list;
            return false;
        }
        if (parsed is null)
        {
            list.Add(LaunchIssue.Create(LaunchIssueCode.ProfileSchemaInvalid,
                LaunchIssueSeverity.Error, "json", ("reason", "null")));
            issues = list;
            return false;
        }
        list.AddRange(Validate(parsed));
        issues = list;
        if (list.Any(issue => issue.Severity == LaunchIssueSeverity.Error)) return false;
        profile = parsed;
        return true;
    }

    /// <summary>Validates a profile document (schema version, stable IDs, enum values, limit bounds, no paths).</summary>
    public static IReadOnlyList<LaunchIssue> Validate(LaunchProfileDocument profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var issues = new List<LaunchIssue>();
        if (profile.SchemaVersion != CurrentSchemaVersion)
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.UnsupportedProfileSchemaVersion,
                LaunchIssueSeverity.Error, "schemaVersion", ("version", profile.SchemaVersion.ToString()),
                ("supported", CurrentSchemaVersion.ToString())));
        }
        if (!IsStableId(profile.Id))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.ProfileFieldInvalid,
                LaunchIssueSeverity.Error, "id", ("value", profile.Id ?? "")));
        }
        if (profile.BasePresetId is not null && !IsStableId(profile.BasePresetId))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.ProfileFieldInvalid,
                LaunchIssueSeverity.Error, "basePresetId", ("value", profile.BasePresetId)));
        }
        if (profile.Label is { } label && (label.Length > 200 || LooksLikeHostPath(label)))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.ProfileFieldInvalid,
                LaunchIssueSeverity.Error, "label"));
        }
        if (!Enum.IsDefined(profile.Scenario))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.ProfileFieldInvalid,
                LaunchIssueSeverity.Error, "scenario", ("value", profile.Scenario.ToString())));
        }
        if (profile.Aliases is { } aliases)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { profile.Id ?? "" };
            foreach (string alias in aliases)
            {
                if (!IsStableId(alias) || !seen.Add(alias))
                {
                    issues.Add(LaunchIssue.Create(LaunchIssueCode.ProfileFieldInvalid,
                        LaunchIssueSeverity.Error, "aliases", ("value", alias ?? "")));
                }
            }
        }
        ValidateOverrides(profile.Overrides ?? new LaunchOverrides(), issues);
        return issues;
    }

    private static void ValidateOverrides(LaunchOverrides overrides, List<LaunchIssue> issues)
    {
        CheckEnum(overrides.MachineConfiguration, "overrides.machineConfiguration", issues);
        CheckEnum(overrides.CpuProfile, "overrides.cpuProfile", issues);
        CheckEnum(overrides.MemoryConfiguration, "overrides.memoryConfiguration", issues);
        CheckEnum(overrides.ExecutionModel, "overrides.executionModel", issues);
        CheckEnum(overrides.Tempo, "overrides.tempo", issues);
        CheckEnum(overrides.WorkMode, "overrides.workMode", issues);
        CheckEnum(overrides.HardwareClockProfile, "overrides.hardwareClockProfile", issues);
        CheckEnum(overrides.NativeOsDeviceProfile, "overrides.nativeOsDeviceProfile", issues);
        CheckLimit(overrides.HostedInstructionLimit, 0, LaunchLimitBounds.MaxHostedInstructionLimit,
            "overrides.hostedInstructionLimit", issues);
        CheckLimit(overrides.NativeInstructionBudget, 0, LaunchLimitBounds.MaxNativeInstructionBudget,
            "overrides.nativeInstructionBudget", issues);
        CheckLimit(overrides.WallClockTimeoutMs, 0, LaunchLimitBounds.MaxWallClockTimeoutMs,
            "overrides.wallClockTimeoutMs", issues);
        CheckLimit(overrides.JobInstructionLimit, 0, LaunchLimitBounds.MaxJobInstructionLimit,
            "overrides.jobInstructionLimit", issues);
        CheckLimit(overrides.OperatorResponseTimeoutInstructions, 1, LaunchLimitBounds.MaxNativeInstructionBudget,
            "overrides.operatorResponseTimeoutInstructions", issues);
        CheckLimit(overrides.OperatorPlannerTimeoutInstructions, 1, LaunchLimitBounds.MaxNativeInstructionBudget,
            "overrides.operatorPlannerTimeoutInstructions", issues);
        CheckLimit(overrides.OperatorCardJobTimeoutInstructions, 1, LaunchLimitBounds.MaxNativeInstructionBudget,
            "overrides.operatorCardJobTimeoutInstructions", issues);
    }

    private static void CheckEnum<TEnum>(TEnum? value, string field, List<LaunchIssue> issues)
        where TEnum : struct, Enum
    {
        if (value is { } typed && !Enum.IsDefined(typed))
            issues.Add(LaunchIssue.Create(LaunchIssueCode.ProfileFieldInvalid,
                LaunchIssueSeverity.Error, field, ("value", typed.ToString())));
    }

    private static void CheckLimit(long? value, long minimum, long maximum, string field,
        List<LaunchIssue> issues)
    {
        if (value is { } number && (number < minimum || number > maximum))
        {
            issues.Add(LaunchIssue.Create(LaunchIssueCode.ProfileFieldInvalid,
                LaunchIssueSeverity.Error, field, ("value", number.ToString()),
                ("minimum", minimum.ToString()), ("maximum", maximum.ToString())));
        }
    }

    private static bool IsStableId(string? value) => !string.IsNullOrEmpty(value) && IdPattern.IsMatch(value);

    private static bool LooksLikeHostPath(string label) =>
        label.StartsWith('/') || label.StartsWith('\\') ||
        label.Contains(":/", StringComparison.Ordinal) ||
        label.Contains(@":\", StringComparison.Ordinal) ||
        label.StartsWith("~", StringComparison.Ordinal);
}
