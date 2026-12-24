namespace FModel.Settings;

/// <summary>Snapshot of the supplemental material export options for one session.</summary>
public sealed record MaterialDependencyOptions(
    bool ExportOriginalAssets = false,
    bool ExportProperties = false,
    bool IncludeParents = true,
    bool IncludeFunctions = true,
    bool IncludeOther = true,
    bool IncludeTextures = true,
    bool PreservePaths = true,
    bool WriteManifest = true,
    bool WriteMissingReport = true)
{
    public bool Enabled => ExportOriginalAssets || ExportProperties;
}
