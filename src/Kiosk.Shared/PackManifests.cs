namespace KioskClinicaPC.Equipment;

public sealed record PackManifest(string WingetId, string Version, string Yaml);
public sealed record PackManifestImport(long Revision, Guid Generation, string Commit, List<PackManifest> Manifests);
public sealed record PackManifestRequest(long Revision, List<string> ApplicationIds);
public sealed record PackManifestSnapshot(long Revision, string? Commit, DateTimeOffset? SyncedAtUtc,
    PackManifestAvailability Availability, List<PackManifest> Manifests);
public enum PackManifestAvailability { Missing, Current, Expired }

public static class PackManifestLimits
{
    public const int MaximumBytes = 24 * 1024 * 1024;
    public const int MaximumYamlBytes = 128 * 1024;
    public const int MaximumManifests = 10000;
    public static readonly TimeSpan WarningAge = TimeSpan.FromHours(3);
    public static readonly TimeSpan MaximumAge = TimeSpan.FromHours(72);
}
