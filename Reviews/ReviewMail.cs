using System.Security.Cryptography;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Acre.Reviews;

/// <summary>Invitations and reminders in the outbox: whether each is still wanted, what it says, and what acceptance means.</summary>
internal sealed class ReviewMail(AcreDb db, ReviewService reviews, SecretBox secrets, TimeProvider time) : IOutboxParticipant
{
    public bool Handles(JobKind kind) => kind is JobKind.Invitation or JobKind.Reminder;

    public async Task WarmAsync(OutboxJob job, CancellationToken ct)
    {
        if (job.ReviewId is { } id)
            await reviews.WarmReviewsAsync([id], Freshness.Interactive, ct);
    }

    public async Task<Preparation> PrepareAsync(OutboxJob job, Settings settings, CancellationToken ct)
    {
        var review = job.ReviewId is { } reviewId ? await db.Reviews.FindAsync([reviewId], ct) : null;
        var invitation = job.InvitationId is { } invitationId ? await db.Invitations.FindAsync([invitationId], ct) : null;
        if (review is null || invitation is null || !ReviewService.Active(review) || !ReviewService.Current(review, invitation))
            return new Preparation.Cancel();
        var ready = await reviews.ReconcileCurrentAsync(review, settings, Freshness.Interactive, ct);
        var now = time.GetUtcNow();
        if (job.State != JobState.Pending || !ReviewService.Active(review) || !ReviewService.Current(review, invitation) ||
            invitation.ExpiresAt <= now || (job.Kind == JobKind.Reminder && review.Deadline <= now))
            return new Preparation.Cancel();
        if (!ready)
            return new Preparation.Postpone(now.AddMinutes(1));

        var snapshot = await db.Snapshots.AsNoTracking().SingleAsync(s => s.ReviewId == review.Id && s.Version == invitation.Version, ct);
        var data = SnapshotData.Read(snapshot.DataJson);
        string? link = null;
        if (job.Kind == JobKind.Invitation)
        {
            try
            {
                var token = secrets.Unprotect(job.ProtectedToken ?? throw new CryptographicException());
                link = $"{settings.BaseUrl}/Review?token={token}";
            }
            catch (CryptographicException)
            {
                await reviews.AlertAsync(review, "delivery", new Msg("review.delivery-failed"), ct);
                return new Preparation.Fail(new Msg("mail.credential-unreadable"));
            }
        }
        var content = new ReviewMailContent(job.Kind == JobKind.Reminder, data.GroupName, data.SourceName, data.Direct.Length,
            data.Effective.Length, snapshot.CapturedAt, review.Deadline, review.ResponseDays,
            invitation.OwnerId is null ? review.RouteReason : null, link);
        return new Preparation.Send(invitation.Email, await LanguageAsync(invitation, settings, ct), content);
    }

    public async Task AcceptedAsync(OutboxJob job, DateTimeOffset at, CancellationToken ct)
    {
        if (job.Kind != JobKind.Invitation)
            return;
        var (review, invitation) = await TargetsAsync(job, ct);
        if (review is null || invitation is null || !ReviewService.Active(review) || !ReviewService.Current(review, invitation))
            return;
        if (review.FirstAcceptedAt is null)
        {
            // The response window starts when the first invitation is accepted for delivery.
            review.FirstAcceptedAt = at;
            review.Deadline = at.AddDays(review.ResponseDays);
            invitation.ExpiresAt = review.Deadline.Value.AddHours(24);
        }
        await reviews.AlertAsync(review, "delivery", null, ct);
    }

    public async Task<bool> RecipientRejectedAsync(OutboxJob job, Settings settings, CancellationToken ct)
    {
        if (job.Kind != JobKind.Invitation)
            return false;
        var (review, invitation) = await TargetsAsync(job, ct);
        if (review is null || invitation is not { OwnerId: not null } || !ReviewService.Active(review) ||
            !ReviewService.Current(review, invitation))
            return false;
        // The owner's mailbox is definitively unusable: route this review to the fallback mailbox.
        await reviews.RejectOwnerAsync(review, invitation, settings, ct);
        return true;
    }

    public async Task FailedAsync(OutboxJob job, CancellationToken ct)
    {
        var (review, _) = await TargetsAsync(job, ct);
        if (review is not null && ReviewService.Active(review))
            await reviews.AlertAsync(review, "delivery", new Msg("review.delivery-failed"), ct);
    }

    /// <summary>The owner's directory language when Acre supports it, otherwise the organization's.</summary>
    private async Task<string> LanguageAsync(Invitation invitation, Settings settings, CancellationToken ct)
    {
        if (invitation.OwnerId is { } owner &&
            Cultures.Normalize(await db.Objects.AsNoTracking().Where(o => o.Id == owner).Select(o => o.Language).SingleOrDefaultAsync(ct)) is { } preferred)
            return preferred;
        return Cultures.Normalize(settings.Language) ?? Cultures.Default;
    }

    private async Task<(Review?, Invitation?)> TargetsAsync(OutboxJob job, CancellationToken ct) =>
        (job.ReviewId is { } reviewId ? await db.Reviews.FindAsync([reviewId], ct) : null,
         job.InvitationId is { } invitationId ? await db.Invitations.FindAsync([invitationId], ct) : null);
}
