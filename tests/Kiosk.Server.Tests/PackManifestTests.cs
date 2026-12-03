using System.Security.Cryptography;
using System.Text.Json;
using Kiosk.Server.Services;
using Kiosk.SetupHelper;
using KioskClinicaPC.Core.Sync;
using KioskClinicaPC.Equipment;
using Xunit;

namespace Kiosk.Server.Tests;

public sealed class PackManifestTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pack-manifests-" + Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = new();
    private const string Commit = "abcdef0123456789abcdef0123456789abcdef01";

    internal static PackManifest Manifest(string id, string version) => new(id, version, $"""
        PackageIdentifier: {id}
        PackageVersion: {version}
        ManifestType: installer
        InstallerType: msi
        Scope: machine
        Installers:
        - Architecture: x64
          Dependencies:
            PackageDependencies:
            - PackageIdentifier: Microsoft.VCRedist.2015+.x64
        - Architecture: x86
          Dependencies:
            PackageDependencies:
            - PackageIdentifier: Microsoft.VCRedist.2015+.x86
        """);

    [Fact]
    public async Task Concurrent_imports_cannot_replace_the_winner_and_invalid_import_keeps_it_on_restart()
    {
        var (catalog, store) = Create();
        long revision = catalog.Definition().Revision;
        var first = new PackManifestImport(revision, Guid.Empty, Commit, [Manifest("Vendor.App", "1.0")]);
        var second = first with { Manifests = [Manifest("Vendor.App", "2.0")] };
        var results = await Task.WhenAll(Task.Run(() => TryImport(first)), Task.Run(() => TryImport(second)));
        var winner = Assert.Single(results.OfType<PackManifestSnapshot>());
        var before = store.Status();
        Assert.Throws<InvalidDataException>(() => store.Import(catalog, first with
        {
            Generation = before.Generation,
            Manifests = [Manifest("Vendor.App", "3.0") with { Version = "3.0.1" }]
        }));
        catalog.Add("Vendor.Other");
        Assert.Throws<SelectionChangedException>(() => store.Import(catalog, first with { Generation = before.Generation }));
        var restarted = new PackManifestStore(_root, _clock);
        var current = catalog.Definition();
        var selected = restarted.Select(current, new(current.Revision, current.Applications.Select(x => x.Id).ToList()));
        Assert.Equal(winner.Manifests, selected.Manifests);
        Assert.Equal(before.Generation, restarted.Status().Generation);

        PackManifestSnapshot? TryImport(PackManifestImport input)
        {
            try { return store.Import(catalog, input); }
            catch (ManifestImportConflictException) { return null; }
        }
    }

    [Fact]
    public void Same_commit_renews_expiry_and_exactly_72_hours_excludes_the_yaml()
    {
        var (catalog, store) = Create();
        var pack = catalog.Definition();
        var request = new PackManifestRequest(pack.Revision, [pack.Applications.Single().Id]);
        Assert.Equal(PackManifestAvailability.Missing, store.Select(pack, request).Availability);
        var input = new PackManifestImport(pack.Revision, Guid.Empty, Commit, [Manifest("Vendor.App", "1")]);
        var first = store.Import(catalog, input);
        _clock.Advance(TimeSpan.FromHours(71));
        Assert.Single(store.Select(pack, request).Manifests);
        var second = store.Import(catalog, input with { Generation = store.Status().Generation });
        Assert.True(second.SyncedAtUtc > first.SyncedAtUtc);
        _clock.Advance(TimeSpan.FromHours(72));
        var expired = store.Select(pack, request);
        Assert.Equal(PackManifestAvailability.Expired, expired.Availability);
        Assert.Empty(expired.Manifests);
    }

    [Fact]
    public void Worker_requires_exact_versions_and_selects_the_most_recent_compatible_manifest_in_the_channel()
    {
        var (catalog, _) = Create();
        var pack = catalog.Definition().ForExecution();
        PackManifestSnapshot snapshot = new(pack.Revision, Commit, _clock.GetUtcNow(), PackManifestAvailability.Current,
            [Manifest("Vendor.App", "2.0.0"), Manifest("Vendor.App", "1.9"), Manifest("Vendor.App", "1.10"), Manifest("Vendor.App", "9")]);
        var evidence = Load(pack, snapshot);
        var ordered = PackVersionPolicy.Order(
            [new("1.9", ""), new("1.10", ""), new("2.0", ""), new("9", "preview")], "",
            (left, right) => Version.Parse(left.Version).CompareTo(Version.Parse(right.Version)));
        Assert.Null(evidence.Find("Vendor.App", "2.0"));
        var (selected, reason) = evidence.Select("vendor.app", ordered,
            (_, yaml) => ManifestPolicy.SupportsSilentMachine(yaml, "x64", "msi"), default);
        Assert.Equal("1.10", selected.Version);
        Assert.Equal("ManifestMissing", reason);
        var installed = new PackInstalledEvidence(true, "1.11", "System", 1);
        Assert.Equal(PackInstalledDisposition.Verified, installed.Disposition);

        evidence = Load(pack, snapshot with { Manifests = [.. snapshot.Manifests, Manifest("Vendor.App", "2.0")] });
        Assert.Equal((new PackVersionCandidate("2.0", ""), null),
            evidence.Select("Vendor.App", ordered, (_, _) => true, default));
        _clock.Advance(TimeSpan.FromHours(72));
        Assert.Equal("ManifestExpired", Assert.Throws<PackManifestException>(() => evidence.Find("Vendor.App", "2.0")).Reason);
    }

    [Fact]
    public void Worker_rejects_modified_and_wrong_revision_snapshots_and_reads_the_architecture_dependency()
    {
        var (catalog, _) = Create();
        var pack = catalog.Definition().ForExecution();
        var manifest = Manifest("Vendor.App", "1");
        var snapshot = new PackManifestSnapshot(pack.Revision, Commit, _clock.GetUtcNow(), PackManifestAvailability.Current, [manifest]);
        Assert.Equal(new PackRequirement("Microsoft.VCRedist.2015+.x64"),
            Assert.Single(ManifestPolicy.Requirements(manifest.Yaml, "x64", "msi").Packages));
        Assert.Equal(new PackRequirement("Microsoft.VCRedist.2015+.x86"),
            Assert.Single(ManifestPolicy.Requirements(manifest.Yaml, "x86", "msi").Packages));
        Assert.Throws<InvalidDataException>(() => ManifestPolicy.Requirements(manifest.Yaml, "arm64", "msi"));
        string versioned = manifest.Yaml.Replace("PackageIdentifier: Microsoft.VCRedist.2015+.x64",
            "PackageIdentifier: Microsoft.VCRedist.2015+.x64\n      MinimumVersion: 14.52.37029");
        Assert.Equal("14.52.37029", Assert.Single(ManifestPolicy.Requirements(versioned, "x64", "msi").Packages).Minimum);
        foreach (var evidence in new[] { Load(pack, snapshot, "wrong-sha256"), Load(pack, snapshot with { Revision = pack.Revision + 1 }) })
            Assert.Equal("ManifestSnapshotInvalid", Assert.Throws<PackManifestException>(() => evidence.RequireCurrent()).Reason);
        var offline = PackManifestEvidence.Load(new(pack, false, ManifestTransfer: new(HttpStatus: 503)), _root, _clock);
        Assert.Equal(503, Assert.Throws<PackManifestException>(() => offline.RequireCurrent()).HttpStatus);
    }

    private PackManifestEvidence Load(PackCatalog pack, PackManifestSnapshot snapshot, string? hash = null)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllBytes(Path.Combine(_root, PackManifestTransfer.FileName), bytes);
        return PackManifestEvidence.Load(new(pack, false, ManifestTransfer: new(hash ?? Convert.ToHexString(SHA256.HashData(bytes)))), _root, _clock);
    }

    [Fact]
    public void Manifest_requirements_follow_installer_locale_scope_and_type_and_reject_ambiguity()
    {
        const string yaml = """
            InstallerType: msi
            Scope: machine
            Dependencies:
              PackageDependencies:
              - PackageIdentifier: Vendor.Default
            Installers:
            - Architecture: x64
              InstallerLocale: en-US
              Dependencies: {}
            - Architecture: x64
              InstallerLocale: es-ES
              Dependencies:
                PackageDependencies:
                - PackageIdentifier: Vendor.Spanish
                  MinimumVersion: 3-preview
            - Architecture: x64
              InstallerLocale: es-ES
              Scope: user
            - Architecture: x64
              InstallerLocale: es-ES
              InstallerType: exe
            """;
        Assert.Equal("Vendor.Default", Assert.Single(ManifestPolicy.Requirements(yaml, "x64", "msi", "en-US").Packages).Id);
        Assert.Equal(new PackRequirement("Vendor.Spanish", "3-preview"),
            Assert.Single(ManifestPolicy.Requirements(yaml, "x64", "msi", "es-ES").Packages));
        Assert.Equal("AmbiguousRequirements", Assert.Throws<PackRequirementException>(() =>
            ManifestPolicy.Requirements(yaml.Replace("en-US", "es-ES"), "x64", "msi", "es-ES")).Reason);
    }

    [Fact]
    public void Manifest_selection_opt_in_contains_only_the_selected_roots_and_their_transitive_requirements()
    {
        var (catalog, store) = Create();
        catalog.Add("Vendor.Other");
        var pack = catalog.Definition();
        var root = pack.Applications.Single(x => x.WingetId == "Vendor.App");
        var manifests = new List<PackManifest>
        {
            Simple("Vendor.App", "Vendor.Runtime"), Simple("Vendor.Runtime", "Vendor.Library"),
            Simple("Vendor.Library", "Vendor.Runtime"), Simple("Vendor.Other", "Vendor.Unrelated"), Simple("Vendor.Unrelated")
        };
        var input = new PackManifestImport(pack.Revision, Guid.Empty, Commit, manifests, IncludesDependencies: true);
        Assert.Throws<InvalidDataException>(() => store.Import(catalog, input with { Manifests = [.. manifests, Simple("Vendor.Extra")] }));
        store.Import(catalog, input);
        Assert.Throws<InvalidDataException>(() => store.Import(catalog, input with
        {
            Generation = store.Status().Generation,
            IncludesDependencies = false,
            Manifests = [manifests[0], manifests[3]]
        }));
        Assert.Equal(["Vendor.App"], store.Select(pack, new(pack.Revision, [root.Id])).Manifests.Select(x => x.WingetId));
        var selected = store.Select(pack, new(pack.Revision, [root.Id], IncludeDependencies: true));
        Assert.Equal(["Vendor.App", "Vendor.Runtime", "Vendor.Library"], selected.Manifests.Select(x => x.WingetId));
        Assert.True(selected.IncludesDependencies);
        Assert.Equal(Commit, selected.Commit);
        var evidence = Load(new PackDefinition(pack.Revision, [root]).ForExecution(), selected);
        Assert.NotNull(evidence.Find("Vendor.Library", "1"));
        Assert.Null(evidence.Find("Vendor.Other", "1"));

        static PackManifest Simple(string id, string? dependency = null)
        {
            string yaml = $"""
                PackageIdentifier: {id}
                PackageVersion: 1
                ManifestType: installer
                InstallerType: msi
                Scope: machine
                Installers:
                - Architecture: x64
                """;
            if (dependency is not null) yaml += $"\n  Dependencies:\n    PackageDependencies:\n    - PackageIdentifier: {dependency}";
            return new(id, "1", yaml);
        }
    }

    private (PackCatalogStore, PackManifestStore) Create()
    {
        var catalog = new PackCatalogStore(_root);
        catalog.Import(new(DateTime.UtcNow, [new("Vendor.App", "App", "Vendor", "1", true), new("Vendor.Other", "Other", "Vendor", "1", true)]));
        catalog.Add("Vendor.App");
        return (catalog, new PackManifestStore(_root, _clock));
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _time = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _time;
        public void Advance(TimeSpan span) => _time += span;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
