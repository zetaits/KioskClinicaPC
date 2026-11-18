using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Kiosk.EquipmentSetup;
using KioskClinicaPC.Equipment;
using Xunit;

namespace Kiosk.EquipmentSetup.Tests;

public sealed class PackDiagnosticJournalTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"pack-diagnostics-{Guid.NewGuid():N}");
    private static readonly EquipmentConfiguration Configuration = new("https://panel.example", "test-setup-key");

    [Theory]
    [InlineData(0, false, PackDiagnosticOutcome.Verified)]
    [InlineData(2, false, PackDiagnosticOutcome.Partial)]
    [InlineData(1, false, PackDiagnosticOutcome.Failed)]
    [InlineData(2, true, PackDiagnosticOutcome.Cancelled)]
    public async Task Pending_report_survives_a_disconnection_and_is_removed_after_acknowledgement(int exitCode,
        bool cancelled, PackDiagnosticOutcome outcome)
    {
        var run = NewRun();
        string? ready;
        using (var journal = PackDiagnosticJournal.Start(_directory, run)!)
        {
            journal.Add(new(DateTimeOffset.UtcNow, PackDiagnosticKind.NativeResult, "DownloadError", "Google.Chrome",
                Attempt: 1, HResult: unchecked((int)0x8A150011)));
            ready = journal.Finish(new EquipmentEvent("result", "raw message contains a secret", ExitCode: exitCode), cancelled);
        }
        Assert.NotNull(ready);
        using var offline = new HttpClient(new Stub(_ => throw new HttpRequestException("offline")));
        await PackDiagnosticJournal.SendPending(_directory, ready, Configuration, offline);
        Assert.True(File.Exists(ready));
        using var online = new HttpClient(new Stub(request =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.EndsWith(run.Id.ToString("N"), request.RequestUri!.AbsolutePath);
            Assert.Equal(Configuration.SetupKey, request.Headers.GetValues("X-Setup-Key").Single());
            string json = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.DoesNotContain("secret", json);
            var report = JsonSerializer.Deserialize<PackDiagnosticReport>(json, PackDiagnosticReport.Json)!;
            Assert.Equal(outcome, report.Outcome);
            Assert.Equal(exitCode, report.ExitCode);
            Assert.Equal(unchecked((int)0x8A150011), Assert.Single(report.Events).HResult);
            return new(HttpStatusCode.NoContent);
        }));
        await PackDiagnosticJournal.SendPending(_directory, ready, Configuration, online);
        Assert.False(File.Exists(ready));
    }

    [Fact]
    public async Task Recovery_keeps_active_journals_and_sends_abandoned_ones()
    {
        var run = NewRun();
        using var active = PackDiagnosticJournal.Start(_directory, NewRun())!;
        using (var abandoned = PackDiagnosticJournal.Start(_directory, run)!)
            abandoned.Add(new(DateTimeOffset.UtcNow, PackDiagnosticKind.Stage, "Requested",
                Stage: "Catalog", CatalogRevision: 12));
        int sent = 0;
        using var http = new HttpClient(new Stub(request =>
        {
            sent++;
            var report = JsonSerializer.Deserialize<PackDiagnosticReport>(
                request.Content!.ReadAsStringAsync().GetAwaiter().GetResult(), PackDiagnosticReport.Json)!;
            Assert.Equal(run.Id, report.Run.Id);
            Assert.Equal(PackDiagnosticOutcome.Interrupted, report.Outcome);
            Assert.Equal(12, report.CatalogRevision);
            return new(HttpStatusCode.NoContent);
        }));
        await PackDiagnosticJournal.SendPending(_directory, null, Configuration, http);
        Assert.Equal(1, sent);
        Assert.Single(Directory.GetFiles(_directory, "*.open"));
    }

    private static PackDiagnosticRun NewRun() => new(Guid.NewGuid(), DateTimeOffset.UtcNow, "1.5.14", "1.5.14", "10.0.26100");
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
