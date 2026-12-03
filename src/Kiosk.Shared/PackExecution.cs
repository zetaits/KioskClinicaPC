using System.Diagnostics;
using System.Threading.Channels;

namespace KioskClinicaPC.Core.Sync;

public interface IPackBackend
{
    Task Preflight(PackItemResult item, string log, CancellationToken ct);
    Task<PackNativeResult> ExecuteNative(PackItemResult item, string log, Action<PackProgress> progress, CancellationToken ct);
    Task<PackVerificationResult> Verify(PackItemResult item, string log, CancellationToken ct);
}

public interface IPackDeferredBackend
{
    Task<PackNativeResult> ExecuteDeferred(PackItemResult item, string log, Action<PackProgress> progress, CancellationToken ct);
}

/// <summary>Checks the entire immutable selection before installing. Never retries an ambiguous native install.</summary>
public static class PackExecution
{
    public static async Task<bool> Run(PackRun run, IPackBackend engine, string logs,
        Action<PackRun>? changed, Action<PackRun> save, bool preflight, CancellationToken ct,
        Func<Task<bool>>? beforeInstall = null, bool allowPartial = false, TimeSpan? preflightTimeout = null,
        PackExecutionOptions? options = null, Action<TimeSpan>? executionTiming = null, Action<TimeSpan>? preflightTiming = null)
    {
        options ??= new();
        if (options.MaxInFlight is < 1 or > 5 || options.NativeTimeout <= TimeSpan.Zero || options.VerificationTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options));
        long checkingStarted = Stopwatch.GetTimestamp();
        bool blocked = false;
        foreach (var item in run.Items)
        {
            ct.ThrowIfCancellationRequested();
            bool uncertain = item.RequiresRebootBeforeRetry || item.State is PackItemState.Installing or PackItemState.VerificationPending;
            var currentBoot = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
            bool sameBoot = Math.Abs((currentBoot - (item.LastAttemptBootTimeUtc ?? run.HostBootTimeUtc)).TotalMinutes) < 1;
            if (item.WaitingForPrerequisiteReboot && sameBoot)
            {
                item.State = PackItemState.Pending;
                item.Message = PackRun.RestartToContinueMessage;
                changed?.Invoke(run.Copy());
                continue;
            }
            if (item.WaitingForPrerequisiteReboot) item.RebootRequired = false;
            item.WaitingForPrerequisiteReboot = false;
            // A reboot ends a previous native installer. Clear its stale guard before
            // checking, even when this new check rejects an unrelated scope/version.
            // Preflight can still set a fresh guard if it finds an active installer.
            item.RequiresRebootBeforeRetry = uncertain && sameBoot;
            item.State = PackItemState.Checking; item.Phase = null; changed?.Invoke(run.Copy());
            var working = Copy(item);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(preflightTimeout ?? TimeSpan.FromMinutes(5));
            Task? check = null;
            try
            {
                check = engine.Preflight(working, Path.Combine(logs, item.Application.Id + ".log"), timeout.Token);
                await check.WaitAsync(timeout.Token);
                ct.ThrowIfCancellationRequested();
                Apply(working, item);
                if (uncertain && sameBoot && !item.Verified)
                    throw new InvalidOperationException("Instalación anterior interrumpida: puede seguir activa. Reinicia manualmente y reabre el instalador antes de reintentar.");
                item.RequiresRebootBeforeRetry = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                blocked = true; item.State = PackItemState.Failed;
                item.Message = "La comprobación previa no respondió dentro del tiempo permitido. Reintenta esta aplicación más tarde.";
            }
            catch (Exception ex)
            {
                // A completed check may have detected a real active installer before failing.
                // Never publish mutations from a timed-out or cancelled operation.
                if (check is null || check.IsCompleted) Apply(working, item);
                blocked = true; item.State = PackItemState.Failed; item.Message = ex.Message;
                if (item.RequiresRebootBeforeRetry) item.LastAttemptBootTimeUtc = currentBoot;
            }
            finally
            {
                if (check is { IsCompleted: false }) _ = Observe(check);
            }
            changed?.Invoke(run.Copy());
        }
        PackRequirementGraph? graph = null;
        if (!preflight && engine is IPackRequirementBackend requirements &&
            !run.Items.Any(item => item.RequiresRebootBeforeRetry) &&
            run.Items.Any(item => item.State == PackItemState.Pending && !item.WaitingForPrerequisiteReboot &&
                (item.RequirementError is not null || item.Requirements.Any)))
        {
            graph = await PackRequirementGraph.Build(run, requirements, logs, ct);
            changed?.Invoke(run.Copy());
        }
        if (!preflight) save(run.Copy());
        preflightTiming?.Invoke(Stopwatch.GetElapsedTime(checkingStarted));
        if (run.AuxiliaryItems.Any(item => item.RequiresRebootBeforeRetry) || graph is not null &&
            run.Items.Any(item => item.RequiresRebootBeforeRetry)) return false;
        if (preflight) return !blocked;
        // Partial runs only skip definite preflight failures. An active or uncertain native installer still blocks the entire queue.
        if (blocked && (!allowPartial || run.Items.Any(x => x.RequiresRebootBeforeRetry) ||
            (run.Definition is null && !run.Items.Any(x => x.State == PackItemState.Pending || x.Verified)))) return false;
        if (beforeInstall != null && !await beforeInstall()) return false;
        long start = Stopwatch.GetTimestamp();
        try
        {
            return await Pipeline(run, engine, logs, changed, save, options, graph, ct);
        }
        finally { executionTiming?.Invoke(Stopwatch.GetElapsedTime(start)); }
    }

    private sealed record Update(int Index, PackProgress? Progress = null, PackNativeResult? Native = null,
        PackVerificationResult? Verification = null, bool Stop = false);

    private static async Task<bool> Pipeline(PackRun run, IPackBackend engine, string logs,
        Action<PackRun>? changed, Action<PackRun> save, PackExecutionOptions options, PackRequirementGraph? graph, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var updates = Channel.CreateUnbounded<Update>(new() { SingleReader = true });
        using var cancellation = ct.Register(() => updates.Writer.TryWrite(new(-1, Stop: true)));
        var work = run.Items.Concat(run.AuxiliaryItems.Where(x => graph?.IsAuxiliaryWork(x) == true)).ToList();
        var pending = Enumerable.Range(0, work.Count).Where(i =>
            work[i].State == PackItemState.Pending && !work[i].WaitingForPrerequisiteReboot)
            .OrderByDescending(i => graph?.IsRequired(work[i]) == true)
            .ThenBy(i => work[i].Application.Order).ThenBy(i => i).ToList();
        var native = new HashSet<int>();
        var verification = new Queue<int>();
        int? verifying = null;
        int inFlight = 0;
        var lastProgress = new Dictionary<int, long>();
        var tasks = new List<Task>();
        var deferred = new Queue<int>();
        void Publish(bool persist)
        {
            // Consumers may dispatch asynchronously or retain snapshots. Never expose the mutable run.
            if (persist) save(run.Copy());
            changed?.Invoke(run.Copy());
        }
        void Fill()
        {
            while (!stop.IsCancellationRequested && pending.Count > 0 && inFlight < options.MaxInFlight)
            {
                // Process already available outcomes before admitting more native work.
                if (updates.Reader.TryPeek(out _)) break;
                int index = pending.FirstOrDefault(i => graph?.CanRun(work[i]) != false, -1);
                if (index < 0) break;
                pending.Remove(index);
                var item = work[index];
                item.State = PackItemState.Installing; item.Phase = PackItemPhase.Queued;
                item.NativeInstallSucceeded = false; item.Message = "En cola de WinGet";
                item.LastAttemptBootTimeUtc = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
                graph?.Starting(item);
                Publish(true); // Crash protection precedes the COM call, including queued downloads.
                native.Add(index); inFlight++;
                tasks.Add(Execute(index, item.Copy()));
            }
        }
        void StartVerification()
        {
            if (verifying is not null || verification.Count == 0) return;
            int index = verification.Dequeue(); verifying = index;
            var item = work[index]; item.Phase = PackItemPhase.Verifying;
            item.Message = "Verificando versión y ámbito…"; Publish(true);
            tasks.Add(Check(index, item.Copy()));
        }
        async Task Execute(int index, PackItemResult item)
        {
            PackNativeResult result;
            Task<PackNativeResult>? operation = null;
            using var timeout = new CancellationTokenSource(options.NativeTimeout ?? TimeSpan.FromMinutes(60));
            using var backendCancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, timeout.Token);
            try
            {
                if (stop.IsCancellationRequested) result = new(PackNativeDisposition.NotStarted, "Cancelado antes de iniciar WinGet.");
                else
                {
                    operation = engine.ExecuteNative(item, Path.Combine(logs, item.Application.Id + ".log"),
                        progress => updates.Writer.TryWrite(new(index, Progress: progress)), backendCancel.Token);
                    // Cancellation stops admission/queued work. A native installer already running must drain.
                    result = await operation.WaitAsync(timeout.Token);
                }
            }
            catch (Exception ex)
            {
                result = new(PackNativeDisposition.Uncertain, ex is OperationCanceledException
                    ? "Cancelado o tiempo agotado. El instalador puede seguir activo; la cola se detiene."
                    : "Se perdió el resultado de WinGet; se detiene la cola antes de reintentar.");
            }
            finally { if (operation is { IsCompleted: false }) _ = Observe(operation); }
            if (result.Disposition == PackNativeDisposition.Uncertain) stop.Cancel();
            updates.Writer.TryWrite(new(index, Native: result));
        }
        async Task Check(int index, PackItemResult item)
        {
            PackVerificationResult result;
            Task<PackVerificationResult>? check = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.VerificationTimeout ?? TimeSpan.FromMinutes(2));
            try
            {
                timeout.Token.ThrowIfCancellationRequested();
                check = engine.Verify(item, Path.Combine(logs, item.Application.Id + ".log"), timeout.Token);
                result = await check.WaitAsync(timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                result = new(false, ex is OperationCanceledException
                    ? "La verificación se canceló o agotó su tiempo. WinGet había terminado; queda pendiente de revisión."
                    : "No se pudo comprobar la versión y el ámbito tras finalizar WinGet. Revisar antes de reintentar.");
            }
            finally { if (check is { IsCompleted: false }) _ = Observe(check); }
            updates.Writer.TryWrite(new(index, Verification: result));
        }
        async Task RunDeferred(int index, IPackDeferredBackend fallback)
        {
        var item = work[index];
        item.State = PackItemState.Installing; item.Phase = PackItemPhase.Downloading;
        item.Message = "Descargando instalador oficial…"; Publish(true);
        PackNativeResult result;
        try
        {
            result = await fallback.ExecuteDeferred(item.Copy(), Path.Combine(logs, item.Application.Id + ".log"),
                progress => { item.Phase = progress.Phase; item.Message = progress.Message; Publish(true); }, ct);
        }
        catch (Exception ex)
        {
            result = new(PackNativeDisposition.Failed,
                ex is OperationCanceledException ? "Descarga cancelada." : "No se pudo preparar el instalador oficial.");
        }
        item.RebootRequired |= result.RebootRequired;
        item.Message = result.Message; item.Phase = null;
        if (result.Disposition == PackNativeDisposition.Succeeded)
        {
            item.NativeInstallSucceeded = true; item.State = PackItemState.VerificationPending;
            item.Phase = PackItemPhase.Verifying; item.Message = "Verificando versión y ámbito…"; Publish(true);
            using var verifyTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            verifyTimeout.CancelAfter(options.VerificationTimeout ?? TimeSpan.FromMinutes(2));
            try
            {
                var verified = await engine.Verify(item.Copy(), Path.Combine(logs, item.Application.Id + ".log"), verifyTimeout.Token)
                    .WaitAsync(verifyTimeout.Token);
                item.State = verified.Verified ? PackItemState.Succeeded : PackItemState.VerificationPending;
                item.InstalledVersion = verified.InstalledVersion; item.Message = verified.Message;
                item.RequiresRebootBeforeRetry = !verified.Verified;
            }
            catch (Exception)
            {
                item.State = PackItemState.VerificationPending;
                item.Message = "El instalador terminó, pero no se pudo verificar Chrome. Revisa antes de reintentar.";
                item.RequiresRebootBeforeRetry = true;
            }
        }
        else if (result.Disposition == PackNativeDisposition.Uncertain)
        {
            item.State = PackItemState.VerificationPending; item.RequiresRebootBeforeRetry = true;
            stop.Cancel();
        }
        else { item.State = PackItemState.Failed; item.RequiresRebootBeforeRetry = false; }
        item.Phase = null; Publish(true);
        }
        try
        {
            Fill();
            while (true)
            {
                if (inFlight == 0 && !updates.Reader.TryPeek(out _))
                {
                    if (stop.IsCancellationRequested || engine is not IPackDeferredBackend fallback || !deferred.TryDequeue(out int next))
                        break;
                    await RunDeferred(next, fallback);
                    Fill();
                    continue;
                }
                var update = await updates.Reader.ReadAsync();
                if (update.Stop) { stop.Cancel(); continue; }
                var item = work[update.Index];
                if (update.Progress is { } progress && native.Contains(update.Index))
                {
                    if (item.Phase is { } phase && progress.Phase < phase) continue;
                    bool transition = item.Phase != progress.Phase;
                    long now = Stopwatch.GetTimestamp();
                    if (!transition && lastProgress.TryGetValue(update.Index, out long previous) &&
                        Stopwatch.GetElapsedTime(previous, now) < TimeSpan.FromMilliseconds(250)) continue;
                    item.Phase = progress.Phase; item.Message = progress.Message; lastProgress[update.Index] = now;
                    Publish(transition);
                }
                else if (update.Native is { } result && native.Remove(update.Index))
                {
                    item.RebootRequired |= result.RebootRequired; item.Message = result.Message; item.Phase = null;
                    switch (result.Disposition)
                    {
                        case PackNativeDisposition.Succeeded:
                            item.NativeInstallSucceeded = true; item.State = PackItemState.VerificationPending;
                            item.Phase = PackItemPhase.WaitingVerification; item.Message = "WinGet terminó; esperando verificación.";
                            verification.Enqueue(update.Index); break;
                        case PackNativeDisposition.AlreadyInstalled:
                            item.State = PackItemState.AlreadyInstalled; item.InstalledVersion = result.InstalledVersion;
                            item.RequiresRebootBeforeRetry = false; inFlight--; break;
                        case PackNativeDisposition.Uncertain:
                            item.State = PackItemState.VerificationPending; item.RequiresRebootBeforeRetry = true;
                            stop.Cancel(); inFlight--; break;
                        case PackNativeDisposition.NotStarted:
                            item.State = PackItemState.Pending; item.RequiresRebootBeforeRetry = false; inFlight--; break;
                        case PackNativeDisposition.Deferred:
                            item.State = PackItemState.Pending; item.RequiresRebootBeforeRetry = false;
                            deferred.Enqueue(update.Index); inFlight--; break;
                        case PackNativeDisposition.RestartToContinue:
                            item.State = PackItemState.Pending; item.WaitingForPrerequisiteReboot = true;
                            item.RequiresRebootBeforeRetry = false; inFlight--; break;
                        default:
                            item.State = PackItemState.Failed; item.RequiresRebootBeforeRetry = false; inFlight--; break;
                    }
                    Publish(true);
                }
                else if (update.Verification is { } verified && verifying == update.Index)
                {
                    item.State = verified.Verified ? PackItemState.Succeeded : PackItemState.VerificationPending;
                    item.InstalledVersion = verified.InstalledVersion; item.Message = verified.Message; item.Phase = null;
                    item.RequiresRebootBeforeRetry = !verified.Verified;
                    verifying = null; inFlight--; Publish(true);
                    // A failed read after confirmed native success does not stop independent applications.
                }
                StartVerification(); Fill();
            }
            foreach (int index in deferred)
            {
                work[index].State = stop.IsCancellationRequested ? PackItemState.Pending : PackItemState.Failed;
                work[index].Message = stop.IsCancellationRequested
                    ? "Cancelado antes de iniciar el instalador alternativo."
                    : "No hay instalador alternativo disponible.";
                Publish(true);
            }
            graph?.Finish();
            if (graph is not null) Publish(true);
            return !ct.IsCancellationRequested && run.Complete;
        }
        finally
        {
            stop.Cancel(); updates.Writer.TryComplete();
            // A persistence/progress consumer failure must still drain native work before the worker exits.
            await Task.WhenAll(tasks);
        }
    }

    private static PackItemResult Copy(PackItemResult item)
    {
        return item.Copy();
    }
    private static void Apply(PackItemResult source, PackItemResult target)
    {
        target.Application = source.Application;
        target.Requirements = source.Requirements;
        target.ValidatedInstaller = source.ValidatedInstaller;
        target.RequirementError = source.RequirementError;
        target.ResolveLatest = source.ResolveLatest;
        target.ResolvedChannel = source.ResolvedChannel;
        target.ResolutionNote = source.ResolutionNote;
        target.InstalledVersion = source.InstalledVersion;
        target.State = source.State;
        target.Phase = source.Phase;
        target.NativeInstallSucceeded = source.NativeInstallSucceeded;
        target.Message = source.Message;
        target.RebootRequired = source.RebootRequired;
        target.RequiresRebootBeforeRetry = source.RequiresRebootBeforeRetry;
        target.LastAttemptBootTimeUtc = source.LastAttemptBootTimeUtc;
    }
    private static async Task Observe(Task check)
    {
        try { await check; }
        catch { /* Detached operation owns a copy; its late result must not be published. */ }
    }
}
