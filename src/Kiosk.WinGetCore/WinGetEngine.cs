using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Management.Deployment;
using KioskClinicaPC.Core.Sync;
using KioskClinicaPC.Equipment;

namespace Kiosk.SetupHelper;

internal sealed class WinGetEngine : IPackBackend, IPackDeferredBackend, IPackPrerequisiteBackend
{
    private const string LibreOfficeId = "TheDocumentFoundation.LibreOffice";
    private readonly PackageManager _manager;
    private readonly Action<string>? _phase, _info;
    private static readonly HttpClient ManifestHttp = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly ManifestClient _manifests = new(ManifestHttp);
    internal PackManifestEvidence? ManifestEvidence { get; set; }
    private readonly SetupTimingLog? _timings;
    private bool _latest;
    private PackCatalogSession? _catalogSession;
    public WinGetEngine(Action<string>? phase = null, Action<string>? info = null, SetupTimingLog? timings = null)
    {
        (_phase, _info) = (phase, info);
        _timings = timings;
        _phase?.Invoke("Activating WinGet PackageManager COM API");
        _manager = WinGetActivation.Create<PackageManager>();
        _info?.Invoke("WinGet COM activation completed.");
    }
    public void RequireSupportedRuntime()
    {
        // The version property is available in supported recent clients; older COM interfaces trigger bootstrap.
        if (!Version.TryParse(_manager.Version.TrimStart('v'), out var version) || version < new Version(1, 29, 380))
            throw new System.Runtime.InteropServices.COMException("Se necesita WinGet 1.29.380 o superior.", unchecked((int)0x80004002));
    }
    private PackageCatalogReference OfficialSource()
    {
        _phase?.Invoke("Locating and validating official winget source");
        var source = _manager.GetPackageCatalogByName("winget") ?? throw new IOException("Falta el origen oficial winget.");
        // Do not trust a source merely because it was named winget.
        if (!source.Info.Argument.Equals("https://cdn.winget.microsoft.com/cache", StringComparison.OrdinalIgnoreCase))
            throw new KioskClinicaPC.Equipment.NativeStateException("El origen winget no corresponde al catálogo oficial de Microsoft.");
        source.AcceptSourceAgreements = true;
        return source;
    }
    public async Task PrepareLatest(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _latest = true;
        _catalogSession = new PackCatalogSession(Refresh);
        await _catalogSession.Prepare(ct);
    }
    private Task Refresh(CancellationToken ct) => Measure(SetupPhase.CatalogRefresh, null, () => RefreshCore(ct));
    private async Task RefreshCore(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _phase?.Invoke("Actualizando el catálogo oficial WinGet…");
        var source = OfficialSource();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var operation = source.RefreshPackageCatalogAsync();
        using var registration = timeout.Token.Register(operation.Cancel);
        RefreshPackageCatalogResult result;
        try { result = await operation.AsTask().WaitAsync(timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("El catálogo WinGet no respondió en dos minutos."); }
        if (result.Status != RefreshPackageCatalogStatus.Ok) throw new IOException($"Actualización WinGet fallida ({result.Status}).");
    }
    private async Task<PackageCatalog> Connect(bool installed, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var source = OfficialSource();
        if (installed)
        {
            var options = WinGetActivation.Create<CreateCompositePackageCatalogOptions>();
            options.Catalogs.Add(source);
            options.CompositeSearchBehavior = CompositeSearchBehavior.RemotePackagesFromAllCatalogs;
            source = _manager.CreateCompositePackageCatalog(options);
        }
        _phase?.Invoke("Connecting to official winget source");
        var result = await source.ConnectAsync().AsTask(ct).WaitAsync(ct);
        _info?.Invoke($"Source connection status: {result.Status}.");
        if (result.Status != ConnectResultStatus.Ok) throw new IOException($"WinGet: conexión fallida ({result.Status}).");
        return result.PackageCatalog;
    }
    private async Task<CatalogPackage> Find(string id, bool installed = true, CancellationToken ct = default)
    {
        var catalog = await Connect(installed, ct);
        ct.ThrowIfCancellationRequested();
        var filter = WinGetActivation.Create<PackageMatchFilter>(); filter.Field = PackageMatchField.Id;
        filter.Option = PackageFieldMatchOption.EqualsCaseInsensitive; filter.Value = id;
        var options = WinGetActivation.Create<FindPackagesOptions>(); options.Selectors.Add(filter);
        var result = await catalog.FindPackagesAsync(options).AsTask(ct).WaitAsync(ct);
        if (result.Status != FindPackagesResultStatus.Ok || result.Matches.Count != 1)
            throw new CatalogDriftException($"No se encuentra exactamente {id} en el catálogo oficial WinGet.");
        return result.Matches[0].CatalogPackage;
    }
    private static InstallOptions Options(CatalogPackage package, PackApplication app, string log, string? channel = null)
    {
        // Some WinGet server versions expose IVectorView but not IIterable for this WinRT collection.
        // Indexing uses the stable public API, without depending on the optional iterator interface.
        PackageVersionId? version = null;
        var versions = package.AvailableVersions;
        for (int i = 0; i < versions.Count; i++)
        {
            if (versions[i].Version != app.PinnedVersion || (channel is not null && versions[i].Channel != channel)) continue;
            if (version != null) throw new InvalidDataException("Versión ambigua entre canales del catálogo.");
            version = versions[i];
        }
        if (version == null) throw new CatalogDriftException($"La versión resuelta {app.PinnedVersion} no está disponible en WinGet. Reanuda los pendientes para comprobar las versiones actuales.");
        var options = WinGetActivation.Create<InstallOptions>();
        options.PackageVersionId = version; options.PackageInstallScope = PackageInstallScope.System;
        options.PackageInstallMode = PackageInstallMode.Silent; options.AcceptPackageAgreements = true;
        options.AllowHashMismatch = false; options.SkipDependencies = false; options.Force = false;
        options.LogOutputPath = log; options.CorrelationData = app.Id;
        var info = package.GetPackageVersionInfo(version);
        if (!info.HasApplicableInstaller(options)) throw new InvalidDataException("No hay instalador compatible silencioso para todo el equipo.");
        var installer = info.GetApplicableInstaller(options);
        if (installer.Scope != PackageInstallerScope.System || installer.AuthenticationInfo.AuthenticationType != AuthenticationType.None ||
            installer.InstallerType is PackageInstallerType.MSStore or PackageInstallerType.Portable or PackageInstallerType.Msix)
            throw new InvalidDataException("Instalador por usuario, autenticación interactiva o tipo no admitido.");
        return options;
    }
    private static PackInstalledEvidence InstalledEvidence(CatalogPackage package, string version)
    {
        var installed = package.InstalledVersion;
        return new(installed is not null, installed?.Version,
            installed?.GetMetadata(PackageVersionMetadataField.InstalledScope), installed?.CompareToVersion(version) switch
            { CompareResult.Greater => 1, CompareResult.Equal => 0, CompareResult.Lesser => -1, _ => null });
    }
    private static bool Verified(CatalogPackage package, string version) =>
        InstalledEvidence(package, version).Disposition == PackInstalledDisposition.Verified;
    private void RecordEvidence(string log, string stage, PackApplication app, PackInstalledEvidence evidence)
    {
        if (stage != "before-install")
            _timings?.Report(new(DateTimeOffset.UtcNow, PackDiagnosticKind.Verification, evidence.Disposition.ToString(),
                app.WingetId, PackDiagnosticReport.SafeVersion(app.PinnedVersion), PackDiagnosticReport.SafeVersion(evidence.Version), stage));
        if (string.IsNullOrEmpty(log)) return;
        try
        {
            File.AppendAllText(log + ".verification.jsonl", JsonSerializer.Serialize(new { atUtc = DateTime.UtcNow, stage,
                wingetId = app.WingetId, requiredVersion = app.PinnedVersion, installed = evidence.Installed,
                installedVersion = evidence.Version, installedScope = evidence.ApiScope, versionComparison = evidence.Comparison,
                disposition = evidence.Disposition.ToString() }) + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _info?.Invoke($"Verification diagnostic could not be written: {ex.GetType().Name}; HRESULT {ex.HResult:X8}"); }
    }
    public Task Preflight(PackItemResult item, string log, CancellationToken ct)
        => Measure(SetupPhase.Preflight, item.Application.Id, async () =>
        {
            try { await PreflightCore(item, log, ct); }
            catch (Exception ex)
            {
                ReportFailure("Preflight", ex, item.Application);
                throw;
            }
        }, () => item.State.ToString());
    private async Task PreflightCore(PackItemResult item, string log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Report an existing Windows reboot even if all applications are already installed.
        item.RebootRequired |= WinGetRebootStatus.ReadSystemPending(_info);
        if (_catalogSession is not null) await _catalogSession.Check(() => Check(item, log, ct), ct);
        else await Check(item, log, ct);
    }
    private async Task Check(PackItemResult item, string log, CancellationToken ct)
    {
        var package = await Find(item.Application.WingetId, ct: ct);
        ct.ThrowIfCancellationRequested();
        if (_manager.GetInstallProgress(package, _manager.GetPackageCatalogByName("winget").Info) is { } active && active.Status == Windows.Foundation.AsyncStatus.Started)
        {
            item.RequiresRebootBeforeRetry = true;
            throw new InvalidOperationException("WinGet todavía tiene una instalación activa de esta aplicación. Espera antes de reanudar.");
        }
        if (!item.ResolveLatest && Verified(package, item.Application.PinnedVersion))
        { RecordEvidence(log, "preflight-already-installed", item.Application, InstalledEvidence(package, item.Application.PinnedVersion));
            item.InstalledVersion = package.InstalledVersion.Version; item.State = PackItemState.AlreadyInstalled; item.Message = "Ya instalada y verificada (todo el equipo)."; return; }
        if (_latest)
        {
            if (ManifestEvidence is { } evidenceSource) ResolveSnapshot(package, item, log, evidenceSource, ct);
            else await Resolve(package, item, log, ct);
        }
        var evidence = InstalledEvidence(package, item.Application.PinnedVersion);
        RecordEvidence(log, "preflight", item.Application, evidence);
        // Use the COM API's installed scope (System/User), not the YAML manifest vocabulary.
        switch (evidence.Disposition)
        {
            case PackInstalledDisposition.UserScope:
                throw new InvalidDataException("Ya existe una instalación por usuario; requiere revisión.");
            case PackInstalledDisposition.UnknownScope:
                throw new InvalidDataException("No se puede determinar el ámbito de la instalación existente; requiere revisión.");
            case PackInstalledDisposition.UnknownVersion:
                throw new InvalidDataException("No se puede comparar la versión instalada con la requerida; requiere revisión.");
        }
        if (evidence.Disposition == PackInstalledDisposition.Verified)
        { item.InstalledVersion = package.InstalledVersion.Version; item.State = PackItemState.AlreadyInstalled; item.Message = "Ya instalada (versión igual o superior, todo el equipo)."; return; }
        var options = Options(package, item.Application, log, item.ResolvedChannel);
        var installer = package.GetPackageVersionInfo(options.PackageVersionId).GetApplicableInstaller(options);
        string type = (installer.InstallerType == PackageInstallerType.Zip ? installer.NestedInstallerType : installer.InstallerType).ToString().ToLowerInvariant();
        if (!_latest)
        {
            if (ManifestEvidence is { } evidenceSource) ValidateSnapshot(package, item.Application, options, evidenceSource);
            else await _manifests.Validate(item.Application.WingetId, item.Application.PinnedVersion, installer.Architecture.ToString().ToLowerInvariant(), type, ct);
        }
        ct.ThrowIfCancellationRequested();
        item.State = PackItemState.Pending; item.Message = "Comprobación previa correcta.";
    }

    private void ReportFailure(string stage, Exception error, PackApplication app)
    {
        var entry = PackDiagnosticEvent.Error(stage, error, app.WingetId);
        if (error is PackManifestException manifest)
            entry = entry with { Status = manifest.Reason, HttpStatus = manifest.HttpStatus,
                Resolved = PackDiagnosticReport.SafeVersion(app.PinnedVersion) };
        _timings?.Report(entry);
    }

    private static (string Architecture, string Type) InstallerTraits(CatalogPackage package, InstallOptions options)
    {
        var installer = package.GetPackageVersionInfo(options.PackageVersionId).GetApplicableInstaller(options);
        var type = installer.InstallerType == PackageInstallerType.Zip ? installer.NestedInstallerType : installer.InstallerType;
        return (installer.Architecture.ToString().ToLowerInvariant(), type.ToString().ToLowerInvariant());
    }

    private static bool Compatible(string yaml, PackApplication app, (string Architecture, string Type) traits) =>
        ManifestPolicy.MatchesIdentity(yaml, app.WingetId, app.PinnedVersion) &&
        ManifestPolicy.SupportsSilentMachine(yaml, traits.Architecture, traits.Type);

    private static string ValidateSnapshot(CatalogPackage package, PackApplication app, InstallOptions options, PackManifestEvidence source)
    {
        string yaml = source.Find(app.WingetId, app.PinnedVersion) ?? throw PackManifestEvidence.Missing();
        if (!Compatible(yaml, app, InstallerTraits(package, options)))
            throw new PackManifestException("ManifestIncompatible", "El manifiesto no acredita el instalador silencioso para todo el equipo.");
        return yaml;
    }

    private void ResolveSnapshot(CatalogPackage package, PackItemResult item, string log, PackManifestEvidence source, CancellationToken ct)
    {
        var defaultVersion = package.DefaultInstallVersion ??
            throw new CatalogDriftException("WinGet no ofrece una versión aplicable de esta aplicación.");
        if (Verified(package, defaultVersion.Version))
        {
            item.Application = item.Application with { PinnedVersion = defaultVersion.Version };
            item.ResolvedChannel = defaultVersion.Channel;
            item.ResolveLatest = false;
            return;
        }

        var keys = Candidates(package, defaultVersion.Channel);
        var ordered = PackVersionPolicy.Order(keys.Keys, defaultVersion.Channel, (a, b) => Compare(package, keys[a], b));
        var (selected, reason) = source.Select(item.Application.WingetId, ordered, (candidate, yaml) =>
        {
            var application = item.Application with { PinnedVersion = candidate.Version };
            try
            {
                var options = Options(package, application, log, candidate.Channel);
                return Compatible(yaml, application, InstallerTraits(package, options));
            }
            catch (Exception ex) when (ex is InvalidDataException or YamlDotNet.Core.YamlException) { return false; }
        }, ct);
        item.Application = item.Application with { PinnedVersion = selected.Version };
        item.ResolvedChannel = selected.Channel;
        item.ResolveLatest = false;
        if (reason is null) return;
        string explanation = reason == "ManifestMissing" ? "falta el manifiesto vigente" : "el manifiesto no acredita un instalador compatible";
        item.ResolutionNote = $"Objetivo alternativo {selected.Version}: {explanation} para {ordered[0].Version}.";
        _timings?.Report(new(DateTimeOffset.UtcNow, PackDiagnosticKind.Package, "PreviousVersionSelected",
            item.Application.WingetId, PackDiagnosticReport.SafeVersion(selected.Version), Stage: reason));
    }

    private static int? Compare(CatalogPackage package, PackageVersionId left, PackVersionCandidate right) =>
        package.GetPackageVersionInfo(left).CompareToVersion(right.Version) switch
        { CompareResult.Greater => 1, CompareResult.Equal => 0, CompareResult.Lesser => -1, _ => null };

    private static Dictionary<PackVersionCandidate, PackageVersionId> Candidates(CatalogPackage package, string channel)
    {
        var keys = new Dictionary<PackVersionCandidate, PackageVersionId>();
        var available = package.AvailableVersions;
        for (int i = 0; i < available.Count; i++)
        {
            var key = available[i];
            if (key.Channel != channel) continue;
            if (!keys.TryAdd(new(key.Version, key.Channel), key)) throw new InvalidDataException("Versión ambigua en el catálogo oficial.");
        }
        return keys;
    }
    private async Task Resolve(CatalogPackage package, PackItemResult item, string log, CancellationToken ct)
    {
        var defaultVersion = package.DefaultInstallVersion ?? throw new CatalogDriftException("WinGet no ofrece una versión aplicable de esta aplicación.");
        var keys = Candidates(package, defaultVersion.Channel);
        var selected = await PackVersionPolicy.Select(keys.Keys, defaultVersion.Channel, (a, b) => Compare(package, keys[a], b), async candidate =>
        {
            var application = item.Application with { PinnedVersion = candidate.Version };
            InstallOptions options;
            try { options = Options(package, application, log, candidate.Channel); }
            catch (InvalidDataException) { return false; }
            var installer = package.GetPackageVersionInfo(options.PackageVersionId).GetApplicableInstaller(options);
            var type = (installer.InstallerType == PackageInstallerType.Zip ? installer.NestedInstallerType : installer.InstallerType).ToString().ToLowerInvariant();
            try { await _manifests.Validate(application.WingetId, candidate.Version, installer.Architecture.ToString().ToLowerInvariant(), type, ct); }
            catch (InvalidDataException) { return false; }
            return true;
        }, ct);
        ct.ThrowIfCancellationRequested();
        item.Application = item.Application with { PinnedVersion = selected.Version };
        item.ResolvedChannel = selected.Channel; item.ResolveLatest = false;
    }
    public async Task<PackItemResult> Inspect(string id, string version, CancellationToken ct = default)
    {
        if (version == "latest") version = (await Find(id, ct: ct)).DefaultInstallVersion.Version;
        var item = new PackItemResult { Application = new("inspect", id, id, version) };
        await Preflight(item, "", ct); return item;
    }
    public async Task<object> InspectInstalled(string id, string version, CancellationToken ct = default)
    {
        var package = await Find(id, ct: ct);
        var installed = package.InstalledVersion;
        var native = _manager.GetInstallProgress(package, _manager.GetPackageCatalogByName("winget").Info);
        return new { wingetId = id, requestedVersion = version, installedVersion = installed?.Version,
            installedScope = installed?.GetMetadata(PackageVersionMetadataField.InstalledScope),
            versionComparison = installed?.CompareToVersion(version).ToString(),
            verified = Verified(package, version), nativeInstallActive = native?.Status == Windows.Foundation.AsyncStatus.Started };
    }
    public async Task<PackNativeResult> ExecuteNative(PackItemResult item, string log, Action<PackProgress> progress, CancellationToken ct)
    {
        PackNativeResult? result = null;
        await Measure(SetupPhase.Install, item.Application.Id,
            async () => result = await ExecuteNativeCore(item, log, progress, ct), () => result?.Disposition.ToString() ?? "Uncertain");
        return result!;
    }

    public bool CanPreparePrerequisite(PackItemResult item) =>
        item.Application.WingetId.Equals(LibreOfficeId, StringComparison.OrdinalIgnoreCase);

    public async Task<PackNativeResult> PreparePrerequisite(PackItemResult item, string logs, Action starting, CancellationToken ct)
    {
        PackApplication diagnosticApp = new("visual-cpp-x64", ManifestPolicy.VisualCppX64, "Visual C++ x64", "");
        string log = Path.Combine(logs, diagnosticApp.Id + ".log");
        var application = item.Application;
        bool startingNative = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var package = await Find(application.WingetId, ct: timeout.Token);
            if (Verified(package, application.PinnedVersion))
                return new(PackNativeDisposition.AlreadyInstalled, "LibreOffice ya está instalada.");
            var options = Options(package, application, "", item.ResolvedChannel);
            var traits = InstallerTraits(package, options);
            string yaml = ManifestEvidence is { } source ? ValidateSnapshot(package, application, options, source)
                : await _manifests.Validate(application.WingetId, application.PinnedVersion, traits.Architecture, traits.Type, timeout.Token);
            if (!ManifestPolicy.MatchesIdentity(yaml, application.WingetId, application.PinnedVersion))
                throw new InvalidDataException("El manifiesto de LibreOffice no coincide con la versión seleccionada.");
            if (ManifestPolicy.VisualCppX64Prerequisite(yaml, traits.Architecture, traits.Type) is not { } dependency)
                return new(PackNativeDisposition.NotStarted, "Comprobación previa correcta.");

            diagnosticApp = diagnosticApp with { PinnedVersion = dependency.Minimum.ToString() };
            if (CheckVisualCpp(log, "PrerequisitePreflight", diagnosticApp, dependency.Minimum))
                return new(PackNativeDisposition.AlreadyInstalled, "Visual C++ x64 ya está instalado y verificado.");

            var runtime = await Find(dependency.Id, ct: timeout.Token);
            if (_manager.GetInstallProgress(runtime, OfficialSource().Info) is { Status: Windows.Foundation.AsyncStatus.Started })
                return new(PackNativeDisposition.Uncertain, "Visual C++ x64 ya tiene una instalación activa en WinGet. Revisa su estado antes de reanudar.");
            var target = runtime.DefaultInstallVersion;
            if (target is null || ManifestPolicy.VisualCppVersion(target.Version) is not { } available || available < dependency.Minimum)
                throw new InvalidDataException($"WinGet no ofrece Visual C++ x64 {dependency.Minimum} o superior.");
            diagnosticApp = diagnosticApp with { PinnedVersion = target.Version };
            timeout.Token.ThrowIfCancellationRequested();

            // Persist the attempt before handing off to WinGet, then let its native operation drain.
            startingNative = true;
            starting();
            var result = await ExecuteNativeCore(new() { Application = diagnosticApp, ResolvedChannel = target.Channel },
                log, _ => { }, ct, visualCppPrerequisite: true);
            if (result.Disposition == PackNativeDisposition.RestartToContinue)
                return result with { Message = PackRun.LibreOfficeRestartMessage };
            if (result.Disposition is not (PackNativeDisposition.Succeeded or PackNativeDisposition.AlreadyInstalled))
                return result with { Message = "Visual C++ x64: " + result.Message };
            try
            {
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    if (CheckVisualCpp(log, "PrerequisiteVerification", diagnosticApp, dependency.Minimum))
                        return result;
                    if (attempt < 5) await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
                return result with { Disposition = PackNativeDisposition.Failed,
                    Message = "Visual C++ x64 terminó, pero no se pudo verificar la versión requerida para todo el equipo." };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or OperationCanceledException)
            {
                ReportFailure("PrerequisiteVerification", ex, diagnosticApp);
                return result with { Disposition = PackNativeDisposition.Failed, Message = "No se pudo verificar Visual C++ x64: " + ex.Message };
            }
        }
        catch (OperationCanceledException) when (!startingNative && ct.IsCancellationRequested)
        {
            return new(PackNativeDisposition.NotStarted, "Preparación de Visual C++ x64 cancelada.");
        }
        catch (Exception ex) when (!startingNative)
        {
            ReportFailure("PrerequisitePreparation", ex, diagnosticApp);
            return new(PackNativeDisposition.Failed, "No se pudo preparar Visual C++ x64: " + ex.Message);
        }
    }

    private bool CheckVisualCpp(string log, string stage, PackApplication app, Version minimum)
    {
        using var machine = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
        using var key = machine.OpenSubKey(@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64");
        bool installed = key?.GetValue("Installed") is 1;
        string? value = installed ? key?.GetValue("Version") as string : null;
        var version = ManifestPolicy.VisualCppVersion(value);
        var evidence = new PackInstalledEvidence(installed, value, installed ? "System" : null, version?.CompareTo(minimum));
        RecordEvidence(log, stage, app, evidence);
        return evidence.Disposition == PackInstalledDisposition.Verified;
    }

    public Task<PackNativeResult> ExecuteDeferred(PackItemResult item, string log, Action<PackProgress> progress, CancellationToken ct)
        => item.Application.WingetId.Equals("Google.Chrome", StringComparison.OrdinalIgnoreCase)
            ? ChromeEnterpriseFallback.Install(item, log, progress, ct, _timings is null ? null : _timings.Report)
            : Task.FromResult(new PackNativeResult(PackNativeDisposition.Failed, "No hay instalador alternativo para esta aplicación."));
    private async Task<PackNativeResult> ExecuteNativeCore(PackItemResult item, string log, Action<PackProgress> progress, CancellationToken ct,
        int attempt = 1, bool visualCppPrerequisite = false)
    {
        long attemptStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        CatalogPackage package;
        InstallOptions options;
        string? dependency = null;
        try
        {
            package = await Find(item.Application.WingetId, ct: ct);
            var evidence = InstalledEvidence(package, item.Application.PinnedVersion);
            RecordEvidence(log, "before-install", item.Application, evidence);
            if (evidence.Disposition == PackInstalledDisposition.Verified)
                return new(PackNativeDisposition.AlreadyInstalled, "Ya instalada y verificada.",
                    RebootRequired: WinGetRebootStatus.ReadSystemPending(_info), InstalledVersion: evidence.Version);
            options = Options(package, item.Application, log, item.ResolvedChannel);
            if (visualCppPrerequisite)
            {
                if (InstallerTraits(package, options).Architecture != "x64")
                    throw new InvalidDataException("WinGet no ofrece el instalador x64 de Visual C++ para este equipo.");
                options.AdditionalInstallerArguments = "/norestart";
            }
            else if (ManifestEvidence is { } source)
            {
                string yaml = ValidateSnapshot(package, item.Application, options, source);
                if (CanPreparePrerequisite(item))
                {
                    var traits = InstallerTraits(package, options);
                    dependency = ManifestPolicy.VisualCppDependency(yaml, traits.Architecture, traits.Type);
                }
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { return new(PackNativeDisposition.NotStarted, "Cancelado antes de iniciar WinGet."); }
        catch (Exception ex)
        {
            ReportFailure("NativePreparation", ex, item.Application);
            return new(PackNativeDisposition.Failed, ex.Message);
        }

        using var phases = _timings?.Track(item.Application.Id);
        Windows.Foundation.IAsyncOperationWithProgress<InstallResult, InstallProgress> operation;
        try { operation = package.InstalledVersion == null ? _manager.InstallPackageAsync(package, options) : _manager.UpgradePackageAsync(package, options); }
        catch (Exception ex)
        {
            _timings?.Report(PackDiagnosticEvent.Error("NativeStart", ex, item.Application.WingetId));
            return new(PackNativeDisposition.Uncertain, "No se puede determinar si WinGet inició el instalador. Se detiene la cola.");
        }
        int nativeStarted = 0;
        operation.Progress = (_, p) =>
        {
            if (p.State is PackageInstallProgressState.Installing or PackageInstallProgressState.PostInstall)
                Interlocked.Exchange(ref nativeStarted, 1);
            if (p.State == PackageInstallProgressState.Finished) return;
            var phase = p.State switch
            {
                PackageInstallProgressState.Downloading => PackItemPhase.Downloading,
                PackageInstallProgressState.Installing => PackItemPhase.Installing,
                PackageInstallProgressState.PostInstall => PackItemPhase.PostInstall,
                _ => PackItemPhase.Queued
            };
            phases?.Move(phase);
            progress(new(phase, phase switch
            {
                PackItemPhase.Downloading => p.BytesRequired > 0
                    ? $"Descargando {p.BytesDownloaded / 1048576} / {p.BytesRequired / 1048576} MB" : "Descargando…",
                PackItemPhase.Installing => "Instalando…", PackItemPhase.PostInstall => "Finalizando instalación…", _ => "En cola de WinGet"
            }, p.BytesDownloaded, p.BytesRequired));
        };
        void CancelOperation()
        {
            try { operation.Cancel(); }
            catch (Exception ex) { _info?.Invoke($"WinGet cancellation: {ex.GetType().Name}; HRESULT {ex.HResult:X8}"); }
        }
        // Drain an installer already executing. Cancelling COM can lose its result even when it cannot stop it.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(60));
        using var cancellation = ct.Register(() => { if (Volatile.Read(ref nativeStarted) == 0) CancelOperation(); });
        using var deadline = timeout.Token.Register(CancelOperation);
        var task = operation.AsTask();
        InstallResult result;
        try { result = await task.WaitAsync(timeout.Token); }
        catch (Exception ex)
        {
            _timings?.Report(PackDiagnosticEvent.Error("NativeWait", ex, item.Application.WingetId));
            CancelOperation(); _ = ObserveNative(task);
            return new(PackNativeDisposition.Uncertain, "Se perdió el resultado de WinGet. El instalador puede seguir activo; se detiene la cola.");
        }
        var disposition = result.Status switch
        {
            InstallResultStatus.Ok => PackNativeDisposition.Succeeded,
            InstallResultStatus.InternalError => PackNativeDisposition.Uncertain,
            _ => PackNativeDisposition.Failed
        };
        if (result.Status == InstallResultStatus.DownloadError && Volatile.Read(ref nativeStarted) != 0)
            disposition = PackNativeDisposition.Uncertain;
        if (ct.IsCancellationRequested && disposition != PackNativeDisposition.Succeeded)
            disposition = PackNativeDisposition.Uncertain;
        int? hresult = result.ExtendedErrorCode?.HResult;
        bool prepareOrInstallLibreOffice = visualCppPrerequisite || CanPreparePrerequisite(item);
        bool restartToContinue = prepareOrInstallLibreOffice && WinGetRebootStatus.BlocksInstall(result.InstallerErrorCode, hresult);
        bool finishedWithRestart = prepareOrInstallLibreOffice && WinGetRebootStatus.FinishedWithRestart(result.InstallerErrorCode, hresult);
        if (restartToContinue) disposition = PackNativeDisposition.RestartToContinue;
        else if (finishedWithRestart) disposition = PackNativeDisposition.Succeeded;
        bool systemRebootPending = WinGetRebootStatus.ReadSystemPending(_info);
        bool rebootRequired = restartToContinue || finishedWithRestart ||
            WinGetRebootStatus.Required(result.RebootRequired, result.InstallerErrorCode, systemRebootPending);
        const uint dependenciesFailed = 0x8A150110;
        bool dependencyFailure = result.ExtendedErrorCode?.HResult == unchecked((int)dependenciesFailed) ||
            result.InstallerErrorCode == dependenciesFailed;
        _timings?.Report(new(DateTimeOffset.UtcNow, PackDiagnosticKind.NativeResult,
            restartToContinue ? "RestartToContinue" : finishedWithRestart ? "SucceededWithRestart" : dependencyFailure ? "DependencyFailed" : result.Status.ToString(),
            item.Application.WingetId, PackDiagnosticReport.SafeVersion(item.Application.PinnedVersion),
            Stage: Volatile.Read(ref nativeStarted) != 0 ? "NativeInstall" :
                result.Status == InstallResultStatus.DownloadError ? "Download" : "WinGet",
            Attempt: attempt, HResult: result.ExtendedErrorCode?.HResult, InstallerCode: result.InstallerErrorCode,
            DurationMs: (long)System.Diagnostics.Stopwatch.GetElapsedTime(attemptStarted).TotalMilliseconds,
            RebootRequired: rebootRequired, Dependency: dependencyFailure ? dependency : null));
        if (!string.IsNullOrEmpty(log))
        {
            try
            {
                // Numeric/native evidence only: no exception text or request data.
                File.AppendAllText(log + ".native-result.jsonl", JsonSerializer.Serialize(new
                {
                    atUtc = DateTime.UtcNow, wingetId = item.Application.WingetId, attempt, status = result.Status.ToString(),
                    installerCode = result.InstallerErrorCode, extendedHResult = result.ExtendedErrorCode?.HResult,
                    winGetRebootRequired = result.RebootRequired, systemRebootPending, rebootRequired
                }) + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { _info?.Invoke($"Native diagnostic could not be written: {ex.GetType().Name}; HRESULT {ex.HResult:X8}"); }
        }
        if (disposition == PackNativeDisposition.Failed &&
            ChromeEnterpriseFallback.Applies(item.Application.WingetId, result.Status, result.ExtendedErrorCode?.HResult))
        {
            phases?.Complete("Deferred");
            return new(PackNativeDisposition.Deferred,
                "El MSI de Chrome cambió antes que el catálogo WinGet; se usará el instalador oficial al terminar la cola.", rebootRequired);
        }
        if (!visualCppPrerequisite && !dependencyFailure && result.Status == InstallResultStatus.DownloadError && disposition == PackNativeDisposition.Failed &&
            result.ExtendedErrorCode?.HResult != ChromeEnterpriseFallback.HashMismatch &&
            attempt == 1 && !ct.IsCancellationRequested)
        {
            phases?.Complete("Retry");
            progress(new(PackItemPhase.Downloading, "Reintentando descarga de WinGet…"));
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException)
            { return new(PackNativeDisposition.Failed, "Descarga cancelada antes del reintento.", rebootRequired); }
            return await ExecuteNativeCore(item, log, progress, ct, attempt: 2);
        }
        phases?.Complete(disposition.ToString());
        if (restartToContinue)
            return new(disposition, PackRun.LibreOfficeRestartMessage, rebootRequired);
        if (dependencyFailure)
            return new(disposition, "WinGet 0x8A150110: no se pudo instalar una dependencia." +
                (dependency is null ? "" : $" Visual C++ Redistributable declarado: {dependency}.") +
                " Consulta el registro nativo de WinGet.", rebootRequired);
        string extendedCode = result.ExtendedErrorCode is { } error ? $"0x{error.HResult:X8}" : "no disponible";
        return new(disposition, disposition == PackNativeDisposition.Succeeded ? "WinGet terminó correctamente."
            : $"WinGet {result.Status}; HRESULT {extendedCode}; instalador {result.InstallerErrorCode}.", rebootRequired);
    }
    public async Task<PackVerificationResult> Verify(PackItemResult item, string log, CancellationToken ct)
    {
        PackVerificationResult? result = null;
        await Measure(SetupPhase.Verification, item.Application.Id,
            async () => result = await VerifyCore(item, log, ct), () => result?.Verified == true ? "Verified" : "Pending");
        return result!;
    }
    private async Task<PackVerificationResult> VerifyCore(PackItemResult item, string log, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var installed = await Find(item.Application.WingetId, ct: ct);
            var evidence = InstalledEvidence(installed, item.Application.PinnedVersion);
            RecordEvidence(log, $"post-install-{attempt + 1}", item.Application, evidence);
            if (evidence.Disposition == PackInstalledDisposition.Verified)
                return new(true, "Instalada y verificada.", evidence.Version);
            if (attempt < 5) await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        return new(false, "WinGet terminó, pero la versión para todo el equipo aún no se puede verificar. Revisar o reanudar tras reiniciar.");
    }
    private static async Task ObserveNative(Task task)
    {
        try { await task; } catch { /* Native result remains uncertain; never publish a late completion. */ }
    }
    private Task Measure(SetupPhase phase, string? app, Func<Task> action, Func<string>? outcome = null)
        => _timings is null ? action() : _timings.Measure(phase, app, action, outcome);
    public async Task<WingetIndex> Export(string manifestRepository)
    {
        var catalog = await Connect(false);
        _phase?.Invoke("Creating catalogue search options");
        var options = WinGetActivation.Create<FindPackagesOptions>();
        _phase?.Invoke("Enumerating official catalogue packages");
        var result = await catalog.FindPackagesAsync(options);
        _info?.Invoke($"Search status: {result.Status}; matches: {result.Matches.Count}; limit exceeded: {result.WasLimitExceeded}.");
        if (result.Status != FindPackagesResultStatus.Ok || result.WasLimitExceeded || result.Matches.Count < 1000)
            throw new InvalidDataException($"Exportación incompleta: status={result.Status}, matches={result.Matches.Count}, limitExceeded={result.WasLimitExceeded}; no se publicará el índice.");
        var entries = await CatalogExportReader.ReadAsync(result.Matches.Count, i =>
        {
            _phase?.Invoke($"Reading catalogue package {i + 1}/{result.Matches.Count}");
            var match = result.Matches[i];
            var package = match.CatalogPackage;
            string id = package.Id;
            _phase?.Invoke($"Reading default version for {id} (package {i + 1}/{result.Matches.Count})");
            var version = package.DefaultInstallVersion ?? throw new InvalidDataException($"No default version for {id}.");
            string name = package.Name;
            _phase?.Invoke($"Validating {id} {version.Version}");
            bool eligible = true; string? reason = null;
            try
            {
                _ = Options(package, new("export", id, name, version.Version), "");
                if (!ManifestPolicy.ValidateLocal(manifestRepository, id, version.Version))
                    throw new InvalidDataException("No declara instalación silenciosa para todo el equipo.");
            }
            catch (InvalidDataException ex) { eligible = false; reason = ExportDiagnostics.Describe(ex); }
            _phase?.Invoke($"Reading publisher metadata for {id} {version.Version}");
            return new WingetIndexEntry(id, name, version.GetCatalogPackageMetadata().Publisher, version.Version, eligible, reason);
        }, _info);
        _phase?.Invoke("Checking catalogue completeness");
        foreach (var rejection in entries.Where(x => !x.Eligible).GroupBy(x => x.Reason).OrderByDescending(x => x.Count()).Take(10))
            _info?.Invoke($"Rejected packages: {rejection.Count()}; reason: {rejection.Key}");
        return new(DateTime.UtcNow, entries);
    }
}
