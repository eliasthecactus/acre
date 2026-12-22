using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Notifications;

/// <summary>The current sending state as administrators see it.</summary>
public sealed record MailState(bool Paused, bool Forced, string? Reason, DateTimeOffset? PausedAt, int Pending, int DailyLimit,
    int Retryable);

/// <summary>Pausing and resuming the outbox, discarding queued mail and the per-recipient brake.</summary>
public sealed class MailControl(AcreDb db, AlertService alerts, AuditLog audit, MailPolicy policy, TimeProvider time)
{
    public const string PausedAlert = "mail:paused";

    public async Task<MailState> ReadAsync(CancellationToken ct)
    {
        var settings = await db.Settings.AsNoTracking().SingleOrDefaultAsync(ct);
        var since = time.GetUtcNow() - OutboxDelivery.RetryWindow;
        var pending = await db.Outbox.CountAsync(j => j.State == JobState.Pending, ct);
        return new MailState(policy.ForcedPause || settings?.MailPaused == true, policy.ForcedPause, settings?.MailPauseReason,
            settings?.MailPausedAt, pending, settings?.MailDailyLimit ?? MailLimits.DefaultDaily,
            await db.Outbox.CountAsync(j => (j.State == JobState.Failed && j.CreatedAt > since) || (j.State == JobState.Pending && j.LastError != null), ct));
    }

    public async Task PauseAsync(string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        if (!settings.MailPaused)
        {
            await PauseCoreAsync(settings, new Msg("mail.pause.manual"), ct);
            audit.Record(actor, "mail.pause", "outbox");
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task ResumeAsync(string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        if (settings.MailPaused)
        {
            settings.MailPaused = false;
            settings.MailPauseReason = null;
            settings.MailPausedAt = null;
            settings.MailResumedAt = time.GetUtcNow();
            await alerts.SetAsync(PausedAlert, null, null, ct);
            audit.Record(actor, "mail.resume", "outbox");
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Cancels every queued mail. Open reviews are announced again in one bundled mail, at the earliest a day later, and open
    /// alerts in the next digest. Reminders and change summaries are not sent again.
    /// </summary>
    public async Task<int> DiscardAsync(string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        await alerts.ReleaseDigestsAsync(ct);
        var count = await db.Outbox.Where(j => j.State == JobState.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.State, JobState.Cancelled).SetProperty(j => j.ProtectedToken, (string?)null), ct);
        audit.Record(actor, "mail.discard", "outbox", count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return count;
    }

    public async Task SetLimitAsync(int limit, string actor, CancellationToken ct)
    {
        if (limit is < 0 or > MailLimits.MaxDaily)
            throw new UserError("err.mail-limit", MailLimits.MaxDaily);
        await using var tx = await db.WriteAsync(ct);
        var settings = await db.Settings.SingleAsync(ct);
        if (settings.MailDailyLimit != limit)
        {
            settings.MailDailyLimit = limit;
            audit.Record(actor, "mail.limit", "outbox", limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// The brake: true when this recipient already got the daily limit since the window start, in which case all sending
    /// is paused. Call with the write lock held.
    /// </summary>
    internal async Task<bool> BrakeAsync(Settings settings, string recipient, CancellationToken ct)
    {
        if (settings.MailDailyLimit <= 0)
            return false;
        var now = time.GetUtcNow();
        var since = now.AddDays(-1);
        if (settings.MailResumedAt > since)
            since = settings.MailResumedAt.Value;
        var sent = await db.Outbox.CountAsync(j => j.Recipient == recipient && j.AcceptedAt > since, ct);
        if (sent < settings.MailDailyLimit)
            return false;
        await PauseCoreAsync(settings, new Msg("mail.pause.limit", recipient, settings.MailDailyLimit), ct);
        audit.Record("worker", "mail.pause", "outbox", "limit");
        return true;
    }

    private async Task PauseCoreAsync(Settings settings, Msg reason, CancellationToken ct)
    {
        settings.MailPaused = true;
        settings.MailPauseReason = reason.Encode();
        settings.MailPausedAt = time.GetUtcNow();
        await alerts.SetAsync(PausedAlert, new Msg("alert.mail-paused", reason), "/Admin/Operations?tab=outbox", ct);
    }
}
