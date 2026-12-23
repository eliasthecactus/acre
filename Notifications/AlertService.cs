using System.Text.Json;
using Acre.Data;
using Acre.Localization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Notifications;

/// <summary>
/// In-app alerts for conditions that need the administrator. Each condition has one current row keyed by a
/// stable name, plus an <see cref="AlertEvent"/> per opened or materially changed incident, so clearing keeps
/// history. Email is sent as a batched digest, never one message per alert.
/// </summary>
public sealed class AlertService(AcreDb db, TimeProvider time)
{
    public const string SmtpDelivery = "smtp:delivery";
    public const string SmtpTest = "smtp:test";
    private const string IssueSuffix = ":issue";
    internal static readonly TimeSpan DigestInterval = TimeSpan.FromMinutes(5);
    internal const int DigestLimit = 25;

    /// <summary>After this many digests within a day, further non-urgent digests wait <see cref="DigestBackoff"/>.</summary>
    internal const int DigestDaily = 12;
    internal static readonly TimeSpan DigestBackoff = TimeSpan.FromHours(1);

    // Conditions looked up in advance, null for one that never existed. Only set while a batch runs.
    private Dictionary<string, Alert?>? known;

    /// <summary>
    /// Looks these conditions up at once, so <see cref="SetAsync"/> needs no query for each. Call with the write lock held
    /// and dispose the result before the transaction ends.
    /// </summary>
    public async Task<IDisposable> PreloadAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var wanted = keys.ToArray();
        var found = await db.Alerts.Where(a => wanted.Contains(a.Key)).ToDictionaryAsync(a => a.Key, StringComparer.Ordinal, ct);
        known = wanted.Distinct(StringComparer.Ordinal).ToDictionary(k => k, k => found.GetValueOrDefault(k), StringComparer.Ordinal);
        return new Preloaded(this);
    }

    private sealed class Preloaded(AlertService alerts) : IDisposable
    {
        public void Dispose() => alerts.known = null;
    }

    /// <summary>Opens, updates or (with a null message) clears the condition. Call with the write lock held.</summary>
    public async Task SetAsync(string key, Msg? message, string? link, CancellationToken ct)
    {
        Alert? alert = null;
        if (known?.TryGetValue(key, out alert) != true)
            alert = db.Alerts.Local.FirstOrDefault(x => x.Key == key) ?? await db.Alerts.SingleOrDefaultAsync(x => x.Key == key, ct);
        var now = time.GetUtcNow();
        if (message is null)
        {
            if (alert is { ClearedAt: null })
            {
                alert.ClearedAt = now;
                await CloseEventsAsync(key, now, ct);
            }
            return;
        }

        var encoded = message.Encode();
        if (alert is null)
        {
            alert = new Alert { Key = key, OpenedAt = now, Revision = 1 };
            db.Alerts.Add(alert);
            if (known is not null)
                known[key] = alert;
        }
        else
        {
            if (alert.ClearedAt is null && alert.Message == encoded && alert.Link == link)
                return;
            // A material change supersedes the open incident; history keeps both.
            if (alert.ClearedAt is null)
                await CloseEventsAsync(key, now, ct);
            alert.Revision++;
            alert.OpenedAt = now;
            alert.ClearedAt = null;
        }
        alert.Message = encoded;
        alert.Link = link;
        db.AlertEvents.Add(new AlertEvent { AlertKey = key, Revision = alert.Revision, Message = encoded, Link = link, OpenedAt = now });
    }

    /// <summary>
    /// Queues one digest email for every alert opened or changed since the last digest. Reported issues go out
    /// at once; anything else waits at least <see cref="DigestInterval"/> after the previous digest, so a burst
    /// of related conditions (a source losing coverage for many reviews) produces one message. After
    /// <see cref="DigestDaily"/> digests within 24 hours the wait grows to <see cref="DigestBackoff"/>, so a flapping
    /// condition cannot trip the mail brake (at most about 36 non-urgent digests a day).
    /// SMTP problems are never mailed: the dashboard stays authoritative when SMTP itself is broken.
    /// While a digest is still waiting to be sent, no second one is queued: a long outage or pause ends with one digest of
    /// everything that is still open, not with a backlog.
    /// Call with the write lock held.
    /// </summary>
    public async Task QueueDigestAsync(CancellationToken ct)
    {
        if (await db.Outbox.AnyAsync(j => j.Kind == JobKind.Alert && j.State == JobState.Pending, ct))
            return;
        var pending = await db.Alerts
            .Where(a => a.ClearedAt == null && a.NotifiedRevision < a.Revision && !a.Key.StartsWith("smtp:"))
            .OrderBy(a => a.Id).ToListAsync(ct);
        if (pending.Count == 0)
            return;
        var now = time.GetUtcNow();
        var urgent = pending.Any(a => a.Key.EndsWith(IssueSuffix, StringComparison.Ordinal));
        var previous = await db.Outbox.Where(j => j.Kind == JobKind.Alert).MaxAsync(j => (DateTimeOffset?)j.CreatedAt, ct);
        if (!urgent && previous is { } last)
        {
            var since = now - TimeSpan.FromHours(24);
            var wait = await db.Outbox.CountAsync(j => j.Kind == JobKind.Alert && j.CreatedAt > since, ct) >= DigestDaily
                ? DigestBackoff : DigestInterval;
            if (now - last < wait)
                return;
        }
        db.Outbox.Add(new OutboxJob
        {
            Key = $"alerts:{now.UtcTicks}:{pending[^1].Id}:{pending[^1].Revision}", Kind = JobKind.Alert, State = JobState.Pending,
            CreatedAt = now, DueAt = now, Payload = JsonSerializer.Serialize(pending.Select(a => new AlertRef(a.Id, a.Revision)).ToArray())
        });
        foreach (var alert in pending)
            alert.NotifiedRevision = alert.Revision;
    }

    /// <summary>The digest's alerts that are still open at the same revision; resolved or changed ones are not announced.</summary>
    internal async Task<IReadOnlyList<Alert>> StillOpenAsync(string? payload, CancellationToken ct)
    {
        var refs = payload is null ? [] : JsonSerializer.Deserialize<AlertRef[]>(payload) ?? [];
        var ids = refs.Select(r => r.Id).ToArray();
        var revisions = refs.ToDictionary(r => r.Id, r => r.Revision);
        var open = await db.Alerts.AsNoTracking().Where(a => ids.Contains(a.Id) && a.ClearedAt == null).OrderBy(a => a.Id).ToListAsync(ct);
        return open.Where(a => revisions.GetValueOrDefault(a.Id) == a.Revision).ToList();
    }

    /// <summary>
    /// The queued digests are about to be discarded: their alerts count as not announced, so the next digest lists them.
    /// Call with the write lock held.
    /// </summary>
    internal async Task ReleaseDigestsAsync(CancellationToken ct)
    {
        var payloads = await db.Outbox.AsNoTracking().Where(j => j.Kind == JobKind.Alert && j.State == JobState.Pending && j.Payload != null)
            .Select(j => j.Payload!).ToArrayAsync(ct);
        var refs = payloads.SelectMany(p => JsonSerializer.Deserialize<AlertRef[]>(p) ?? []).ToArray();
        var ids = refs.Select(r => r.Id).Distinct().ToArray();
        foreach (var alert in await db.Alerts.Where(a => ids.Contains(a.Id)).ToListAsync(ct))
            if (refs.Contains(new AlertRef(alert.Id, alert.NotifiedRevision)))
                alert.NotifiedRevision--;
    }

    /// <summary>
    /// Clears review alerts whose condition is over: the review was deleted by retention, or it is closed and so no longer
    /// overdue. Call with the write lock held.
    /// </summary>
    internal async Task ClearObsoleteAsync(CancellationToken ct)
    {
        const string prefix = "review:";
        var open = await db.Alerts.AsNoTracking().Where(a => a.ClearedAt == null && a.Key.StartsWith(prefix)).Select(a => a.Key).ToArrayAsync(ct);
        var keys = open.Select(k => (Key: k, Parts: k.Split(':'))).Where(k => k.Parts.Length == 3 && long.TryParse(k.Parts[1], out _))
            .Select(k => (k.Key, Id: long.Parse(k.Parts[1], System.Globalization.CultureInfo.InvariantCulture), Condition: k.Parts[2])).ToArray();
        var ids = keys.Select(k => k.Id).Distinct().ToArray();
        var reviews = await db.Reviews.AsNoTracking().Where(r => ids.Contains(r.Id)).Select(r => new { r.Id, Closed = r.ClosedAt != null })
            .ToDictionaryAsync(r => r.Id, r => r.Closed, ct);
        foreach (var (key, id, condition) in keys)
            if (!reviews.TryGetValue(id, out var closed) || (closed && condition == "overdue"))
                await SetAsync(key, null, null, ct);
    }

    private async Task CloseEventsAsync(string key, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var entry in db.AlertEvents.Local.Where(e => e.AlertKey == key && e.ClearedAt == null))
            entry.ClearedAt = now;
        foreach (var entry in await db.AlertEvents.Where(e => e.AlertKey == key && e.ClearedAt == null).ToListAsync(ct))
            entry.ClearedAt = now;
    }

    private sealed record AlertRef(long Id, int Revision);
}
