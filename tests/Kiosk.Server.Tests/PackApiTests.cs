using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kiosk.Server.Services;
using KioskClinicaPC.Core.Sync;
using KioskClinicaPC.Equipment;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kiosk.Server.Tests;
public sealed class PackApiTests : IDisposable
{
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clinicapc-pack-api-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;
    public PackApiTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            foreach (string directory in new[] { "Data", "Assets", "Installers", "Setup", "Updates" }) b.UseSetting("Kiosk:" + directory + "Dir", Path.Combine(_root, directory));
            b.UseSetting("Kiosk:ApiKey", "general-api"); b.UseSetting("Kiosk:InitialSetupKey", Key); b.UseSetting("Kiosk:ReleasePublishKey", "publish-key");
            b.UseSetting("Kiosk:PanelInitialPassword", "test-password");
        });
    }
    [Fact]
    public async Task V3_has_scoped_auth_and_no_versions_while_v2_receives_updated_concrete_projection()
    {
        using var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/setup/v3/catalog")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Api-Key", "general-api");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/setup/v3/catalog")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Setup-Key", Key);
        var store = _factory.Services.GetRequiredService<PackCatalogStore>();
        store.Import(new(DateTime.UtcNow.AddMinutes(-1), [new("Google.Chrome", "Chrome", "Google", "154", true)])); store.Add("Google.Chrome");
        long revision = store.Definition().Revision;
        store.Import(new(DateTime.UtcNow, [new("Google.Chrome", "Chrome", "Google", "155", true)]));
        using var v3 = await client.GetAsync("/api/setup/v3/catalog");
        Assert.Equal("3", v3.Headers.GetValues("X-Setup-Catalog-Version").Single());
        string json = await v3.Content.ReadAsStringAsync(); Assert.DoesNotContain("pinnedVersion", json);
        Assert.Equal(revision, (await v3.Content.ReadFromJsonAsync<PackDefinition>())!.Revision);
        var old = await client.GetFromJsonAsync<PackCatalog>("/api/setup/v2/catalog");
        Assert.Equal("155", old!.Applications.Single().PinnedVersion); Assert.Null(old.Definition);
    }
    [Fact]
    public async Task Scoped_catalog_read_creates_neither_sessions_nor_fleet_records()
    {
        using var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/setup/v2/catalog")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Api-Key", "general-api");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/setup/v2/catalog")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Setup-Key", Key);
        Assert.Equal("2", (await client.GetAsync("/api/setup/v2/catalog")).Headers.GetValues("X-Setup-Catalog-Version").Single());
        Assert.NotNull(await client.GetFromJsonAsync<PackCatalog>("/api/setup/v2/catalog"));
        Assert.Empty(_factory.Services.GetRequiredService<InitialSetupSessionStore>().Recent());
        Assert.Empty(_factory.Services.GetRequiredService<FleetRegistry>().Devices);
    }
    [Fact]
    public async Task Index_import_requires_separate_publish_key_and_invalid_import_keeps_catalogue()
    {
        using var client = _factory.CreateClient();
        var index = new WingetIndex(DateTime.UtcNow, [new("Vendor.App", "App", "Vendor", "1", true)]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/releases/winget-index", index)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Release-Publish-Key", "publish-key");
        // ReadFromJson request streams may be chunked: endpoint must support bounded chunked JSON too.
        var response = await client.PostAsJsonAsync("/api/releases/winget-index", index);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/releases/winget-index", new WingetIndex(DateTime.UtcNow, []))).StatusCode);
        Assert.Single(_factory.Services.GetRequiredService<PackCatalogStore>().Search("Vendor"));
    }
    [Fact]
    public async Task Manifest_endpoints_scope_credentials_revision_and_selection()
    {
        using var client = _factory.CreateClient();
        const string release = "/api/releases/winget-manifests";
        const string setup = "/api/setup/v3/manifests";
        var catalog = _factory.Services.GetRequiredService<PackCatalogStore>();
        catalog.Import(new(DateTime.UtcNow, [new("Vendor.App", "App", "Vendor", "1", true), new("Vendor.Other", "Other", "Vendor", "1", true)]));
        catalog.Add("Vendor.App");
        catalog.Add("Vendor.Other");
        var pack = catalog.Definition();
        var selected = new PackManifestRequest(pack.Revision, [pack.Applications[0].Id]);
        var upload = new PackManifestImport(pack.Revision, Guid.Empty, new string('a', 40),
            [PackManifestTests.Manifest("Vendor.App", "1"), PackManifestTests.Manifest("Vendor.Other", "1"),
             PackManifestTests.Manifest("Microsoft.VCRedist.2015+.x64", "1")], IncludesDependencies: true);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(setup, selected)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Setup-Key", Key);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(release)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(release, upload)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Release-Publish-Key", "publish-key");
        Assert.False((await client.GetFromJsonAsync<JsonElement>(release)).GetProperty("readyForPublication").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(release, upload)).StatusCode);
        Assert.True((await client.GetFromJsonAsync<JsonElement>(release)).GetProperty("readyForPublication").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(release, upload)).StatusCode);
        using var response = await client.PostAsJsonAsync(setup, selected);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var snapshot = await response.Content.ReadFromJsonAsync<PackManifestSnapshot>();
        Assert.Equal("Vendor.App", Assert.Single(snapshot!.Manifests).WingetId);
        using var withRequirements = await client.PostAsJsonAsync(setup, selected with { IncludeDependencies = true });
        var closure = await withRequirements.Content.ReadFromJsonAsync<PackManifestSnapshot>();
        Assert.True(closure!.IncludesDependencies);
        Assert.Equal(["Vendor.App", "Microsoft.VCRedist.2015+.x64"], closure.Manifests.Select(x => x.WingetId));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(setup, selected with { ApplicationIds = [new string('f', 32)] })).StatusCode);
        catalog.Remove(selected.ApplicationIds[0]);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(setup, selected)).StatusCode);
    }

    [Fact]
    public async Task Diagnostics_are_private_bounded_and_idempotent()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var now = DateTimeOffset.UtcNow;
        var report = new PackDiagnosticReport(new(Guid.NewGuid(), now, "1.5.14", "1.5.14", "10.0.26100"), now,
            7, PackDiagnosticOutcome.Partial, 2, false,
            [new(now, PackDiagnosticKind.NativeResult, "DownloadError", "Google.Chrome", "157",
                Attempt: 1, HResult: unchecked((int)0x8A150011), InstallerCode: 0),
             new(now, PackDiagnosticKind.Package, "PreviousVersionSelected", "Vendor.App", "1.9", Stage: "ManifestMissing"),
             new(now, PackDiagnosticKind.Error, "ManifestVpsUnavailable", "Vendor.Other", HttpStatus: 503),
             new(now, PackDiagnosticKind.NativeResult, "DependencyFailed", "TheDocumentFoundation.LibreOffice", "26.8.3.1",
                HResult: unchecked((int)0x8A150110), Dependency: "Microsoft.VCRedist.2015+.x64"),
             new(now, PackDiagnosticKind.Package, "Verified", "Vendor.App", "2.0", Stage: "Prerequisite", Dependency: "Vendor.Runtime")]);
        string ingress = $"/api/setup/v3/diagnostics/{report.Run.Id:N}";
        string download = $"/panel/setup/diagnostics/{report.Run.Id:N}/download";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync(ingress, report)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Setup-Key", Key);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(ingress, report)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(ingress, report)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(ingress, report with { ExitCode = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(ingress, report with
        {
            Events = [new(now, PackDiagnosticKind.Error, "https://private.example/secret")]
        })).StatusCode);
        using var oversized = new StringContent(new string('x', PackDiagnosticReport.MaximumBytes + 1),
            System.Text.Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PutAsync(ingress, oversized)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync(download)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/instalador/diagnosticos")).StatusCode);
        var store = _factory.Services.GetRequiredService<PackDiagnosticStore>();
        Assert.Single(store.List());
        string text = PackDiagnosticStore.Render(store.Read(report.Run.Id)!);
        Assert.Contains("Google.Chrome · resuelta 157 · intento 1 · HRESULT 0x8A150011 · instalador 0", text);
        Assert.Contains("PreviousVersionSelected · Vendor.App · fase ManifestMissing · resuelta 1.9", text);
        Assert.Contains("ManifestVpsUnavailable · Vendor.Other · HTTP 503", text);
        Assert.Contains("HRESULT 0x8A150110 · fallo de instalación de dependencias de WinGet · requisito Microsoft.VCRedist.2015+.x64", text);
        Assert.Contains("Verified · Vendor.App · fase Prerequisite · mínimo 2.0 · requisito Vendor.Runtime", text);
        string path = Path.Combine(_root, "Data", "pack-diagnostics", $"{report.Run.Id:N}.json");
        File.SetLastWriteTimeUtc(path, now.UtcDateTime.AddDays(-31));
        store.Purge();
        Assert.False(File.Exists(path));
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task Retired_setup_import_is_unavailable()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Release-Publish-Key", "publish-key");
        using var form = new MultipartFormDataContent();
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/releases/setup", form)).StatusCode);
    }
    public void Dispose() { _factory.Dispose(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
