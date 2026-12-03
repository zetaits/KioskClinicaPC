using KioskClinicaPC.Core.Sync;
namespace KioskClinicaPC.Equipment;

public static class PackResumePolicy
{
    public static bool IsSameBoot(PackRun run, PackItemResult item) =>
        Math.Abs((DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64) -
            (item.LastAttemptBootTimeUtc ?? run.HostBootTimeUtc)).TotalMinutes) < 1;

    private static bool Uncertain(PackItemResult item) => item.RequiresRebootBeforeRetry ||
        item.State is PackItemState.Installing or PackItemState.VerificationPending;

    public static void CheckAuxiliaryGuard(PackRun? previous)
    {
        if (previous?.AuxiliaryItems.Any(item => Uncertain(item) && IsSameBoot(previous, item)) == true)
            throw new NativeStateException("Hay una instalación anterior de un requisito sin verificar. Reinicia manualmente antes de iniciar otra cola.");
    }

    public static PackRun Create(PackCatalog snapshot, PackRun? previous, bool resume)
    {
        bool SameBoot(PackItemResult item) => IsSameBoot(previous!, item);
        bool Selected(PackItemResult item) => snapshot.Applications.Any(a =>
            StringComparer.OrdinalIgnoreCase.Equals(a.WingetId, item.Application.WingetId));
        CheckAuxiliaryGuard(previous);
        if (previous?.Items.Any(item => Uncertain(item) && SameBoot(item) && !Selected(item)) == true)
            throw new NativeStateException("Hay un instalador anterior sin verificar fuera de esta selección. Reinicia manualmente antes de iniciar otra cola.");
        return new PackRun { CatalogRevision = snapshot.Revision, Definition = snapshot.Definition,
            AuxiliaryItems = previous?.AuxiliaryItems
                .Concat(previous.Items.Where(x => x.WaitingForPrerequisiteReboot && !Selected(x)))
                .Where(SameBoot).Select(x => x.Copy()).ToList() ?? [],
            Items = snapshot.Applications.Select(app =>
        {
            var old = previous?.Items.Concat(previous.AuxiliaryItems)
                .FirstOrDefault(x => StringComparer.OrdinalIgnoreCase.Equals(x.Application.WingetId, app.WingetId));
            bool sameVersion = old?.Application.PinnedVersion == app.PinnedVersion;
            bool keepVerified = snapshot.Definition is not null && resume && old?.Verified == true && !string.IsNullOrWhiteSpace(old.Application.PinnedVersion);
            return new PackItemResult { Application = keepVerified ? app with { PinnedVersion = old!.Application.PinnedVersion } : app with { },
                ResolveLatest = snapshot.Definition is not null && !keepVerified,
                ResolvedChannel = keepVerified ? old!.ResolvedChannel : null,
                ResolutionNote = keepVerified ? old!.ResolutionNote : null,
                InstalledVersion = keepVerified ? old!.InstalledVersion : null,
                NativeInstallSucceeded = old?.NativeInstallSucceeded == true,
                State = keepVerified ? old!.State : resume && sameVersion ? old!.State : PackItemState.Pending,
                RequiresRebootBeforeRetry = old != null && Uncertain(old) && SameBoot(old),
                WaitingForPrerequisiteReboot = old?.WaitingForPrerequisiteReboot == true && SameBoot(old),
                RebootRequired = old != null && SameBoot(old) && old.RebootRequired,
                LastAttemptBootTimeUtc = old?.LastAttemptBootTimeUtc ?? previous?.HostBootTimeUtc };
        }).ToList() };
    }
}
