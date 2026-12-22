using Acre.Certificates;
using Acre.Data;
using Acre.Directory;
using Acre.Localization;
using Acre.Notifications;
using Acre.Organization;
using Acre.Reviews;
using Acre.SingleSignOn;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Runtime.ExceptionServices;

namespace Acre.Infrastructure;

public sealed class WorkerPulse(TimeProvider time)
{
    // Longer than the slowest normal pass: owner warming (45 s) plus a directory-heavy reconcile.
    private static readonly TimeSpan Cutoff = TimeSpan.FromMinutes(5);
    private long schedule;
    private long outbox;

    public void Schedule() => Interlocked.Exchange(ref schedule, time.GetUtcNow().UtcTicks);
    public void Outbox() => Interlocked.Exchange(ref outbox, time.GetUtcNow().UtcTicks);
    public bool IsReady
    {
        get
        {
            var cutoff = (time.GetUtcNow() - Cutoff).UtcTicks;
            return Interlocked.Read(ref schedule) >= cutoff && Interlocked.Read(ref outbox) >= cutoff;
        }
    }
}

/// <summary>
/// Background loops: scheduling and reconciliation, outbox delivery, directory synchronization, the access of people signed in
/// through a provider, retention, the daily
/// membership export and the
/// HTTPS certificate (renewal, expiry alerts and changes made by the recovery command).
/// Each pass runs in its own scope. Web requests wake the scheduler and directory loops through <see cref="WorkerSignal"/>.
/// </summary>
public sealed class AcreWorker(IServiceScopeFactory scopes, WorkerPulse pulse, WorkerSignal signal, TimeProvider time,
    ILogger<AcreWorker> log) : BackgroundService
{
    /// <summary>Whether synchronizations cut off by the last shutdown were closed. Only the directory loop uses it.</summary>
    private bool recovered;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        LoopAsync("scheduler", ScheduleAsync, ct => signal.WaitReconcileAsync(TimeSpan.FromSeconds(30), ct), pulse.Schedule, stoppingToken),
        LoopAsync("outbox", (sp, ct) => sp.GetRequiredService<OutboxDelivery>().TickAsync(ct),
            ct => Task.Delay(TimeSpan.FromSeconds(5), time, ct), pulse.Outbox, stoppingToken),
        LoopAsync("directory", SynchronizeAsync,
            ct => signal.WaitSyncAsync(TimeSpan.FromSeconds(20), ct), null, stoppingToken),
        LoopAsync("access", (sp, ct) => sp.GetRequiredService<SsoService>().RecheckAsync(ct),
            ct => signal.WaitAccessAsync(TimeSpan.FromMinutes(1), ct), null, stoppingToken),
        LoopAsync("retention", RetainAsync, ct => Task.Delay(TimeSpan.FromHours(24), time, ct), null, stoppingToken),
        LoopAsync("exports", (sp, ct) => sp.GetRequiredService<Acre.Administration.MembershipExports>().RunDueAsync(ct),
            ct => Task.Delay(TimeSpan.FromMinutes(15), time, ct), null, stoppingToken),
        LoopAsync("certificates", (sp, ct) => sp.GetRequiredService<CertificateService>().MaintainAsync(ct),
            ct => Task.Delay(TimeSpan.FromMinutes(5), time, ct), null, stoppingToken));

    private async Task SynchronizeAsync(IServiceProvider services, CancellationToken ct)
    {
        var directories = services.GetRequiredService<DirectoryService>();
        if (!recovered)
        {
            await directories.RecoverInterruptedAsync(ct);
            recovered = true;
        }
        await directories.RunDueAsync(ct);
    }

    private Task ScheduleAsync(IServiceProvider services, CancellationToken ct) => ThenDigestAsync(services, PlanAsync, ct);

    private static async Task PlanAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<AcreDb>();
        await using (var tx = await db.WriteAsync(ct))
        {
            await services.GetRequiredService<OwnershipMonitor>().SummarizeAsync(ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        await services.GetRequiredService<ReviewService>().TickAsync(ct);
    }

    /// <summary>
    /// Runs the scheduler pass, then queues the alert digest even when the pass failed: a scheduler that keeps failing
    /// must not also silence reported issues, overdue reviews and its own alert. The pass's error is rethrown afterwards.
    /// </summary>
    internal async Task ThenDigestAsync(IServiceProvider services, Func<IServiceProvider, CancellationToken, Task> pass, CancellationToken ct)
    {
        ExceptionDispatchInfo? failure = null;
        try { await pass(services, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { failure = ExceptionDispatchInfo.Capture(ex); }
        try
        {
            // A scope of its own: a failed pass can leave its context with half-applied changes.
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
            await using var tx = await db.WriteAsync(ct);
            await scope.ServiceProvider.GetRequiredService<AlertService>().QueueDigestAsync(ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (failure is not null && !ct.IsCancellationRequested)
        {
            // Most likely the same cause; the pass's own error is the one to report.
            log.LogWarning("The alert digest could not be queued either ({ErrorType}).", Describe(ex));
        }
        failure?.Throw();
    }

    private async Task LoopAsync(string name, Func<IServiceProvider, CancellationToken, Task> act, Func<CancellationToken, Task> wait,
        Action? heartbeat, CancellationToken ct)
    {
        var mayHaveAlert = true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using (var scope = scopes.CreateAsyncScope())
                    await act(scope.ServiceProvider, ct);
                heartbeat?.Invoke();
                if (mayHaveAlert)
                {
                    await ReportAsync(name, null, ct);
                    mayHaveAlert = false;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                var error = Describe(ex);
                log.LogError("Acre worker {Worker} failed ({ErrorType}).", name, error);
                mayHaveAlert = true;
                try { await ReportAsync(name, new Msg("alert.worker", new Msg($"worker.{name}"), error), ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception alertError) { log.LogWarning("Could not record a worker alert ({ErrorType}).", alertError.GetType().Name); }
            }
            try { await wait(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    /// <summary>
    /// The exception type and, for a database error, its SQL state and the constraint or table involved: enough to find
    /// the cause, without the values PostgreSQL puts in its message.
    /// </summary>
    internal static string Describe(Exception ex)
    {
        var database = ex as PostgresException ?? ex.InnerException as PostgresException;
        if (database is null)
            return ex.GetType().Name;
        var target = database.ConstraintName ?? database.TableName;
        return target is null ? $"{ex.GetType().Name} {database.SqlState}" : $"{ex.GetType().Name} {database.SqlState} {target}";
    }

    private async Task ReportAsync(string key, Msg? message, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
        await using var tx = await db.WriteAsync(ct);
        await scope.ServiceProvider.GetRequiredService<AlertService>().SetAsync($"worker:{key}", message, "/Admin/Operations", ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    internal async Task RetainAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<AcreDb>();
        await using var tx = await db.WriteAsync(ct);
        var days = await db.Settings.Select(s => (int?)s.RetentionDays).SingleOrDefaultAsync(ct);
        if (days is not null)
        {
            var cutoff = time.GetUtcNow().AddDays(-days.Value);
            await db.Reviews.Where(r => r.ClosedAt < cutoff).ExecuteDeleteAsync(ct);
            await services.GetRequiredService<AlertService>().ClearObsoleteAsync(ct);
            await db.SaveChangesAsync(ct);
            await db.Packets.Where(p => p.ClosedAt < cutoff && !db.Reviews.Any(r => r.PacketId == p.Id)).ExecuteDeleteAsync(ct);
            await db.Outbox.Where(j => j.State != JobState.Pending && j.DueAt < cutoff).ExecuteDeleteAsync(ct);
            await db.Alerts.Where(a => a.ClearedAt < cutoff).ExecuteDeleteAsync(ct);
            await db.AlertEvents.Where(a => a.ClearedAt < cutoff).ExecuteDeleteAsync(ct);
            await db.Audit.Where(a => a.At < cutoff).ExecuteDeleteAsync(ct);
            await db.SyncRuns.Where(r => r.CompletedAt < cutoff).ExecuteDeleteAsync(ct);
            // A day later than the audit entries and reviews that name them. Signing in again creates the account anew.
            var signInCutoff = cutoff.AddDays(-1);
            await db.Users.Where(u => db.SsoAccounts.Any(a => a.UserId == u.Id && a.SignedInAt < signInCutoff)).ExecuteDeleteAsync(ct);
        }
        // The change history has its own, fixed retention.
        var changesCutoff = time.GetUtcNow().AddYears(-2);
        await db.Changes.Where(c => c.At < changesCutoff).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
    }
}
