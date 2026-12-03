using System.Security.Cryptography;
using System.Text.Json;
using KioskClinicaPC.Core.Sync;
using KioskClinicaPC.Equipment;

namespace Kiosk.SetupHelper;

internal sealed class PackManifestException(string reason, string message, int? httpStatus = null) : IOException(message)
{
    public string Reason { get; } = reason;
    public int? HttpStatus { get; } = httpStatus;
}

internal sealed class PackManifestEvidence
{
    private readonly Dictionary<(string Id, string Version), PackManifest> _manifests = [];
    private readonly PackManifestSnapshot? _snapshot;
    private readonly PackManifestException? _failure;
    private readonly TimeProvider _clock;

    private PackManifestEvidence(PackManifestSnapshot? snapshot, PackManifestException? failure, TimeProvider clock)
    {
        (_snapshot, _failure, _clock) = (snapshot, failure, clock);
        foreach (var manifest in snapshot?.Manifests ?? [])
            if (!_manifests.TryAdd((manifest.WingetId.ToUpperInvariant(), manifest.Version), manifest))
                throw new InvalidDataException("Copia con versiones de manifiesto duplicadas.");
    }

    public static PackManifestEvidence Load(PackWorkerStart start, string directory, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        if (start.ManifestTransfer?.Sha256 is not { } expected)
        {
            int? status = start.ManifestTransfer?.HttpStatus;
            return new(null, new("ManifestVpsUnavailable", status is null ? "No se pudo obtener la copia de manifiestos de la VPS."
                : $"La VPS no entregó la copia de manifiestos (HTTP {status}).", status), clock);
        }
        try
        {
            string path = Path.Combine(directory, PackManifestTransfer.FileName);
            SetupComponentCache.SafePath(path);
            using var content = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (content.Length > PackManifestLimits.MaximumBytes) throw new InvalidDataException();
            var bytes = new byte[(int)content.Length];
            content.ReadExactly(bytes);
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            var snapshot = JsonSerializer.Deserialize<PackManifestSnapshot>(bytes, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var allowed = start.Snapshot.Applications.Select(x => x.WingetId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (snapshot is null || snapshot.Revision != start.Snapshot.Revision || !Enum.IsDefined(snapshot.Availability) ||
                snapshot.Manifests is null || snapshot.Manifests.Count > PackManifestLimits.MaximumManifests ||
                snapshot.Availability != PackManifestAvailability.Current && snapshot.Manifests.Count != 0 ||
                snapshot.Manifests.Any(x => x is null || string.IsNullOrEmpty(x.WingetId) ||
                    string.IsNullOrEmpty(x.Yaml) || string.IsNullOrEmpty(x.Version)) ||
                (snapshot.IncludesDependencies
                    ? PackManifestSelection.Reachable(snapshot.Manifests, allowed).Count != snapshot.Manifests.Count
                    : snapshot.Manifests.Any(x => !allowed.Contains(x.WingetId))))
                throw new InvalidDataException();
            return new(snapshot, null, clock);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or YamlDotNet.Core.YamlException)
        {
            return new(null, new("ManifestSnapshotInvalid", "La copia protegida de manifiestos no coincide con esta ejecución o no se puede leer."), clock);
        }
    }

    public void RequireCurrent()
    {
        if (_failure is not null) throw _failure;
        if (_snapshot?.SyncedAtUtc is not { } syncedAt || _snapshot.Availability == PackManifestAvailability.Missing)
            throw Missing();
        if (_snapshot.Availability == PackManifestAvailability.Expired || _clock.GetUtcNow() - syncedAt >= PackManifestLimits.MaximumAge)
            throw new PackManifestException("ManifestExpired", "La última copia de manifiestos de la VPS ha caducado (72 horas).");
    }

    public static PackManifestException Missing() => new("ManifestMissing", "La VPS todavía no tiene un manifiesto vigente para una versión disponible de esta aplicación.");
    public string? Find(string id, string version)
    {
        RequireCurrent();
        return _manifests.GetValueOrDefault((id.ToUpperInvariant(), version))?.Yaml;
    }

    public (PackVersionCandidate Selected, string? FallbackReason) Select(string id, IReadOnlyList<PackVersionCandidate> ordered,
        Func<PackVersionCandidate, string, bool> compatible, CancellationToken ct)
    {
        RequireCurrent();
        string? firstRejection = null;
        bool anyManifest = false;
        foreach (var candidate in ordered)
        {
            ct.ThrowIfCancellationRequested();
            string? yaml = Find(id, candidate.Version);
            if (yaml is not null)
            {
                anyManifest = true;
                if (compatible(candidate, yaml)) return (candidate, firstRejection);
            }
            firstRejection ??= yaml is null ? "ManifestMissing" : "ManifestIncompatible";
        }
        throw anyManifest
            ? new PackManifestException("ManifestIncompatible", "Ninguna versión con manifiesto vigente admite instalación silenciosa para todo el equipo.")
            : Missing();
    }
}
