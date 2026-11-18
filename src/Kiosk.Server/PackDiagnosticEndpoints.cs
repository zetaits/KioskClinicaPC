using System.Text;
using System.Text.Json;
using Kiosk.Server.Services;
using KioskClinicaPC.Equipment;
using Microsoft.AspNetCore.Http.Features;

namespace Kiosk.Server;

internal static class PackDiagnosticEndpoints
{
    internal static void MapPackDiagnostics(this WebApplication app)
    {
        app.MapPut("/api/setup/v3/diagnostics/{runId:guid}", Receive).RequireRateLimiting("pack-diagnostics");
        app.MapGet("/panel/setup/diagnostics/{runId:guid}/download", (Guid runId, HttpContext context, PackDiagnosticStore store) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var report = store.Read(runId);
            return report is null ? Results.NotFound() : Results.File(Encoding.UTF8.GetBytes(PackDiagnosticStore.Render(report)),
                "text/plain; charset=utf-8", $"pack-{runId:N}.txt");
        }).RequireAuthorization();
    }

    private static async Task<IResult> Receive(Guid runId, HttpContext context, PackDiagnosticStore store)
    {
        const int maximum = PackDiagnosticReport.MaximumBytes;
        if (context.Request.ContentLength > maximum) return Results.StatusCode(413);
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = maximum;
        try
        {
            using var body = new MemoryStream();
            byte[] buffer = new byte[8192];
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) != 0)
            {
                if (body.Length + read > maximum) return Results.StatusCode(413);
                body.Write(buffer, 0, read);
            }
            byte[] data = body.ToArray();
            var report = JsonSerializer.Deserialize<PackDiagnosticReport>(data, PackDiagnosticReport.Json);
            if (report?.IsValid(runId) != true) return Results.BadRequest();
            // Re-serialize the allowed fields before persisting.
            byte[] canonical = JsonSerializer.SerializeToUtf8Bytes(report, PackDiagnosticReport.Json);
            if (canonical.Length > maximum) return Results.StatusCode(413);
            return store.Save(runId, canonical) ? Results.NoContent() : Results.Conflict();
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == 413) { return Results.StatusCode(413); }
        catch (JsonException) { return Results.BadRequest(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Results.StatusCode(503); }
    }
}
