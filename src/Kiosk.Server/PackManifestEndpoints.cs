using System.Text.Json;
using Kiosk.Server.Services;
using KioskClinicaPC.Equipment;

namespace Kiosk.Server;

internal static class PackManifestEndpoints
{
    public static void MapPackManifests(this WebApplication app, Func<HttpContext, bool> canPublish, bool publishingConfigured)
    {
        IResult Denied() => publishingConfigured ? Results.Unauthorized() : Results.StatusCode(503);

        app.MapGet("/api/releases/winget-manifests", (HttpContext ctx, PackCatalogStore catalog, PackManifestStore store) =>
        {
            if (!canPublish(ctx)) return Denied();
            ctx.Response.Headers.CacheControl = "no-store";
            var definition = catalog.Definition();
            var status = store.Status();
            var missing = definition.Applications.Where(x => !status.CoveredIds.Contains(x.WingetId)).Select(x => x.WingetId).ToArray();
            return Results.Ok(new { definition.Revision, status.Generation, status.Commit, status.SyncedAtUtc,
                status.Availability, status.IncludesDependencies, ids = definition.Applications.Select(x => x.WingetId), missing,
                readyForPublication = status.Availability == PackManifestAvailability.Current && missing.Length == 0 });
        });

        app.MapPost("/api/releases/winget-manifests", async (HttpContext ctx, PackCatalogStore catalog, PackManifestStore store) =>
        {
            if (!canPublish(ctx)) return Denied();
            if (ctx.Request.ContentLength > PackManifestLimits.MaximumBytes) return Results.StatusCode(413);
            try
            {
                using var content = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
                {
                    if (content.Length + read > PackManifestLimits.MaximumBytes) return Results.StatusCode(413);
                    content.Write(buffer, 0, read);
                }
                content.Position = 0;
                var import = await JsonSerializer.DeserializeAsync<PackManifestImport>(content,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web), ctx.RequestAborted);
                var saved = store.Import(catalog, import ?? throw new InvalidDataException("Falta la importación."));
                return Results.Ok(new { saved.Revision, saved.Commit, saved.SyncedAtUtc, count = saved.Manifests.Count });
            }
            catch (Exception ex) when (ex is SelectionChangedException or ManifestImportConflictException)
            { return Results.Conflict(); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            { return Results.BadRequest("Importación de manifiestos no válida."); }
        });

        app.MapPost("/api/setup/v3/manifests", (HttpContext ctx, PackManifestRequest request, PackCatalogStore catalog, PackManifestStore store) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            try
            {
                return catalog.AtRevision<IResult>(request.Revision, definition => Results.Ok(store.Select(definition, request)));
            }
            catch (SelectionChangedException) { return Results.Conflict(); }
            catch (InvalidDataException) { return Results.BadRequest(); }
        }).RequireRateLimiting("initial-setup");
    }
}
