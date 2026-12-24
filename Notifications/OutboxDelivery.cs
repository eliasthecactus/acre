using System.Text.Json;
using Acre.Audit;
using Acre.Data;
using Acre.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Acre.Notifications;

/// <summary>
/// Durable outbox: transport, retries with bounded backoff, and status. It does not decide ownership or review
/// state; <see cref="IOutboxParticipant"/> implementations do. SMTP runs outside the write lock.
/// </summary>
public sealed class OutboxDelivery(AcreDb db, IEnumerable<IOutboxParticipant> participants, AlertService alerts, AuditLog audit,
    MailTemplates templates, IMailTransport mail, MailPolicy policy, MailControl control, TimeProvider time)
{
    /// <summary>
    /// Attempts before a temporary failure is final: the first six within half an hour, then hourly for about three days,
    /// so a relay that is down over a weekend loses nothing.
    /// </summary>
    internal const int MaxAttempts = 78;

    /// <summary>After this many attempts the mail counts as undeliverable for now: its alert opens and retries are no longer audited.</summary>
    internal const int AlertAttempts = 6;

    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);

    /// <summary>"Retry failed mail" leaves older failures alone; they can still be retried one by one.</summary>
    internal static readonly TimeSpan RetryWindow = TimeSpan.FromDays(7);

    public async Task TickAsync(CancellationToken ct)
    {
        if (policy.ForcedPause || !await db.Settings.AnyAsync(s => s.SmtpTestedAt != null && !s.MailPaused, ct))
            return;
        var now = time.GetUtcNow();
        var ids = await db.Outbox.AsNoTracking().Where(j => j.State == JobState.Pending && j.DueAt <= now)
            .OrderBy(j => j.DueAt).ThenBy(j => j.Id).Select(j => j.Id).Take(24).ToArrayAsync(ct);
        var started = time.GetTimestamp();
        foreach (var id in ids)
        {
            db.ChangeTracker.Clear();
            var job = await db.Outbox.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, ct);
            if (job is null)
                continue;
            if (Participant(job.Kind) is { } participant)
                await participant.WarmAsync(job, ct);
            var delivery = await PrepareAsync(id, ct);
            if (delivery is not null)
            {
                MailFailure? failure = null;
                try { await mail.SendAsync(delivery.Settings, delivery.To, delivery.Message, ct); }
                catch (MailFailure error) { failure = error; }
                // Reload the outcome targets after a possible reroute or cancellation while SMTP ran.
                db.ChangeTracker.Clear();
                await FinishAsync(id, delivery.Attempt, time.GetUtcNow(), failure, ct);
            }
            if (time.GetElapsedTime(started) >= TimeSpan.FromSeconds(25))
                return;
        }
    }

    /// <summary>The changes a summary lists, by group, as the directory names them now.</summary>
    private async Task<IReadOnlyList<ChangeMailGroup>> ChangeGroupsAsync(long[] ids, CancellationToken ct)
    {
        var rows = await Acre.Administration.ChangeHistory.Query(db).Where(r => ids.Contains(r.Id)).ToArrayAsync(ct);
        var groupIds = rows.Select(r => r.GroupId).Distinct().ToArray();
        var descriptions = await db.GroupSettings.AsNoTracking().Where(g => groupIds.Contains(g.GroupId) && g.Description != null)
            .ToDictionaryAsync(g => g.GroupId, g => g.Description, ct);
        return rows.GroupBy(r => r.GroupId)
            .Select(g => new ChangeMailGroup(g.First().GroupName, g.First().Source, descriptions.GetValueOrDefault(g.Key),
                g.OrderBy(r => r.At).ThenBy(r => r.Id).Select(r => new ChangeMailLine(r.Kind,
                    r.MemberId is null ? "" : r.MemberAddress is { } address ? $"{r.MemberName} <{address}>" : r.MemberName ?? r.MemberExternalId ?? "?")).ToArray()))
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private IOutboxParticipant? Participant(JobKind kind) => participants.FirstOrDefault(p => p.Handles(kind));

    private async Task<Delivery?> PrepareAsync(long id, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var job = await db.Outbox.FindAsync([id], ct);
        var now = time.GetUtcNow();
        if (job is not { State: JobState.Pending } || job.DueAt > now)
            return null;
        var settings = await db.Settings.SingleOrDefaultAsync(ct);
        if (settings?.SmtpTestedAt is null || settings.MailPaused || policy.ForcedPause)
            return null;

        string to;
        MailMessageText message;
        if (job.Kind == JobKind.Alert)
        {
            var open = await alerts.StillOpenAsync(job.Payload, ct);
            if (open.Count == 0)
            {
                Cancel(job);
                await CommitAsync(tx, ct);
                return null;
            }
            to = settings.FallbackEmail;
            message = templates.Digest(open, settings.FallbackBaseUrl, SiteDefaults.For(settings), await MailBrand.LoadAsync(db, settings, ct));
        }
        else if (job.Kind == JobKind.Changes)
        {
            var payload = job.Payload is null ? null : JsonSerializer.Deserialize<ChangeMailPayload>(job.Payload);
            var groups = payload is null ? [] : await ChangeGroupsAsync(payload.Ids, ct);
            if (payload is null || groups.Count == 0)
            {
                Cancel(job);
                await CommitAsync(tx, ct);
                return null;
            }
            to = payload.To;
            // An owner summary goes to one person; the greeting uses the directory user with that address, which the job has in lower case.
            var person = payload.Fallback ? null : await db.Objects.AsNoTracking()
                .Where(o => o.Kind == ObjectKind.User && !o.Missing && o.Address != null && o.Address.ToLower() == payload.To).OrderBy(o => o.Id).FirstOrDefaultAsync(ct);
            message = templates.Changes(groups, payload.Fallback, payload.Total, settings.FallbackBaseUrl, SiteDefaults.For(settings),
                await MailBrand.LoadAsync(db, settings, ct), MailRecipient.Of(person));
        }
        else if (Participant(job.Kind) is { } participant)
        {
            switch (await participant.PrepareAsync(job, settings, ct))
            {
                case Preparation.Send send:
                    to = send.To;
                    message = templates.Packet(send.Content, SiteDefaults.For(settings, send.Language), await MailBrand.LoadAsync(db, settings, ct));
                    if (send.Payload is not null)
                        job.Payload = send.Payload;
                    break;
                case Preparation.Postpone postpone:
                    job.DueAt = postpone.Until;
                    await CommitAsync(tx, ct);
                    return null;
                case Preparation.Fail fail:
                    Fail(job, fail.Error);
                    audit.Record("worker", Action(job), Target(job), "failed");
                    await CommitAsync(tx, ct);
                    return null;
                default:
                    Cancel(job);
                    await CommitAsync(tx, ct);
                    return null;
            }
        }
        else
        {
            Cancel(job);
            await CommitAsync(tx, ct);
            return null;
        }

        if (job.Attempts >= MaxAttempts)
        {
            Fail(job, job.LastError is { } last && Msg.TryDecode(last, out var previous) ? previous! : new Msg("mail.outcome-unrecorded"));
            if (Participant(job.Kind) is { } failed)
                await failed.FailedAsync(job, ct);
            await ReportFailureAsync(job, ct);
            await CommitAsync(tx, ct);
            return null;
        }
        var recipient = to.ToLowerInvariant();
        if (await control.BrakeAsync(settings, recipient, ct))
        {
            await CommitAsync(tx, ct);
            return null;
        }
        job.Recipient = recipient;
        ++job.Attempts;
        // Persist the attempt and postpone reclaim across a restart. An interruption after SMTP accepts
        // can resend the same message, but cannot create a second credential or decision.
        job.DueAt = now + RetryDelay(job.Attempts);
        await CommitAsync(tx, ct);
        return new Delivery(settings, to, message, job.Attempts);
    }

    private async Task FinishAsync(long id, int attempt, DateTimeOffset now, MailFailure? failure, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var job = await db.Outbox.FindAsync([id], ct);
        if (job is null || job.Attempts != attempt)
            return;
        if (job.State != JobState.Pending)
        {
            if (failure is null)
            {
                job.AcceptedAt = now;
                audit.Record("worker", Action(job), Target(job), "accepted-after-cancellation");
                await CommitAsync(tx, ct);
            }
            return;
        }
        var participant = Participant(job.Kind);
        if (failure is null)
        {
            job.State = JobState.Accepted;
            job.AcceptedAt = now;
            job.ProtectedToken = null;
            job.LastError = null;
            if (participant is not null)
                await participant.AcceptedAsync(job, now, ct);
            await alerts.SetAsync(AlertService.SmtpDelivery, null, null, ct);
            audit.Record("worker", Action(job), Target(job), "accepted");
        }
        else if (failure.RecipientRejected && participant is not null &&
                 await participant.RecipientRejectedAsync(job, await db.Settings.SingleAsync(ct), ct))
        {
            job.State = JobState.Failed;
            job.LastError = failure.Message;
            job.ProtectedToken = null;
            audit.Record("worker", Action(job), Target(job), "recipient-rejected");
        }
        else if (failure.Permanent || attempt >= MaxAttempts)
        {
            job.State = JobState.Failed;
            job.LastError = failure.Message;
            job.ProtectedToken = null;
            if (participant is not null)
                await participant.FailedAsync(job, ct);
            await ReportFailureAsync(job, ct);
        }
        else
        {
            job.LastError = failure.Message;
            job.DueAt = now + RetryDelay(attempt);
            if (!failure.RecipientRejected)
                await alerts.SetAsync(AlertService.SmtpDelivery, new Msg("alert.smtp-retrying"), "/Admin/Operations", ct);
            if (attempt >= AlertAttempts && participant is not null)
                await participant.FailedAsync(job, ct);
            if (attempt <= AlertAttempts)
                audit.Record("worker", Action(job), Target(job), "retry-scheduled");
        }
        await CommitAsync(tx, ct);
    }

    /// <summary>
    /// Queues failed mail again with a fresh set of attempts: one job, or every job that failed within
    /// <see cref="RetryWindow"/>. Mail waiting for its next attempt is brought forward. Returns how many are queued.
    /// </summary>
    public async Task<int> RetryAsync(long? id, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var now = time.GetUtcNow();
        var since = now - RetryWindow;
        var jobs = await db.Outbox.Where(j => id != null ? j.Id == id && j.State == JobState.Failed
                : (j.State == JobState.Failed && j.CreatedAt > since) || (j.State == JobState.Pending && j.LastError != null))
            .OrderBy(j => j.Id).ToListAsync(ct);
        var queued = 0;
        foreach (var job in jobs)
        {
            if (job.State == JobState.Failed)
            {
                if (Participant(job.Kind) is { } participant && !await participant.RenewAsync(job, ct))
                {
                    // Its reviews are decided or went to someone else: there is nothing left to send.
                    Cancel(job);
                    continue;
                }
                job.State = JobState.Pending;
                job.Attempts = 0;
                job.LastError = null;
            }
            job.DueAt = now;
            ++queued;
        }
        if (jobs.Count > 0)
            audit.Record(actor, "mail.retry", id is { } single ? $"outbox:{single}" : "outbox",
                queued.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await CommitAsync(tx, ct);
        return queued;
    }

    private async Task ReportFailureAsync(OutboxJob job, CancellationToken ct)
    {
        await alerts.SetAsync(AlertService.SmtpDelivery, new Msg("alert.smtp-failed"), "/Admin/Operations", ct);
        audit.Record("worker", Action(job), Target(job), "failed");
    }

    private static string Action(OutboxJob job) => $"mail.{job.Kind.ToString().ToLowerInvariant()}";
    private static string Target(OutboxJob job) => job.PacketId is { } packetId ? $"packet:{packetId}"
        : job.ReviewId is { } reviewId ? $"review:{reviewId}" : $"outbox:{job.Id}";
    private static TimeSpan RetryDelay(int attempt) =>
        attempt > AlertAttempts ? MaxRetryDelay : TimeSpan.FromMinutes(1 << (attempt - 1));

    private static void Cancel(OutboxJob job)
    {
        job.State = JobState.Cancelled;
        job.ProtectedToken = null;
    }

    private static void Fail(OutboxJob job, Msg error)
    {
        job.State = JobState.Failed;
        job.LastError = error.Encode();
        job.ProtectedToken = null;
    }

    private async Task CommitAsync(IDbContextTransaction tx, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private sealed record Delivery(Settings Settings, string To, MailMessageText Message, int Attempt);
}
