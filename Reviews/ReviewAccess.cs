using System.Security.Cryptography;
using Acre.Data;
using Acre.Directory;
using Acre.Localization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Acre.Reviews;

internal readonly record struct ReviewCredential(long InvitationId, int Version);
internal enum ReviewAccessStatus { Invalid, NeedsAdmin, Waiting, Ready, Recorded }
internal sealed record ReviewAccess(ReviewAccessStatus Status, SnapshotData? Snapshot = null,
    DateTimeOffset? CapturedAt = null, DateTimeOffset? Deadline = null, bool IsFallback = false, int Version = 0);

public sealed partial class ReviewService
{
    private const int TokenSize = 32;
    private static string Digest(ReadOnlySpan<byte> token) => Convert.ToHexString(SHA256.HashData(token));

    internal async Task<ReviewCredential?> ExchangeAsync(string encoded, CancellationToken ct)
    {
        if (encoded.Length != 43)
            return null;
        byte[] bytes;
        try { bytes = WebEncoders.Base64UrlDecode(encoded); }
        catch (FormatException) { return null; }
        string digest;
        try
        {
            if (bytes.Length != TokenSize || !encoded.Equals(WebEncoders.Base64UrlEncode(bytes), StringComparison.Ordinal))
                return null;
            digest = Digest(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        var now = time.GetUtcNow();
        return await (from invitation in db.Invitations.AsNoTracking()
                      join review in db.Reviews.AsNoTracking() on invitation.ReviewId equals review.Id
                      where invitation.Digest == digest && invitation.RevokedAt == null &&
                          (invitation.ExpiresAt == null || invitation.ExpiresAt > now) && invitation.Version == review.Version &&
                          (review.State == ReviewState.Open || review.State == ReviewState.Blocked)
                      select (ReviewCredential?)new ReviewCredential(invitation.Id, invitation.Version)).SingleOrDefaultAsync(ct);
    }

    internal async Task<ReviewAccess> AccessAsync(ReviewCredential credential, string? adminId, bool submit,
        ReviewDecision? choice, string? comment, CancellationToken ct)
    {
        // A decision is only accepted against a fresh owner check; viewing tolerates a recent one.
        var freshness = submit ? Freshness.Decision : Freshness.Interactive;
        var reviewId = await db.Invitations.AsNoTracking().Where(i => i.Id == credential.InvitationId)
            .Select(i => (long?)i.ReviewId).SingleOrDefaultAsync(ct);
        if (reviewId is { } id)
            await WarmReviewsAsync([id], freshness, ct);
        await using var tx = await db.WriteAsync(ct);
        var invitation = await db.Invitations.FindAsync([credential.InvitationId], ct);
        var now = time.GetUtcNow();
        if (invitation is null || invitation.Version != credential.Version || invitation.RevokedAt is not null || invitation.ExpiresAt <= now)
            return new ReviewAccess(ReviewAccessStatus.Invalid);
        var review = await db.Reviews.FindAsync([invitation.ReviewId], ct);
        if (review is null || !Active(review) || !Current(review, invitation))
            return new ReviewAccess(ReviewAccessStatus.Invalid);
        if (invitation.OwnerId is null && adminId is null)
            return new ReviewAccess(ReviewAccessStatus.NeedsAdmin);
        var settings = await db.Settings.SingleAsync(ct);
        var ready = await ReconcileCurrentAsync(review, settings, freshness, ct);
        now = time.GetUtcNow();
        if (!Active(review) || !Current(review, invitation) || invitation.ExpiresAt <= now)
        {
            await CommitAsync(tx, ct);
            return new ReviewAccess(ReviewAccessStatus.Invalid);
        }
        if (!ready || invitation.ExpiresAt is null || review.Deadline is null)
        {
            await CommitAsync(tx, ct);
            return new ReviewAccess(ReviewAccessStatus.Waiting);
        }

        if (submit && choice is ReviewDecision.Approve or ReviewDecision.Issue && comment is not { Length: > 8000 } &&
            (choice == ReviewDecision.Approve || !string.IsNullOrWhiteSpace(comment)))
        {
            var actor = invitation.OwnerId is { } owner ? $"directory-user:{owner}" : adminId!;
            var issue = choice == ReviewDecision.Issue;
            db.Decisions.Add(new Decision
            {
                ReviewId = review.Id, Version = review.Version, Choice = choice.Value, Actor = actor, At = now,
                Comment = issue ? comment!.Trim() : null, Late = now >= review.Deadline.Value
            });
            await CloseAsync(review, issue ? ReviewState.IssueReported : ReviewState.Approved,
                new Msg(issue ? "close.issue" : "close.approved"), actor, now, ct);
            if (issue)
                await AlertAsync(review, "issue", new Msg("review.issue-alert"), ct);
            await CommitAsync(tx, ct);
            return new ReviewAccess(ReviewAccessStatus.Recorded);
        }
        var snapshot = await db.Snapshots.AsNoTracking().SingleAsync(s => s.ReviewId == review.Id && s.Version == review.Version, ct);
        var display = new ReviewAccess(ReviewAccessStatus.Ready, SnapshotData.Read(snapshot.DataJson),
            snapshot.CapturedAt, review.Deadline, invitation.OwnerId is null, review.Version);
        await CommitAsync(tx, ct);
        return display;
    }
}
