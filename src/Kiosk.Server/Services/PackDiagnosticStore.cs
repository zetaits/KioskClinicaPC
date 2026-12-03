using System.Text;
using System.Text.Json;
using KioskClinicaPC.Equipment;

namespace Kiosk.Server.Services;

public sealed record PackDiagnosticSummary(PackDiagnosticRun Run, PackDiagnosticOutcome Outcome, string[] Packages);

public sealed class PackDiagnosticStore(string dataDirectory, TimeProvider clock)
{
    private readonly string _directory = Path.Combine(dataDirectory, "pack-diagnostics");
    private readonly object _gate = new();
    private readonly Dictionary<string, PackDiagnosticSummary> _summaries = new();
    private const long QuotaBytes = 250L * PackDiagnosticReport.MaximumBytes;

    public bool Save(Guid id, byte[] data)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            string path = PathFor(id);
            PurgeCore(0);
            if (File.Exists(path)) return data.AsSpan().SequenceEqual(File.ReadAllBytes(path));
            PurgeCore(data.Length);

            string temporary = path + ".tmp";
            File.WriteAllBytes(temporary, data);
            try
            {
                File.SetLastWriteTimeUtc(temporary, clock.GetUtcNow().UtcDateTime);
                File.Move(temporary, path);
            }
            finally { File.Delete(temporary); }
            return true;
        }
    }

    public PackDiagnosticSummary[] List()
    {
        lock (_gate)
        {
            return Files().Select(Summarize).OfType<PackDiagnosticSummary>().ToArray();
        }
    }

    private PackDiagnosticSummary? Summarize(FileInfo file)
    {
        if (_summaries.TryGetValue(file.Name, out var cached)) return cached;
        var report = ReadPath(file.FullName);
        if (report is null) return null;
        return _summaries[file.Name] = new(report.Run, report.Outcome,
            report.Events.Select(entry => entry.Package).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public PackDiagnosticReport? Read(Guid id)
    {
        lock (_gate)
        {
            var file = new FileInfo(PathFor(id));
            return file.Exists && file.LastWriteTimeUtc >= Cutoff ? ReadPath(file.FullName) : null;
        }
    }

    private static PackDiagnosticReport? ReadPath(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            return JsonSerializer.Deserialize<PackDiagnosticReport>(file, PackDiagnosticReport.Json);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private string PathFor(Guid id) => Path.Combine(_directory, $"{id:N}.json");
    private DateTime Cutoff => clock.GetUtcNow().UtcDateTime.AddDays(-30);
    private IEnumerable<FileInfo> Files() => Directory.Exists(_directory)
        ? new DirectoryInfo(_directory).EnumerateFiles("*.json")
            .Where(file => file.LastWriteTimeUtc >= Cutoff).OrderByDescending(file => file.LastWriteTimeUtc)
        : [];

    public void Purge()
    {
        lock (_gate) PurgeCore(0);
    }

    private void PurgeCore(int reservedBytes)
    {
        if (!Directory.Exists(_directory)) return;
        long total = reservedBytes;
        foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("*.json")
                     .OrderByDescending(file => file.LastWriteTimeUtc))
        {
            if (file.LastWriteTimeUtc < Cutoff || total + file.Length > QuotaBytes)
            {
                file.Delete();
                _summaries.Remove(file.Name);
            }
            else total += file.Length;
        }
        foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("*.tmp")) file.Delete();
    }

    public static string OutcomeLabel(PackDiagnosticOutcome outcome) => outcome switch
    {
        PackDiagnosticOutcome.Verified => "Verificado",
        PackDiagnosticOutcome.Partial => "Parcial",
        PackDiagnosticOutcome.Failed => "Fallido",
        PackDiagnosticOutcome.Cancelled => "Cancelado",
        _ => "Interrumpido"
    };

    public static string Render(PackDiagnosticReport report)
    {
        var text = new StringBuilder();
        text.AppendLine($"Ejecución {report.Run.Id:N}");
        text.AppendLine($"Inicio UTC {report.Run.StartedAtUtc.UtcDateTime:O} · Fin UTC {report.EndedAtUtc.UtcDateTime:O}");
        text.AppendLine($"Asistente {report.Run.AssistantVersion} · Trabajador {report.Run.WorkerVersion} · Windows {report.Run.WindowsVersion}");
        text.AppendLine($"Catálogo {report.CatalogRevision?.ToString() ?? "desconocido"} · {OutcomeLabel(report.Outcome)} · Salida {report.ExitCode?.ToString() ?? "desconocida"}");
        if (report.Truncated) text.AppendLine("Registro incompleto por límite de tamaño o fallo de escritura.");
        text.AppendLine();
        foreach (var entry in report.Events)
        {
            text.Append($"{entry.AtUtc.UtcDateTime:O} {entry.Kind} {entry.Status}");
            if (entry.Package is { } package) text.Append($" · {package}");
            if (entry.Stage is { } stage) text.Append($" · fase {stage}");
            if (entry.Resolved is { } resolved) text.Append(entry.Stage == "Prerequisite" ? $" · mínimo {resolved}" : $" · resuelta {resolved}");
            if (entry.Installed is { } installed) text.Append($" · instalada {installed}");
            if (entry.Attempt is { } attempt) text.Append($" · intento {attempt}");
            if (entry.HResult is { } code) text.Append($" · HRESULT 0x{code:X8}");
            if (entry.Status == "DependencyFailed") text.Append(" · fallo de instalación de dependencias de WinGet");
            if (entry.InstallerCode is { } installer) text.Append($" · instalador {installer}");
            if (entry.HttpStatus is { } http) text.Append($" · HTTP {http}");
            if (entry.Dependency is { } dependency) text.Append($" · requisito {dependency}");
            if (entry.DurationMs is { } ms) text.Append($" · {ms} ms");
            if (entry.RebootRequired == true) text.Append(" · reinicio pendiente");
            text.AppendLine();
        }
        return text.ToString();
    }
}

internal sealed class PackDiagnosticRetention(PackDiagnosticStore store, ILogger<PackDiagnosticRetention> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try { store.Purge(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { logger.LogWarning("No se pudieron limpiar los diagnósticos del pack ({ErrorType}).", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
