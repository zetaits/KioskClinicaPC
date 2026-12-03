using KioskClinicaPC.Core.Sync;
namespace KioskClinicaPC.Equipment;
public sealed record PackWorkerStart(PackCatalog Snapshot, bool Resume, bool AllowPartial = false,
    PackManifestTransfer? ManifestTransfer = null);

public sealed record PackManifestTransfer(string? Sha256 = null, int? HttpStatus = null)
{
    public const string FileName = "pack-manifests.json";
}
