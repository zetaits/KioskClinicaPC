using System.Diagnostics;
using System.IO;
using System.Text.Json;
using KioskClinicaPC.Core.Sync;
using KioskClinicaPC.Equipment;

namespace Kiosk.SetupHelper;

internal enum SetupPhase { Bootstrap, CatalogRefresh, Preflight, Install, Verification, Queued, Download, NativeInstall, PostInstall, PackExecution, PackTotal, PackPreflight }

/// <summary>Local timings only: no exception text, HTTP data or credentials.</summary>
internal sealed class SetupTimingLog(string path, Action<PackDiagnosticEvent>? report = null)
{
    private readonly object _gate = new();
    internal void Report(PackDiagnosticEvent entry) => report?.Invoke(entry);
    internal Task Measure(SetupPhase phase, string? app, Func<Task> action, Func<string>? outcome = null)
        => Measure(phase, app, async () => { await action(); return true; }, outcome);

    internal async Task<T> Measure<T>(SetupPhase phase, string? app, Func<Task<T>> action, Func<string>? outcome = null)
    {
        long start = Stopwatch.GetTimestamp();
        DateTime startedAtUtc = DateTime.UtcNow;
        string result = "Failed";
        try
        {
            var value = await action();
            result = outcome?.Invoke() ?? "Succeeded";
            return value;
        }
        catch (OperationCanceledException) { result = "Cancelled"; throw; }
        finally
        {
            Record(phase, app, startedAtUtc, Stopwatch.GetElapsedTime(start), result);
        }
    }
    internal void Record(SetupPhase phase, string? app, DateTime startedAtUtc, TimeSpan duration, string result)
    {
        // Application IDs in the local timing file are catalogue keys. Per-package versions
        // and native results are sent separately under the public WinGet ID.
        if (app is null)
            Report(new(DateTimeOffset.UtcNow, PackDiagnosticKind.Timing, result, Stage: phase.ToString(),
                DurationMs: (long)duration.TotalMilliseconds));
        try
        {
            var line = JsonSerializer.Serialize(new { atUtc = DateTime.UtcNow, startedAtUtc, phase = phase.ToString(), application = app,
                durationMs = duration.TotalMilliseconds, result });
            lock (_gate) File.AppendAllText(path, line + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Diagnostics cannot change installation results. */ }
    }
    internal ActivityTiming Track(string app) => new(this, app);
    internal sealed class ActivityTiming(SetupTimingLog log, string app) : IDisposable
    {
        private readonly object _gate = new();
        private PackItemPhase _phase = PackItemPhase.Queued;
        private long _start = Stopwatch.GetTimestamp();
        private DateTime _startedAtUtc = DateTime.UtcNow;
        private bool _completed;
        private void Record(string result) => log.Record(_phase switch
        {
            PackItemPhase.Downloading => SetupPhase.Download, PackItemPhase.Installing => SetupPhase.NativeInstall,
            PackItemPhase.PostInstall => SetupPhase.PostInstall, _ => SetupPhase.Queued
        }, app, _startedAtUtc, Stopwatch.GetElapsedTime(_start), result);
        internal void Move(PackItemPhase phase)
        {
            lock (_gate)
            {
                if (_completed || phase <= _phase) return;
                Record("PhaseChanged"); _phase = phase; _start = Stopwatch.GetTimestamp(); _startedAtUtc = DateTime.UtcNow;
            }
        }
        internal void Complete(string result)
        {
            lock (_gate) { if (_completed) return; _completed = true; Record(result); }
        }
        public void Dispose() => Complete("Uncertain");
    }
}
