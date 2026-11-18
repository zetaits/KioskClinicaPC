using System.Net;
using System.Net.Http.Json;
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
    public async Task Diagnostics_are_private_bounded_and_idempotent()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var now = DateTimeOffset.UtcNow;
        var report = new PackDiagnosticReport(new(Guid.NewGuid(), now, "1.5.14", "1.5.14", "10.0.26100"), now,
            7, PackDiagnosticOutcome.Partial, 2, false,
            [new(now, PackDiagnosticKind.NativeResult, "DownloadError", "Google.Chrome", "157",
                Attempt: 1, HResult: unchecked((int)0x8A150011), InstallerCode: 0),
             new(now, PackDiagnosticKind.NativeResult, "DownloadError", "TheDocumentFoundation.LibreOffice", "26.8.3.1",
                Attempt: 2, HttpStatus: 503)]);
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
        Assert.Contains("TheDocumentFoundation.LibreOffice · resuelta 26.8.3.1 · intento 2 · HTTP 503", text);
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
