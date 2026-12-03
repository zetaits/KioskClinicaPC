using System.Text.Json;

namespace KioskClinicaPC.Equipment;

public enum PackDiagnosticKind { Stage, Package, NativeResult, ChromeFallback, Timing, Error, Verification }
public enum PackDiagnosticOutcome { Verified, Partial, Failed, Cancelled, Interrupted }

public sealed record PackDiagnosticEvent(DateTimeOffset AtUtc, PackDiagnosticKind Kind, string Status,
    string? Package = null, string? Resolved = null, string? Installed = null, string? Stage = null,
    int? Attempt = null, int? HResult = null, uint? InstallerCode = null, int? HttpStatus = null,
    long? DurationMs = null, bool? RebootRequired = null, long? CatalogRevision = null, string? Dependency = null)
{
    public static PackDiagnosticEvent Error(string stage, Exception error, string? package = null)
    {
        int? httpStatus = null;
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is not HttpRequestException { StatusCode: { } status }) continue;
            httpStatus = (int)status;
            break;
        }
        return new(DateTimeOffset.UtcNow, PackDiagnosticKind.Error, error.GetType().Name, Package: package,
            Stage: stage, HResult: error.HResult, HttpStatus: httpStatus);
    }
}

public sealed record PackDiagnosticRun(Guid Id, DateTimeOffset StartedAtUtc, string AssistantVersion,
    string WorkerVersion, string WindowsVersion);

public sealed record PackDiagnosticReport(PackDiagnosticRun Run, DateTimeOffset EndedAtUtc, long? CatalogRevision,
    PackDiagnosticOutcome Outcome, int? ExitCode, bool Truncated, List<PackDiagnosticEvent> Events)
{
    public const int MaximumBytes = 1024 * 1024;
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static bool Token(string? value, bool optional = false) =>
        value is null ? optional : value.Length is > 0 and <= 128 &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

    public static string? SafeVersion(string? value) => Token(value) ? value : null;

    public static bool Accepts(PackDiagnosticEvent? entry) => entry is not null && entry.AtUtc != default &&
        Enum.IsDefined(entry.Kind) && Token(entry.Status) && Token(entry.Package, true) &&
        Token(entry.Resolved, true) && Token(entry.Installed, true) && Token(entry.Stage, true) &&
        Token(entry.Dependency, true) &&
        entry.Attempt is null or > 0 && entry.DurationMs is null or >= 0 &&
        entry.HttpStatus is null or (>= 100 and <= 599) && entry.CatalogRevision is null or >= 0;

    public bool IsValid(Guid id) => id != Guid.Empty && Run?.Id == id && Run.StartedAtUtc != default &&
        EndedAtUtc != default && Token(Run.AssistantVersion) && Token(Run.WorkerVersion) &&
        Token(Run.WindowsVersion) && Enum.IsDefined(Outcome) && CatalogRevision is null or >= 0 &&
        Events is not null && Events.All(Accepts);
}
