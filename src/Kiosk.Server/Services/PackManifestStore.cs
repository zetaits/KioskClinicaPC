using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kiosk.SetupHelper;
using KioskClinicaPC.Core.Sync;
using KioskClinicaPC.Equipment;
using YamlDotNet.Core;

namespace Kiosk.Server.Services;

public sealed class ManifestImportConflictException : Exception;

public sealed class PackManifestStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private readonly string _path;
    private readonly TimeProvider _clock;
    private SavedSnapshot? _current;

    private sealed record SavedSnapshot(Guid Generation, PackManifestSnapshot Snapshot);

    public PackManifestStore(string dataDirectory, TimeProvider clock)
    {
        _clock = clock;
        _path = Path.Combine(dataDirectory, "pack-manifests-v1.json");
        if (File.Exists(_path))
            _current = JsonSerializer.Deserialize<SavedSnapshot>(File.ReadAllBytes(_path), Json)
                ?? throw new InvalidDataException("Copia de manifiestos vacía.");
    }

    public (Guid Generation, string? Commit, DateTimeOffset? SyncedAtUtc, PackManifestAvailability Availability,
        HashSet<string> CoveredIds, bool IncludesDependencies) Status()
    {
        lock (_gate)
        {
            var snapshot = _current?.Snapshot;
            return (_current?.Generation ?? Guid.Empty, snapshot?.Commit, snapshot?.SyncedAtUtc,
                Availability(snapshot), snapshot?.Manifests.Select(x => x.WingetId).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase), snapshot?.IncludesDependencies == true);
        }
    }

    public PackManifestSnapshot Select(PackDefinition definition, PackManifestRequest request)
    {
        var ids = request.ApplicationIds;
        if (ids is null || ids.Count is < 1 or > 1000 || ids.Distinct().Count() != ids.Count)
            throw new InvalidDataException("Selección de manifiestos no válida.");
        var wingetIds = definition.Applications.Where(x => ids.Contains(x.Id))
            .Select(x => x.WingetId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wingetIds.Count != ids.Count) throw new InvalidDataException("La selección contiene aplicaciones ajenas al pack.");
        PackManifestSnapshot? snapshot;
        lock (_gate) snapshot = _current?.Snapshot;
        var availability = Availability(snapshot);
        bool include = request.IncludeDependencies && snapshot?.IncludesDependencies == true;
        List<PackManifest> manifests = availability != PackManifestAvailability.Current ? []
            : include ? PackManifestSelection.Reachable(snapshot!.Manifests, wingetIds)
            : snapshot!.Manifests.Where(x => wingetIds.Contains(x.WingetId)).ToList();
        return new(definition.Revision, snapshot?.Commit, snapshot?.SyncedAtUtc, availability, manifests, include);
    }

    public PackManifestSnapshot Import(PackCatalogStore catalog, PackManifestImport import)
    {
        var definition = catalog.Definition();
        if (import.Revision != definition.Revision) throw new SelectionChangedException();
        var ids = definition.Applications.Select(x => x.WingetId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!Regex.IsMatch(import.Commit ?? "", @"\A[0-9a-f]{40}\z") || import.Manifests is null ||
            import.Manifests.Count > PackManifestLimits.MaximumManifests || (ids.Count > 0 && import.Manifests.Count == 0))
            throw new InvalidDataException("Importación de manifiestos incompleta o no válida.");
        var versions = new HashSet<(string Id, string Version)>();
        long yamlBytes = 0;
        foreach (var manifest in import.Manifests)
        {
            if (manifest is null || string.IsNullOrEmpty(manifest.WingetId) || !ManifestPolicy.IsPackageId(manifest.WingetId) ||
                (!import.IncludesDependencies && !ids.Contains(manifest.WingetId)) || string.IsNullOrWhiteSpace(manifest.Version) ||
                manifest.Version.Length > 128 || manifest.Version.Any(char.IsControl) ||
                !versions.Add((manifest.WingetId.ToUpperInvariant(), manifest.Version)) || string.IsNullOrEmpty(manifest.Yaml))
                throw new InvalidDataException("Paquete o versión de manifiesto no válido.");
            int size = Encoding.UTF8.GetByteCount(manifest.Yaml);
            yamlBytes += size;
            if (size > PackManifestLimits.MaximumYamlBytes || yamlBytes > PackManifestLimits.MaximumBytes)
                throw new InvalidDataException("Tamaño de manifiestos fuera de límite.");
            try
            {
                if (!ManifestPolicy.MatchesIdentity(manifest.Yaml, manifest.WingetId, manifest.Version))
                    throw new InvalidDataException("El identificador o la versión no coinciden con el manifiesto YAML.");
            }
            catch (YamlException ex) { throw new InvalidDataException("Manifiesto YAML no válido.", ex); }
        }
        if (import.IncludesDependencies)
        {
            try
            {
                if (PackManifestSelection.Reachable(import.Manifests, ids).Count != import.Manifests.Count)
                    throw new InvalidDataException("La copia contiene paquetes ajenos al pack y a sus requisitos.");
            }
            catch (YamlException ex) { throw new InvalidDataException("Manifiesto YAML no válido.", ex); }
        }

        return catalog.AtRevision(import.Revision, _ =>
        {
            lock (_gate)
            {
                if (import.Generation != (_current?.Generation ?? Guid.Empty)) throw new ManifestImportConflictException();
                if (_current?.Snapshot.IncludesDependencies == true && !import.IncludesDependencies)
                    throw new InvalidDataException("La sincronización debe conservar los manifiestos de requisitos.");
                var snapshot = new PackManifestSnapshot(import.Revision, import.Commit, _clock.GetUtcNow(),
                    PackManifestAvailability.Current, [.. import.Manifests], import.IncludesDependencies);
                var next = new SavedSnapshot(Guid.NewGuid(), snapshot);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Json);
                if (bytes.Length > PackManifestLimits.MaximumBytes)
                    throw new InvalidDataException("Copia de manifiestos demasiado grande.");
                string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(temporary, bytes);
                    File.Move(temporary, _path, overwrite: true);
                }
                finally { File.Delete(temporary); }
                _current = next;
                return snapshot;
            }
        });
    }

    private PackManifestAvailability Availability(PackManifestSnapshot? snapshot) =>
        snapshot?.SyncedAtUtc is not { } syncedAt ? PackManifestAvailability.Missing :
        _clock.GetUtcNow() - syncedAt >= PackManifestLimits.MaximumAge ? PackManifestAvailability.Expired : PackManifestAvailability.Current;
}
