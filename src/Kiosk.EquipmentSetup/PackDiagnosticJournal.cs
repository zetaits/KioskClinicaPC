using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KioskClinicaPC.Equipment;

namespace Kiosk.EquipmentSetup;

internal sealed class PackDiagnosticJournal : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly FileStream _stream;
    private readonly string _path;
    private readonly object _gate = new();
    private bool _truncated;
    private readonly Dictionary<string, PackDiagnosticEvent> _packages = new(StringComparer.OrdinalIgnoreCase);
    private static string DirectoryPath => Path.Combine(MachineState.Root, "diagnostics");

    internal static PackDiagnosticJournal? Start()
    {
        try
        {
            var manifest = Payload.Manifest;
            return Start(DirectoryPath, new(Guid.NewGuid(), DateTimeOffset.UtcNow, manifest.AssistantVersion,
                manifest.WorkerVersion, Environment.OSVersion.Version.ToString()));
        }
        catch (Exception ex) when (StorageError(ex)) { return null; }
    }

    internal static PackDiagnosticJournal? Start(string directory, PackDiagnosticRun run)
    {
        try
        {
            SetupComponentCache.SafePath(directory);
            Directory.CreateDirectory(directory);
            var journal = new PackDiagnosticJournal(Path.Combine(directory, $"{run.Id:N}.open"));
            try { journal.Write(run); return journal; }
            catch { journal.Dispose(); throw; }
        }
        catch (Exception ex) when (StorageError(ex)) { return null; }
    }

    private PackDiagnosticJournal(string path)
    {
        _path = path;
        _stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);
    }

    internal void Observe(EquipmentEvent value)
    {
        if (value.Diagnostic is { } entry) Add(entry);
        if (value.Kind is "prepare-stage" or "preflight-ready" or "preflight-failed" or "review")
            Add(new(DateTimeOffset.UtcNow, PackDiagnosticKind.Stage, value.Kind));
        if (value.Run is not { } run) return;
        foreach (var item in run.Items)
        {
            var current = new PackDiagnosticEvent(DateTimeOffset.UtcNow, PackDiagnosticKind.Package, item.State.ToString(),
                item.Application.WingetId, PackDiagnosticReport.SafeVersion(item.Application.PinnedVersion),
                PackDiagnosticReport.SafeVersion(item.InstalledVersion), item.Phase?.ToString(), RebootRequired: item.RebootRequired);
            lock (_gate)
            {
                if (_packages.TryGetValue(item.Application.WingetId, out var previous) &&
                    previous == (current with { AtUtc = previous.AtUtc })) continue;
                _packages[item.Application.WingetId] = current;
                Add(current);
            }
        }
    }

    internal void Add(PackDiagnosticEvent entry)
    {
        if (!PackDiagnosticReport.Accepts(entry)) return;
        lock (_gate)
        {
            if (_truncated) return;
            try
            {
                if (_stream.Length >= PackDiagnosticReport.MaximumBytes - 8192) { _truncated = true; return; }
                Write(entry);
            }
            catch (Exception ex) when (StorageError(ex)) { _truncated = true; }
        }
    }

    private void Write<T>(T value)
    {
        byte[] line = Utf8.GetBytes(JsonSerializer.Serialize(value, PackDiagnosticReport.Json) + "\n");
        _stream.Write(line);
        _stream.Flush();
    }

    internal string? Finish(EquipmentEvent? result, bool cancelled)
    {
        lock (_gate)
        {
            try
            {
                var outcome = result?.ExitCode == 0 ? PackDiagnosticOutcome.Verified :
                    cancelled ? PackDiagnosticOutcome.Cancelled :
                    result?.ExitCode == 2 ? PackDiagnosticOutcome.Partial : PackDiagnosticOutcome.Failed;
                return Seal(_path, _stream, outcome, result?.ExitCode, _truncated, result?.Run?.CatalogRevision);
            }
            catch (Exception ex) when (StorageError(ex)) { return null; }
        }
    }

    private static string? Seal(string path, FileStream stream, PackDiagnosticOutcome outcome, int? exitCode,
        bool truncated = false, long? revision = null)
    {
        string ready = Path.ChangeExtension(path, ".json");
        SetupComponentCache.SafePath(ready);
        if (File.Exists(ready)) { File.Delete(path); return ready; }
        if (stream.Length > PackDiagnosticReport.MaximumBytes) { File.Delete(path); return null; }
        stream.Position = 0;
        using var reader = new StreamReader(stream, Utf8, false, 4096, leaveOpen: true);
        var header = reader.ReadLine();
        if (header is null) { File.Delete(path); return null; }
        PackDiagnosticRun? run;
        try { run = JsonSerializer.Deserialize<PackDiagnosticRun>(header, PackDiagnosticReport.Json); }
        catch (JsonException) { File.Delete(path); return null; }
        if (run is null || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) || run.Id != id)
        { File.Delete(path); return null; }
        var events = new List<PackDiagnosticEvent>();
        while (reader.ReadLine() is { } line)
        {
            try
            {
                var entry = JsonSerializer.Deserialize<PackDiagnosticEvent>(line, PackDiagnosticReport.Json);
                if (PackDiagnosticReport.Accepts(entry)) events.Add(entry!);
            }
            catch (JsonException) { truncated = true; }
        }
        truncated |= stream.Length >= PackDiagnosticReport.MaximumBytes - 8192;
        revision ??= events.FindLast(entry => entry.CatalogRevision.HasValue)?.CatalogRevision;
        var report = new PackDiagnosticReport(run, DateTimeOffset.UtcNow, revision, outcome, exitCode, truncated, events);
        if (!report.IsValid(id)) { File.Delete(path); return null; }
        string temporary = Path.ChangeExtension(path, ".tmp");
        SetupComponentCache.SafePath(temporary);
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(report, PackDiagnosticReport.Json));
        File.Move(temporary, ready, overwrite: true);
        File.Delete(path);
        return ready;
    }

    internal static async Task SendPending(string? current)
    {
        try
        {
            if (!Directory.Exists(DirectoryPath)) return;
            using var http = Coordinator.CreateHttp();
            await SendPending(DirectoryPath, current, Payload.Configuration, http);
        }
        catch (Exception ex) when (StorageError(ex)) { }
    }

    internal static async Task SendPending(string directory, string? current, EquipmentConfiguration configuration, HttpClient http)
    {
        try
        {
            SetupComponentCache.SafePath(directory);
            if (!Directory.Exists(directory)) return;
            if (!Uri.TryCreate(configuration.ServerUrl.TrimEnd('/') + "/", UriKind.Absolute, out var server) ||
                !(server.Scheme == "https" || (server.Scheme == "http" && server.IsLoopback)) ||
                server.UserInfo.Length != 0 || server.Query.Length != 0 || server.Fragment.Length != 0 ||
                string.IsNullOrWhiteSpace(configuration.SetupKey)) return;

            foreach (string path in Directory.EnumerateFiles(directory, "*.open"))
            {
                try
                {
                    SetupComponentCache.SafePath(path);
                    using var abandoned = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
                    Seal(path, abandoned, PackDiagnosticOutcome.Interrupted, null);
                }
                catch (Exception ex) when (StorageError(ex)) { }
            }
            var pending = new DirectoryInfo(directory).EnumerateFiles("*.json")
                .OrderByDescending(file => file.FullName == current).ThenByDescending(file => file.LastWriteTimeUtc).ToList();
            DateTime cutoff = DateTime.UtcNow.AddDays(-30);
            foreach (var expired in pending.Skip(25).Concat(pending.Take(25).Where(file => file.LastWriteTimeUtc < cutoff)))
            {
                try { SetupComponentCache.SafePath(expired.FullName); expired.Delete(); }
                catch (Exception ex) when (StorageError(ex)) { }
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            foreach (var file in pending.Take(25).Where(file => file.LastWriteTimeUtc >= cutoff).Take(5))
            {
                if (timeout.IsCancellationRequested) break;
                try
                {
                    SetupComponentCache.SafePath(file.FullName);
                    if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id) ||
                        file.Length > PackDiagnosticReport.MaximumBytes) continue;
                    using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(server, $"api/setup/v3/diagnostics/{id:N}"));
                    request.Headers.Add("X-Setup-Key", configuration.SetupKey);
                    request.Content = new ByteArrayContent(await File.ReadAllBytesAsync(file.FullName, timeout.Token));
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.StatusCode == HttpStatusCode.NoContent) file.Delete();
                    if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or
                        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound) break;
                }
                catch (Exception ex) when (StorageError(ex) || ex is HttpRequestException or OperationCanceledException) { }
            }
        }
        catch (Exception ex) when (StorageError(ex) || ex is InvalidOperationException or FormatException) { }
    }

    private static bool StorageError(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException;
    public void Dispose() => _stream.Dispose();
}
