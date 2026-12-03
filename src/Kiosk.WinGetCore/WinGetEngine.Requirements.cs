using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using KioskClinicaPC.Core.Sync;
using KioskClinicaPC.Equipment;
using Microsoft.Management.Deployment;

namespace Kiosk.SetupHelper;

internal sealed partial class WinGetEngine
{
    private readonly Dictionary<string, CatalogPackage> _requirementPackages = new(StringComparer.OrdinalIgnoreCase);

    private static void ReadRequirements(PackItemResult item, string yaml, PackInstallerTraits traits)
    {
        item.ValidatedInstaller = traits;
        try
        {
            if (!Compatible(yaml, item.Application, traits))
                throw new PackRequirementException("ManifestIncompatible", "El manifiesto no acredita el instalador aplicable.");
            item.Requirements = ManifestPolicy.Requirements(yaml, traits.Architecture, traits.Type, traits.Locale, traits.OuterType);
        }
        catch (PackRequirementException ex) { item.RequirementError = ex; }
        catch (InvalidDataException ex) { item.RequirementError = new("InvalidRequirements", ex.Message); }
    }

    public async Task<PackItemResult> ResolveRequirement(PackRequirement requirement, PackItemResult? selected, string logs,
        CancellationToken ct)
    {
        if (selected is { WaitingForPrerequisiteReboot: true }) return selected;
        if (!_requirementPackages.TryGetValue(requirement.Id, out var package))
        {
            package = await Find(requirement.Id, ct: ct);
            ct.ThrowIfCancellationRequested();
            _requirementPackages.Add(requirement.Id, package);
        }
        string id = "prerequisite-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(package.Id.ToUpperInvariant())))[..24];
        string displayName = package.Id.Equals("Microsoft.VCRedist.2015+.x64", StringComparison.OrdinalIgnoreCase)
            ? "Visual C++ x64" : package.Name;
        var application = new PackApplication(id, package.Id, displayName, requirement.Minimum ?? "");
        string log = Path.Combine(logs, id + ".log");
        if (_manager.GetInstallProgress(package, OfficialSource().Info) is { Status: Windows.Foundation.AsyncStatus.Started })
        {
            var active = new PackItemResult { Application = selected?.Application ?? application };
            active.RequiresRebootBeforeRetry = true;
            active.LastAttemptBootTimeUtc = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
            return active;
        }

        var installed = package.InstalledVersion;
        var evidence = InstalledEvidence(package, requirement.Minimum ?? installed?.Version ?? "");
        RecordEvidence(log, "PrerequisitePreflight", application, evidence);
        if (evidence.Disposition == PackInstalledDisposition.Verified)
            return new() { Application = application, State = PackItemState.AlreadyInstalled, InstalledVersion = evidence.Version };
        if (evidence.Disposition is PackInstalledDisposition.UserScope or PackInstalledDisposition.UnknownScope or PackInstalledDisposition.UnknownVersion)
            throw new PackRequirementException("InstalledRequirementUnverified", "La versión o el ámbito de la instalación existente requieren revisión.");

        var preferred = package.DefaultInstallVersion ??
            throw new PackRequirementException("RequirementIncompatible", "WinGet no ofrece una versión aplicable del requisito.");
        var versions = Candidates(package, preferred.Channel);
        bool MeetsMinimum(PackageVersionId version) =>
            requirement.Minimum is null || Compare(package, version, new(requirement.Minimum, version.Channel)) >= 0;
        if (selected is not null)
        {
            if (selected.State != PackItemState.Pending || selected.RequirementError is { } ||
                !versions.TryGetValue(new(selected.Application.PinnedVersion, selected.ResolvedChannel ?? preferred.Channel), out var target) ||
                !MeetsMinimum(target))
                throw new PackRequirementException("SelectedRequirementIncompatible",
                    $"La versión comprobada en el pack no acredita el requisito {requirement.Id} {requirement.Minimum}.");
            return selected;
        }

        var ordered = PackVersionPolicy.Order(versions.Keys, preferred.Channel, (a, b) => Compare(package, versions[a], b));
        var eligible = ordered.Where(version => MeetsMinimum(versions[version])).ToList();
        if (eligible.Count == 0)
            throw new PackRequirementException("RequirementMinimumUnavailable", $"WinGet no ofrece {requirement.Id} {requirement.Minimum} o superior.");
        if (ManifestEvidence is not { } source)
            throw new PackRequirementException("RequirementManifestMissing", "Falta la copia de manifiestos de la VPS para comprobar el requisito.");
        PackVersionCandidate candidate;
        try { (candidate, _) = source.Select(requirement.Id, eligible, (version, yaml) =>
        {
            var target = application with { PinnedVersion = version.Version };
            try { return Compatible(yaml, target, InstallerTraits(package, Options(package, target, log, version.Channel))); }
            catch (InvalidDataException) { return false; }
        }, ct); }
        catch (PackManifestException ex) { throw new PackRequirementException(ex.Reason, ex.Message); }
        var item = new PackItemResult { Application = application with { PinnedVersion = candidate.Version }, ResolvedChannel = candidate.Channel };
        var options = Options(package, item.Application, log, candidate.Channel);
        ReadRequirements(item, ValidateSnapshot(package, item.Application, options, source), InstallerTraits(package, options));
        return item;
    }

    public void ReportRequirement(PackItemResult requester, PackRequirement requirement, string outcome) =>
        _timings?.Report(new(DateTimeOffset.UtcNow, PackDiagnosticKind.Package, outcome,
            requester.Application.WingetId, PackDiagnosticReport.SafeVersion(requirement.Minimum), Stage: "Prerequisite",
            Dependency: PackDiagnosticReport.SafeVersion(requirement.Id)));

    public async Task<IReadOnlySet<string>> EnabledWindowsFeatures(CancellationToken ct)
    {
        string powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(powerShell)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference = 'Stop'; Get-WindowsOptionalFeature -Online | Where-Object { $_.State -eq 'Enabled' } | ForEach-Object { $_.FeatureName }" })
            start.ArgumentList.Add(arg);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("No se pudo consultar el estado de las características de Windows.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        await stderr;
        if (process.ExitCode != 0) throw new IOException("Windows no pudo comprobar las características instaladas.");
        return (await stdout).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
