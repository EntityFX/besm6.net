namespace Besm6.Session.Launch;

/// <summary>Explicit device-set facts of the resolved machine configuration.</summary>
public sealed record LaunchDeviceConfiguration(
    LaunchDevicePreset Preset,
    bool IncludesMedia,
    bool IncludesCardReader,
    bool IncludesPaperTapeReader,
    bool Drum25,
    bool HasBootImage,
    bool HasReadyMarker,
    bool HasConfiguredJobs);
