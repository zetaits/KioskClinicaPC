using Kiosk.SetupHelper;

namespace KioskClinicaPC.Equipment;

public sealed record PackManifest(string WingetId, string Version, string Yaml);
public sealed record PackManifestImport(long Revision, Guid Generation, string Commit, List<PackManifest> Manifests,
    bool IncludesDependencies = false);
public sealed record PackManifestRequest(long Revision, List<string> ApplicationIds, bool IncludeDependencies = false);
public sealed record PackManifestSnapshot(long Revision, string? Commit, DateTimeOffset? SyncedAtUtc,
    PackManifestAvailability Availability, List<PackManifest> Manifests, bool IncludesDependencies = false);
public enum PackManifestAvailability { Missing, Current, Expired }

public static class PackManifestSelection
{
    public static List<PackManifest> Reachable(IEnumerable<PackManifest> manifests, IEnumerable<string> roots)
    {
        var index = manifests.ToLookup(x => x.WingetId, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(roots);
        var result = new List<PackManifest>();
        while (pending.TryDequeue(out var id))
        {
            if (!seen.Add(id)) continue;
            foreach (var manifest in index[id])
            {
                result.Add(manifest);
                foreach (var dependency in ManifestPolicy.ReferencedPackages(manifest.Yaml))
                    pending.Enqueue(dependency);
            }
        }
        return result;
    }
}

public static class PackManifestLimits
{
    public const int MaximumBytes = 24 * 1024 * 1024;
    public const int MaximumYamlBytes = 128 * 1024;
    public const int MaximumManifests = 10000;
    public static readonly TimeSpan WarningAge = TimeSpan.FromHours(3);
    public static readonly TimeSpan MaximumAge = TimeSpan.FromHours(72);
}
