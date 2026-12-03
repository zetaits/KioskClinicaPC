namespace KioskClinicaPC.Core.Sync;

public sealed record PackRequirement(string Id, string? Minimum = null);
public sealed record PackInstallerTraits(string Architecture, string Type, string Locale, string OuterType);

public sealed record PackRequirements(
    IReadOnlyList<PackRequirement> Packages, IReadOnlyList<string> WindowsFeatures,
    IReadOnlyList<string> WindowsLibraries, IReadOnlyList<string> External)
{
    public static PackRequirements Empty { get; } = new([], [], [], []);
    public bool Any => Packages.Count + WindowsFeatures.Count + WindowsLibraries.Count + External.Count > 0;
}

public interface IPackRequirementBackend
{
    Task<IReadOnlySet<string>> EnabledWindowsFeatures(CancellationToken ct);
    Task<PackItemResult> ResolveRequirement(PackRequirement requirement, PackItemResult? selected, string logs, CancellationToken ct);
    void ReportRequirement(PackItemResult requester, PackRequirement requirement, string outcome);
}

public sealed class PackRequirementException(string reason, string message) : InvalidOperationException(message)
{
    public string Reason { get; } = reason;
}

internal sealed class PackRequirementGraph(PackRun run, IPackRequirementBackend backend, string logs)
{
    private readonly Dictionary<PackItemResult, List<(PackRequirement Requirement, PackItemResult Item)>> _edges = [];
    private readonly Dictionary<PackItemResult, string> _blocked = [];
    private readonly Dictionary<string, PackItemResult> _auxiliary = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _required = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(PackItemResult Requester, PackRequirement Requirement)> _alreadyInstalled = [];
    private readonly Dictionary<(string Id, string? Minimum), Task<PackItemResult>> _resolution = [];
    private Task<IReadOnlySet<string>>? _features;

    public static async Task<PackRequirementGraph> Build(PackRun run, IPackRequirementBackend backend, string logs, CancellationToken ct)
    {
        var graph = new PackRequirementGraph(run, backend, logs);
        foreach (var item in run.Items.Where(x => x.State == PackItemState.Pending && !x.WaitingForPrerequisiteReboot))
            await graph.Visit(item, new(StringComparer.OrdinalIgnoreCase), ct);
        var reachable = new HashSet<PackItemResult>();
        foreach (var item in run.Items) graph.Include(item, reachable);
        graph.OrderSharedUpgrades(reachable);
        foreach (var requester in reachable)
            foreach (var (_, dependency) in graph._edges.GetValueOrDefault(requester) ?? [])
                graph._required.Add(dependency.Application.WingetId);
        run.AuxiliaryItems.RemoveAll(x => !x.RequiresRebootBeforeRetry && !x.RebootRequired && !x.WaitingForPrerequisiteReboot);
        foreach (var item in graph._auxiliary.Values.Where(reachable.Contains))
        {
            run.AuxiliaryItems.RemoveAll(x => StringComparer.OrdinalIgnoreCase.Equals(x.Application.WingetId, item.Application.WingetId));
            run.AuxiliaryItems.Add(item);
        }
        foreach (var (item, message) in graph._blocked) item.Message = message;
        return graph;
    }

    private void OrderSharedUpgrades(HashSet<PackItemResult> reachable)
    {
        var upgrades = reachable.Where(x => x.State == PackItemState.Pending && !x.WaitingForPrerequisiteReboot)
            .ToDictionary(x => x.Application.WingetId, StringComparer.OrdinalIgnoreCase);
        foreach (var (requester, requirement) in _alreadyInstalled)
        {
            if (!reachable.Contains(requester) || !upgrades.TryGetValue(requirement.Id, out var upgrade) ||
                DependsOn(upgrade, requester, [])) continue;
            _edges[requester].Add((requirement, upgrade));
        }
    }

    private bool DependsOn(PackItemResult item, PackItemResult target, HashSet<PackItemResult> seen) =>
        item == target || seen.Add(item) && _edges.TryGetValue(item, out var edges) &&
            edges.Any(edge => DependsOn(edge.Item, target, seen));

    private void Include(PackItemResult item, HashSet<PackItemResult> reachable)
    {
        if (_blocked.ContainsKey(item) || !reachable.Add(item)) return;
        foreach (var (_, dependency) in _edges.GetValueOrDefault(item) ?? []) Include(dependency, reachable);
    }

    public bool IsRequired(PackItemResult item) => _required.Contains(item.Application.WingetId);
    public bool IsAuxiliaryWork(PackItemResult item) => _auxiliary.GetValueOrDefault(item.Application.WingetId) == item;
    public bool CanRun(PackItemResult item) => !_blocked.ContainsKey(item) &&
        (!_edges.TryGetValue(item, out var edges) || edges.All(x => x.Item.Verified));

    public void Starting(PackItemResult dependency)
    {
        foreach (var (item, edges) in _edges)
            if (item.State == PackItemState.Pending && !_blocked.ContainsKey(item) && edges.Any(x => x.Item == dependency))
                item.Message = $"{item.Application.DisplayName} requiere {dependency.Application.DisplayName}. Instalando…";
    }

    public void Finish()
    {
        var visited = new HashSet<PackItemResult>();
        foreach (var item in run.Items) Finish(item, visited);
    }

    private void Finish(PackItemResult item, HashSet<PackItemResult> visited)
    {
        if (!visited.Add(item)) return;
        if (_edges.TryGetValue(item, out var edges))
        {
            foreach (var (requirement, dependency) in edges)
            {
                Finish(dependency, visited);
                item.RebootRequired |= dependency.RebootRequired;
                backend.ReportRequirement(item, requirement, dependency.Verified
                    ? dependency.RebootRequired ? "VerifiedWithRestart" : "Verified"
                    : dependency.WaitingForPrerequisiteReboot ? "RestartToContinue"
                    : dependency.State == PackItemState.Failed ? "Failed"
                    : dependency.NativeInstallSucceeded && dependency.RequiresRebootBeforeRetry ? "VerificationPending"
                    : dependency.RequiresRebootBeforeRetry ? "Uncertain"
                    : dependency.State == PackItemState.Pending && !_blocked.ContainsKey(dependency) ? "Pending" : "Blocked");
                if (dependency.Verified || item.State != PackItemState.Pending) continue;
                if (dependency.WaitingForPrerequisiteReboot)
                {
                    item.WaitingForPrerequisiteReboot = true;
                    item.LastAttemptBootTimeUtc = dependency.LastAttemptBootTimeUtc;
                }
                item.Message = $"{item.Application.DisplayName} requiere {dependency.Application.DisplayName}. {dependency.Message}";
            }
        }
        if (item.State == PackItemState.Pending && _blocked.TryGetValue(item, out string? reason))
            item.Message = reason;
    }

    private async Task Visit(PackItemResult item, HashSet<string> path, CancellationToken ct)
    {
        if (_edges.ContainsKey(item) || item.Verified) return;
        var edges = new List<(PackRequirement, PackItemResult)>();
        _edges.Add(item, edges);
        path.Add(item.Application.WingetId);
        try
        {
            if (item.RequirementError is { } problem) throw problem;
            if (item.WaitingForPrerequisiteReboot) return;
            var requirements = item.Requirements;
            foreach (string name in requirements.WindowsLibraries)
                Reject(item, name, "WindowsLibraryUnverified", $"No se puede verificar la biblioteca de Windows «{name}».");
            foreach (string name in requirements.External)
                Reject(item, name, "ExternalUnverified", $"No se puede verificar la dependencia externa «{name}».");
            if (requirements.WindowsFeatures.Count != 0)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                try
                {
                    _features ??= backend.EnabledWindowsFeatures(timeout.Token);
                    var enabled = await _features.WaitAsync(timeout.Token);
                    foreach (string feature in requirements.WindowsFeatures)
                        if (!enabled.Contains(feature))
                            Reject(item, feature, "WindowsFeatureMissing", $"Activa la característica de Windows «{feature}» y reanuda.");
                        else backend.ReportRequirement(item, new(feature), "WindowsFeatureEnabled");
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    foreach (string feature in requirements.WindowsFeatures)
                        Reject(item, feature, "WindowsFeatureUnverified", $"No se puede verificar la característica de Windows «{feature}».");
                }
            }
            foreach (var requirement in requirements.Packages)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var selected = run.Items.FirstOrDefault(x => SamePackage(x, requirement.Id));
                    var known = selected ?? _auxiliary.GetValueOrDefault(requirement.Id)
                        ?? run.AuxiliaryItems.FirstOrDefault(x => x.WaitingForPrerequisiteReboot && SamePackage(x, requirement.Id));
                    if (path.Count >= 64)
                        throw new PackRequirementException("DependencyDepthExceeded", $"La cadena de requisitos supera el límite al llegar a {requirement.Id}.");
                    if (path.Contains(requirement.Id))
                        throw new PackRequirementException("DependencyCycle", $"Dependencia circular con {requirement.Id}.");
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromMinutes(2));
                    var key = (requirement.Id.ToUpperInvariant(), requirement.Minimum);
                    if (!_resolution.TryGetValue(key, out var resolution))
                    {
                        resolution = backend.ResolveRequirement(requirement, known, logs, timeout.Token).WaitAsync(timeout.Token);
                        _resolution.Add(key, resolution);
                    }
                    var dependency = await resolution;
                    if (dependency.RequiresRebootBeforeRetry)
                    {
                        if (selected is not null)
                        {
                            selected.RequiresRebootBeforeRetry = true;
                            selected.LastAttemptBootTimeUtc = dependency.LastAttemptBootTimeUtc;
                        }
                        else if (!run.AuxiliaryItems.Contains(dependency)) run.AuxiliaryItems.Add(dependency);
                        throw new PackRequirementException("InstallerActive", $"WinGet todavía tiene una instalación activa de {requirement.Id}.");
                    }
                    if (dependency.Verified)
                    {
                        backend.ReportRequirement(item, requirement, "AlreadyVerified");
                        _alreadyInstalled.Add((item, requirement));
                        item.RebootRequired |= dependency.RebootRequired;
                        continue;
                    }
                    if (selected is null) _auxiliary[requirement.Id] = dependency;
                    backend.ReportRequirement(item, requirement, "Queued");
                    await Visit(dependency, path, ct);
                    edges.Add((requirement, dependency));
                    if (_blocked.TryGetValue(dependency, out string? reason))
                        throw new PackRequirementException("DependencyBlocked", reason);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    backend.ReportRequirement(item, requirement, ex is PackRequirementException failure ? failure.Reason : "DependencyUnavailable");
                    _blocked.TryAdd(item, $"{item.Application.DisplayName} requiere {requirement.Id}. {ex.Message}");
                    if (ex is PackRequirementException { Reason: "InstallerActive" }) return;
                }
            }
        }
        catch (PackRequirementException ex)
        {
            backend.ReportRequirement(item, new(item.Application.WingetId), ex.Reason);
            _blocked.TryAdd(item, ex.Message);
        }
        finally { path.Remove(item.Application.WingetId); }
    }

    private void Reject(PackItemResult item, string name, string status, string message)
    {
        backend.ReportRequirement(item, new(name), status);
        _blocked.TryAdd(item, message);
    }

    private static bool SamePackage(PackItemResult item, string id) =>
        StringComparer.OrdinalIgnoreCase.Equals(item.Application.WingetId, id);
}
