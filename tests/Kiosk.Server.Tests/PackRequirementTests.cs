using System.Collections.Concurrent;
using KioskClinicaPC.Core.Sync;
using KioskClinicaPC.Equipment;
using Xunit;

namespace Kiosk.Server.Tests;

public sealed class PackRequirementTests
{
    private sealed class Backend : IPackBackend, IPackRequirementBackend
    {
        public readonly Dictionary<string, PackRequirements> Requirements = [];
        public readonly Dictionary<string, PackNativeResult> Results = [];
        public readonly ConcurrentQueue<string> Events = new();
        public Func<string, Task>? BeforeVerification;
        public Action<string>? Installing;
        public int FeatureReads;
        public int InstalledVersion;

        public Task Preflight(PackItemResult item, string log, CancellationToken ct)
        {
            item.Requirements = Requirements.GetValueOrDefault(item.Application.Id) ?? PackRequirements.Empty;
            item.State = PackItemState.Pending;
            return Task.CompletedTask;
        }

        public Task<PackItemResult> ResolveRequirement(PackRequirement requirement, PackItemResult? selected, string logs, CancellationToken ct)
        {
            Events.Enqueue($"resolve:{requirement.Id}:{requirement.Minimum}");
            if (requirement.Id == "Vendor.Missing") throw new PackRequirementException("ManifestMissing", "Falta el manifiesto.");
            if (InstalledVersion > 0 && InstalledVersion >= int.Parse(requirement.Minimum ?? "0"))
                return Task.FromResult(new PackItemResult { Application = Application(requirement.Id), State = PackItemState.AlreadyInstalled });
            return Task.FromResult(selected ?? new PackItemResult
            {
                Application = Application(requirement.Id),
                Requirements = Requirements.GetValueOrDefault(requirement.Id) ?? PackRequirements.Empty
            });
        }

        public Task<IReadOnlySet<string>> EnabledWindowsFeatures(CancellationToken ct)
        {
            FeatureReads++;
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ValidFeature" });
        }

        public void ReportRequirement(PackItemResult requester, PackRequirement requirement, string outcome) =>
            Events.Enqueue($"report:{requester.Application.Id}:{requirement.Id}:{outcome}");

        public Task<PackNativeResult> ExecuteNative(PackItemResult item, string log, Action<PackProgress> progress, CancellationToken ct)
        {
            Events.Enqueue("install:" + item.Application.Id);
            Installing?.Invoke(item.Application.Id);
            return Task.FromResult(Results.GetValueOrDefault(item.Application.Id) ?? new(PackNativeDisposition.Succeeded, "Instalada"));
        }

        public async Task<PackVerificationResult> Verify(PackItemResult item, string log, CancellationToken ct)
        {
            if (BeforeVerification is { } wait) await wait(item.Application.Id).WaitAsync(ct);
            Events.Enqueue("verified:" + item.Application.Id);
            return new(true, "Verificada", item.Application.PinnedVersion);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_indirect_and_shared_requirement_is_verified_once_and_never_extends_the_total(bool selectRuntime)
    {
        var backend = new Backend { InstalledVersion = 2 };
        backend.Requirements["Vendor.Office"] = Packages(new PackRequirement("Vendor.Runtime", "3"));
        backend.Requirements["Vendor.Editor"] = Packages(new PackRequirement("Vendor.Runtime", "2"));
        backend.Requirements["Vendor.Runtime"] = Packages(new PackRequirement("Vendor.Library", "4"));
        var run = selectRuntime ? Create("Vendor.Office", "Vendor.Editor", "Vendor.Runtime") : Create("Vendor.Office", "Vendor.Editor");
        Assert.True(await Execute(run, backend));
        var events = backend.Events.ToList();
        Assert.Single(events, x => x == "install:Vendor.Runtime");
        Assert.True(events.IndexOf("verified:Vendor.Library") < events.IndexOf("install:Vendor.Runtime"));
        Assert.True(events.IndexOf("verified:Vendor.Runtime") < events.IndexOf("install:Vendor.Office"));
        Assert.True(events.IndexOf("verified:Vendor.Runtime") < events.IndexOf("install:Vendor.Editor"));
        Assert.Contains("report:Vendor.Editor:Vendor.Runtime:AlreadyVerified", events);
        Assert.Equal(selectRuntime ? 3 : 2, run.Items.Count);
        Assert.Equal(selectRuntime ? 1 : 2, run.AuxiliaryItems.Count);
        Assert.Equal(0, backend.FeatureReads);
    }

    [Fact]
    public async Task Independent_work_starts_while_the_runtime_waits_for_verification()
    {
        var backend = new Backend();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var independent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Installing = id => { if (id == "Vendor.Independent") independent.TrySetResult(); };
        backend.Requirements["Vendor.Office"] = Packages(new PackRequirement("Vendor.Runtime"));
        backend.BeforeVerification = id =>
        {
            if (id != "Vendor.Runtime") return Task.CompletedTask;
            verifying.TrySetResult();
            return gate.Task;
        };
        var run = Create("Vendor.Office", "Vendor.Independent");
        var operation = Execute(run, backend, maxInFlight: 2);
        try
        {
            await verifying.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await independent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain("install:Vendor.Office", backend.Events);
        }
        finally { gate.TrySetResult(); }
        Assert.True(await operation);
    }

    [Fact]
    public async Task Absent_features_libraries_manifests_external_requirements_and_cycles_leave_only_affected_items_pending()
    {
        var backend = new Backend();
        backend.Requirements["Vendor.Disabled"] = new([], ["DisabledFeature"], [], []);
        backend.Requirements["Vendor.Library"] = new([], ["ValidFeature"], ["UnverifiableLibrary"], []);
        backend.Requirements["Vendor.External"] = new([], [], [], ["ExternalTool"]);
        backend.Requirements["Vendor.Orphan"] = Packages(new PackRequirement("Vendor.Missing"));
        backend.Requirements["Vendor.Cycle"] = Packages(new PackRequirement("Vendor.Indirect"));
        backend.Requirements["Vendor.Indirect"] = Packages(new PackRequirement("Vendor.Cycle"));
        var run = Create("Vendor.Disabled", "Vendor.Library", "Vendor.External", "Vendor.Orphan", "Vendor.Cycle", "Vendor.Independent");
        Assert.False(await Execute(run, backend));
        Assert.Equal(1, backend.FeatureReads);
        Assert.Equal(["install:Vendor.Independent"], backend.Events.Where(x => x.StartsWith("install:")).ToArray());
        Assert.All(run.Items.Take(5), item => Assert.Equal(PackItemState.Pending, item.State));
        Assert.Contains("DisabledFeature", run.Items[0].Message);
        Assert.Contains("UnverifiableLibrary", run.Items[1].Message);
        Assert.Contains("ExternalTool", run.Items[2].Message);
        Assert.Contains("Falta el manifiesto", run.Items[3].Message);
        Assert.Contains("circular", run.Items[4].Message);
        Assert.Empty(run.AuxiliaryItems);
    }

    [Theory]
    [InlineData(PackNativeDisposition.Failed, false, false)]
    [InlineData(PackNativeDisposition.Succeeded, true, true)]
    [InlineData(PackNativeDisposition.RestartToContinue, true, false)]
    [InlineData(PackNativeDisposition.Uncertain, false, false)]
    public async Task Native_outcomes_distinguish_restart_failure_and_uncertainty(
        PackNativeDisposition disposition, bool rebootRequired, bool complete)
    {
        var backend = new Backend();
        backend.Requirements["Vendor.Office"] = Packages(new PackRequirement("Vendor.Runtime"));
        backend.Results["Vendor.Runtime"] = new(disposition, "Resultado del instalador.", rebootRequired);
        var run = Create("Vendor.Office", "Vendor.Independent");
        var saved = new List<PackRun>();
        Assert.Equal(complete, await Execute(run, backend, saved.Add, maxInFlight: 1));
        Assert.Contains(saved, snapshot => snapshot.AuxiliaryItems.Any(x => x.State == PackItemState.Installing));
        Assert.Equal(complete, backend.Events.Contains("install:Vendor.Office"));
        Assert.Equal(disposition != PackNativeDisposition.Uncertain, backend.Events.Contains("install:Vendor.Independent"));
        Assert.Equal(rebootRequired, run.RebootRequired);
        Assert.Equal(disposition == PackNativeDisposition.RestartToContinue, run.WaitingForReboot);
        var selection = new PackCatalog(2, [Application("Vendor.Different")]);
        if (disposition == PackNativeDisposition.Uncertain)
        {
            Assert.Throws<NativeStateException>(() => PackResumePolicy.Create(selection, saved.Last(), false));
            Assert.Throws<NativeStateException>(() => PackResumePolicy.Create(selection,
                saved.First(x => x.AuxiliaryItems.Any(i => i.State == PackItemState.Installing)), false));
            run.AuxiliaryItems.Single().LastAttemptBootTimeUtc = run.HostBootTimeUtc.AddDays(-1);
            Assert.Empty(PackResumePolicy.Create(selection, run, false).AuxiliaryItems);
        }
        if (disposition == PackNativeDisposition.RestartToContinue)
        {
            var sameSelection = new PackCatalog(2, [Application("Vendor.Office")]);
            var resumed = PackResumePolicy.Create(sameSelection, run, true);
            var next = new Backend();
            Assert.False(await Execute(resumed, next));
            Assert.Empty(next.Events);
            Assert.True(resumed.WaitingForReboot);
            foreach (var attempted in run.Items.Concat(run.AuxiliaryItems))
                attempted.LastAttemptBootTimeUtc = run.HostBootTimeUtc.AddDays(-1);
            var rebooted = PackResumePolicy.Create(sameSelection, run, true);
            Assert.False(rebooted.WaitingForReboot);
            next.Requirements["Vendor.Office"] = Packages(new PackRequirement("Vendor.Runtime"));
            Assert.True(await Execute(rebooted, next));
            Assert.Contains("install:Vendor.Runtime", next.Events);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_requirements_need_no_extra_work_and_an_installed_runtime_needs_no_install(bool declareRuntime)
    {
        var backend = new Backend { InstalledVersion = 5 };
        if (declareRuntime) backend.Requirements["Vendor.Office"] = Packages(new PackRequirement("Vendor.Runtime", "4"));
        var run = Create("Vendor.Office");
        Assert.True(await Execute(run, backend));
        Assert.Empty(run.AuxiliaryItems);
        Assert.Equal(0, backend.FeatureReads);
        Assert.Equal(declareRuntime ? 1 : 0, backend.Events.Count(x => x.StartsWith("resolve:")));
        Assert.DoesNotContain("install:Vendor.Runtime", backend.Events);
    }

    private static PackApplication Application(string id) => new(id, id, id, "5");
    private static PackRun Create(params string[] ids) => new()
    {
        Items = ids.Select(id => new PackItemResult { Application = Application(id) }).ToList()
    };
    private static PackRequirements Packages(params PackRequirement[] packages) => new(packages, [], [], []);
    private static Task<bool> Execute(PackRun run, Backend backend, Action<PackRun>? save = null, int maxInFlight = 5) =>
        PackExecution.Run(run, backend, ".", null, save ?? (_ => { }), false, CancellationToken.None,
            options: new(MaxInFlight: maxInFlight));
}
