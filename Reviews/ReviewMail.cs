using System.Security.Cryptography;
using System.Text.Json;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Acre.Reviews;

/// <summary>
/// Packet mails in the outbox: whether each is still wanted, what it says, and what acceptance means. A mail names the
/// reviews it announces in the job payload, so only those get their response window when SMTP accepts it.
/// </summary>
internal sealed class ReviewMail(AcreDb db, ReviewService reviews, AlertService alerts, SecretBox secrets, TimeProvider time) : IOutboxParticipant
{
    public bool Handles(JobKind kind) => kind is JobKind.Invitation or JobKind.Update or JobKind.Reminder;

    // Routing is kept current by the scheduler; preparing a mail never contacts a directory.
    public Task WarmAsync(OutboxJob job, CancellationToken ct) => Task.CompletedTask;

    public async Task<Preparation> PrepareAsync(OutboxJob job, Settings settings, CancellationToken ct)
    {
        // Jobs from releases before packets were cancelled on upgrade; anything left over is not sent.
        if (job.PacketId is not { } packetId || await db.Packets.FindAsync([packetId], ct) is not { ClosedAt: null } packet)
            return new Preparation.Cancel();
        var now = time.GetUtcNow();
        var open = await (from review in db.Reviews.AsNoTracking()
                          join obj in db.Objects.AsNoTracking() on review.GroupId equals obj.Id
                          join source in db.Sources.AsNoTracking() on obj.SourceId equals source.Id
                          where review.PacketId == packet.Id && review.State == ReviewState.Open
                          orderby obj.Name, review.Id
                          select new { review.Id, review.AnnouncedAt, review.Deadline, review.ResponseDays, review.RouteReason, obj.Name, Source = source.Name, Account = obj.Kind == ObjectKind.User })
            .ToArrayAsync(ct);
        var reminder = job.Kind == JobKind.Reminder;
        var named = reminder
            ? open.Where(r => r.AnnouncedAt is not null && r.Deadline > now).ToArray()
            : open.Where(r => r.AnnouncedAt is null).ToArray();
        if (named.Length == 0)
            return new Preparation.Cancel();

        string? link = null;
        if (job.LinkId is not null)
        {
            try
            {
                var token = secrets.Unprotect(job.ProtectedToken ?? throw new CryptographicException());
                link = $"{settings.BaseUrl}/Review?token={token}";
            }
            catch (CryptographicException)
            {
                await alerts.SetAsync(ReviewService.PacketAlert(packet.Id), new Msg("alert.packet-delivery", packet.Email), Link(packet), ct);
                return new Preparation.Fail(new Msg("mail.credential-unreadable"));
            }
        }
        var fallback = packet.OwnerId is null;
        var reasons = fallback
            ? open.GroupBy(r => r.RouteReason ?? "").Select(g => new PacketMailReason(g.Key, g.Count())).OrderByDescending(r => r.Count).ToArray()
            : [];
        var kind = job.Kind switch { JobKind.Reminder => PacketMailKind.Reminder, JobKind.Update => PacketMailKind.Update, _ => PacketMailKind.Invitation };
        var content = new PacketMailContent(kind, fallback, named.Length, open.Length,
            // Each section lists as many, so a long one cannot hide the other.
            named.GroupBy(r => r.Account).SelectMany(g => g.Take(PacketMailContent.ListLimit)).Select(r => new PacketMailGroup(r.Name, r.Source, r.Account)).ToArray(),
            reminder ? named.Min(r => r.Deadline) : null, named.Max(r => r.ResponseDays), link, reasons, settings.FallbackBaseUrl,
            fallback ? null : MailRecipient.Of(await db.Objects.AsNoTracking().SingleOrDefaultAsync(o => o.Id == packet.OwnerId, ct)),
            named.Count(r => r.Account));
        var payload = reminder ? null : JsonSerializer.Serialize(named.Select(r => r.Id).ToArray());
        return new Preparation.Send(packet.Email, await LanguageAsync(packet, settings, ct), content, payload);
    }

    public async Task AcceptedAsync(OutboxJob job, DateTimeOffset at, CancellationToken ct)
    {
        if (job.PacketId is not { } packetId || await db.Packets.FindAsync([packetId], ct) is not { } packet)
            return;
        await alerts.SetAsync(ReviewService.PacketAlert(packet.Id), null, null, ct);
        if (job.Kind == JobKind.Reminder || job.Payload is null)
            return;
        var ids = JsonSerializer.Deserialize<long[]>(job.Payload) ?? [];
        var announced = await db.Reviews.Where(r => ids.Contains(r.Id) && r.PacketId == packet.Id && r.State == ReviewState.Open && r.AnnouncedAt == null)
            .ToListAsync(ct);
        foreach (var review in announced)
        {
            review.AnnouncedAt = at;
            if (review.FirstAcceptedAt is null)
            {
                // The response window starts when the first mail naming the review is accepted for delivery.
                review.FirstAcceptedAt = at;
                review.Deadline = at.AddDays(review.ResponseDays);
            }
        }
        // Links stay usable a day past the latest deadline in the packet. A review announced again after its deadline can
        // still be decided, so its link gets a full response window from now; the deadline itself does not move.
        var latest = await db.Reviews.Where(r => r.PacketId == packet.Id && r.Deadline != null).MaxAsync(r => r.Deadline, ct);
        var announcedLatest = announced.Select(r => r.Deadline <= at ? at.AddDays(r.ResponseDays) : r.Deadline).Max();
        if (announcedLatest > latest || latest is null)
            latest = announcedLatest;
        if (latest is { } deadline)
            foreach (var link in await db.PacketLinks.Where(l => l.PacketId == packet.Id && l.RevokedAt == null).ToListAsync(ct))
                if (link.ExpiresAt is null || link.ExpiresAt < deadline.AddDays(1))
                    link.ExpiresAt = deadline.AddDays(1);
    }

    public async Task<bool> RecipientRejectedAsync(OutboxJob job, Settings settings, CancellationToken ct)
    {
        if (job.PacketId is not { } packetId || await db.Packets.FindAsync([packetId], ct) is not { OwnerId: not null, ClosedAt: null } packet)
            return false;
        // The owner's mailbox is definitively unusable: the packet's reviews go to the fallback mailbox.
        await reviews.RejectPacketAsync(packet, settings, ct);
        return true;
    }

    public Task<bool> RenewAsync(OutboxJob job, CancellationToken ct) => reviews.RenewMailAsync(job, ct);

    public async Task FailedAsync(OutboxJob job, CancellationToken ct)
    {
        if (job.PacketId is { } packetId && await db.Packets.FindAsync([packetId], ct) is { ClosedAt: null } packet)
            await alerts.SetAsync(ReviewService.PacketAlert(packet.Id), new Msg("alert.packet-delivery", packet.Email), Link(packet), ct);
    }

    private static string Link(ReviewPacket packet) => $"/Admin/Reviews?packetId={packet.Id}&status=all";

    /// <summary>The owner's directory language when Acre supports it, otherwise the organization's.</summary>
    private async Task<string> LanguageAsync(ReviewPacket packet, Settings settings, CancellationToken ct)
    {
        if (packet.OwnerId is { } owner &&
            Cultures.Normalize(await db.Objects.AsNoTracking().Where(o => o.Id == owner).Select(o => o.Language).SingleOrDefaultAsync(ct)) is { } preferred)
            return preferred;
        return Cultures.Normalize(settings.Language) ?? Cultures.Default;
    }
}
