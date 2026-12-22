using System.Text.RegularExpressions;
using Acre.Audit;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Acre.Organization;
using Acre.Reviews;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Testcontainers.PostgreSql;
using Xunit;

namespace Acre.Tests;

/// <summary>Runs only where Docker is available, because these tests start a disposable PostgreSQL.</summary>
public sealed class DatabaseFactAttribute : FactAttribute
{
    public DatabaseFactAttribute()
    {
        if (!File.Exists("/var/run/docker.sock") && Environment.GetEnvironmentVariable("DOCKER_HOST") is null)
            Skip = "Docker is not available.";
    }
}

/// <summary>
/// The review round end to end against PostgreSQL, with a fake directory and a recording mail transport: every recipient
/// gets one mail per schedule, follow-ups at most once a day, one reminder, and decisions through the packet portal.
/// </summary>
public sealed class PacketFlowTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private const string Fallback = "fallback@example.test";
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly FakeTimeProvider clock = new(Start);
    private readonly FakeDirectory directory = new();
    private readonly RecordingTransport transport = new();
    private ServiceProvider services = null!;

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        collection.AddDbContext<AcreDb>(o => o.UseNpgsql(postgres.GetConnectionString()));
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddDataProtection().UseEphemeralDataProtectionProvider();
        collection.AddSingleton<SecretBox>();
        collection.AddSingleton<Text>();
        collection.AddSingleton<MailTemplates>();
        collection.AddSingleton<MailPolicy>();
        collection.AddScoped<AuditLog>();
        collection.AddScoped<AlertService>();
        collection.AddScoped<MailControl>();
        collection.AddScoped<IMailTransport>(_ => transport);
        collection.AddScoped<OutboxDelivery>();
        collection.AddSingleton<IDirectoryConnector>(directory);
        collection.AddSingleton(sp => new OwnerDirectory(sp.GetServices<IDirectoryConnector>(), clock));
        collection.AddScoped<OwnershipMonitor>();
        collection.AddScoped<ReviewService>();
        collection.AddScoped<IOutboxParticipant, ReviewMail>();
        collection.AddScoped<Acre.Administration.MembershipExports>();
        services = collection.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        await services.DisposeAsync();
        await postgres.DisposeAsync();
    }

    private static string TokenOf((string To, MailMessageText Message) mail) =>
        Regex.Match(mail.Message.Body, @"token=([A-Za-z0-9_\-]{43})").Groups[1].Value;

    private async Task AnnounceAsync()
    {
        await MigrateAsync();
        await SeedAsync(groups: 1);
        directory.Set("owner-a", OwnerStatus.Enabled, "a@example.test");
        directory.Set("owner-b", OwnerStatus.Enabled, "b@example.test");
        await ScheduleAsync();
        clock.Advance(TimeSpan.FromMinutes(16));
        await ScheduleAsync();
        await DeliverAsync();
        Assert.Single(transport.To("a@example.test"));
    }

    private async Task PastDeadlineAsync()
    {
        var deadline = await CountAsync(db => db.Reviews.Select(r => r.Deadline).SingleAsync());
        clock.SetUtcNow(deadline!.Value.AddDays(2));
        await ScheduleAsync();
        await DeliverAsync();
        Assert.True(await CountAsync(db => db.Reviews.Select(r => r.Overdue && r.State == ReviewState.Open).SingleAsync()));
    }

    [DatabaseFact]
    public async Task A_resent_link_of_an_overdue_review_works()
    {
        await AnnounceAsync();
        await PastDeadlineAsync();
        var id = await CountAsync(db => db.Reviews.Select(r => r.Id).SingleAsync());
        await WithReviewsAsync(r => r.ReissueAsync(id, false, "admin:test", default));
        await DeliverAsync();
        var token = TokenOf(transport.To("a@example.test").Last());
        Assert.NotEmpty(token);
        Assert.NotEqual(TokenOf(transport.To("a@example.test").First()), token);
        await WithReviewsAsync(async r => Assert.NotNull(await r.ExchangeAsync(token, default)));
    }

    [DatabaseFact]
    public async Task An_overdue_review_given_to_a_new_owner_gets_a_working_link()
    {
        await AnnounceAsync();
        await PastDeadlineAsync();
        await WithDbAsync(async db =>
        {
            var b = await db.Objects.Where(o => o.ExternalId == "owner-b").Select(o => o.Id).SingleAsync();
            await db.GroupSettings.ExecuteUpdateAsync(u => u.SetProperty(g => g.OwnerId, b));
        });
        await ScheduleAsync();
        clock.Advance(TimeSpan.FromMinutes(16));
        await ScheduleAsync();
        await DeliverAsync();
        var token = TokenOf(transport.To("b@example.test").Single());
        await WithReviewsAsync(async r => Assert.NotNull(await r.ExchangeAsync(token, default)));
    }

    [DatabaseFact]
    public async Task Sending_again_stops_the_old_link()
    {
        await AnnounceAsync();
        var old = TokenOf(transport.To("a@example.test").Single());
        var id = await CountAsync(db => db.Reviews.Select(r => r.Id).SingleAsync());
        await WithReviewsAsync(r => r.ReissueAsync(id, false, "admin:test", default));
        await DeliverAsync();
        Assert.Equal(2, transport.To("a@example.test").Count());
        await WithReviewsAsync(async r => Assert.Null(await r.ExchangeAsync(old, default)));
    }

    private async Task<Seeded> SeedChangesAsync(DateTimeOffset slot)
    {
        await MigrateAsync();
        var seeded = await SeedAsync(groups: 1);
        directory.Set("owner-a", OwnerStatus.Enabled, "owner-a@example.test");
        await WithDbAsync(async db =>
        {
            var settings = await db.Settings.SingleAsync();
            settings.ScheduleJson = ScheduleRule.Write(Rule() with { Start = new DateOnly(2027, 1, 1) });
            settings.ChangePolicy = ChangePolicy.Mail;
            settings.ChangeMailSlotAt = slot;
            await db.SaveChangesAsync();
        });
        return seeded;
    }

    private Task AddChangeAsync(Seeded seeded) => WithDbAsync(async db =>
    {
        var source = await db.Sources.Select(s => s.Id).SingleAsync();
        db.Changes.Add(new MembershipChange { SourceId = source, GroupId = seeded.Groups[0], MemberId = seeded.Extra, Kind = ChangeKind.MemberAdded, At = clock.GetUtcNow() });
        await db.SaveChangesAsync();
    });

    [DatabaseFact]
    public async Task A_change_after_a_quiet_mail_time_waits_for_the_next_one()
    {
        // Yesterday 13.00 was the last slot handled; the 07.00 slot passes with no changes.
        var seeded = await SeedChangesAsync(new DateTimeOffset(2026, 11, 30, 13, 0, 0, TimeSpan.Zero));
        clock.SetUtcNow(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        await ScheduleAsync();
        clock.Advance(TimeSpan.FromMinutes(5));
        await AddChangeAsync(seeded);
        await ScheduleAsync();
        Assert.Equal(0, await CountAsync(db => db.Outbox.CountAsync(j => j.Kind == JobKind.Changes)));
    }

    [DatabaseFact]
    public async Task A_change_summary_survives_a_weekend_without_a_relay()
    {
        var seeded = await SeedChangesAsync(new DateTimeOffset(2026, 12, 1, 7, 0, 0, TimeSpan.Zero));
        await AddChangeAsync(seeded);
        clock.SetUtcNow(new DateTimeOffset(2026, 12, 1, 13, 1, 0, TimeSpan.Zero));
        await ScheduleAsync();
        transport.Failure = new MailFailure(new Msg("mail.timeout"), false);
        for (var i = 0; i < 70; i++)
        {
            await DeliverAsync();
            clock.Advance(TimeSpan.FromHours(1));
        }
        transport.Failure = null;
        await DeliverAsync();
        Assert.Single(transport.To("owner-a@example.test"));
        // Six audited retries, not one per hour.
        Assert.Equal(6, await CountAsync(db => db.Audit.CountAsync(a => a.Outcome == "retry-scheduled")));
    }

    [DatabaseFact]
    public async Task A_mail_that_failed_for_good_is_sent_when_retried_with_a_new_link()
    {
        await MigrateAsync();
        await SeedAsync(groups: 1);
        directory.Set("owner-a", OwnerStatus.Enabled, "a@example.test");
        await ScheduleAsync();
        clock.Advance(TimeSpan.FromMinutes(16));
        await ScheduleAsync();
        transport.Failure = new MailFailure(new Msg("mail.auth-failed"), true);
        await DeliverAsync();
        Assert.Equal(1, await CountAsync(db => db.Outbox.CountAsync(j => j.Kind == JobKind.Invitation && j.State == JobState.Failed)));
        transport.Failure = null;
        await using (var scope = services.CreateAsyncScope())
        {
            Assert.Equal(1, (await scope.ServiceProvider.GetRequiredService<MailControl>().ReadAsync(default)).Retryable);
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<OutboxDelivery>().RetryAsync(null, "admin:test", default));
        }
        await DeliverAsync();
        var token = TokenOf(transport.To("a@example.test").Single());
        await WithReviewsAsync(async r => Assert.NotNull(await r.ExchangeAsync(token, default)));
        Assert.Equal(1, await CountAsync(db => db.PacketLinks.CountAsync(l => l.RevokedAt == null)));
        Assert.Equal(0, await OpenAlertsAsync("packet:"));
    }

    [DatabaseFact]
    public async Task Retrying_a_mail_whose_reviews_are_closed_sends_nothing()
    {
        await MigrateAsync();
        await SeedAsync(groups: 1);
        directory.Set("owner-a", OwnerStatus.Enabled, "a@example.test");
        await ScheduleAsync();
        clock.Advance(TimeSpan.FromMinutes(16));
        await ScheduleAsync();
        transport.Failure = new MailFailure(new Msg("mail.auth-failed"), true);
        await DeliverAsync();
        transport.Failure = null;
        var id = await CountAsync(db => db.Reviews.Select(r => r.Id).SingleAsync());
        await WithReviewsAsync(r => r.CancelAsAdminAsync([id], "admin:test", default));
        await using (var scope = services.CreateAsyncScope())
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<OutboxDelivery>().RetryAsync(null, "admin:test", default));
        await DeliverAsync();
        Assert.Empty(transport.Sent);
    }

    [DatabaseFact]
    public async Task An_outage_ends_with_one_digest_of_every_open_alert()
    {
        await MigrateAsync();
        await SeedAsync(groups: 1);
        for (var i = 0; i < 30; i++)
        {
            await DigestAsync(a => a.SetAsync($"test:{i}", new Msg("alert.unowned", i), null, default));
            clock.Advance(TimeSpan.FromHours(1));
        }
        Assert.Equal(1, await CountAsync(db => db.Outbox.CountAsync(j => j.Kind == JobKind.Alert)));
    }

    private async Task DigestAsync(Func<AlertService, Task>? first = null)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
        var alerts = scope.ServiceProvider.GetRequiredService<AlertService>();
        await using var tx = await db.WriteAsync(default);
        if (first is not null) { await first(alerts); await db.SaveChangesAsync(); }
        await alerts.QueueDigestAsync(default);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    [DatabaseFact]
    public async Task Discarded_alerts_appear_in_the_next_digest()
    {
        await MigrateAsync();
        await SeedAsync(groups: 1);
        await DigestAsync(a => a.SetAsync("test:one", new Msg("alert.unowned", 3), null, default));
        Assert.Equal(1, await CountAsync(db => db.Outbox.CountAsync(j => j.Kind == JobKind.Alert && j.State == JobState.Pending)));
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<MailControl>().DiscardAsync("admin:test", default);
        clock.Advance(TimeSpan.FromHours(3));
        await DigestAsync();
        Assert.Equal(1, await CountAsync(db => db.Outbox.CountAsync(j => j.Kind == JobKind.Alert && j.State == JobState.Pending)));
    }

    [DatabaseFact]
    public async Task An_overdue_alert_clears_when_the_review_expires()
    {
        await AnnounceAsync();
        await PastDeadlineAsync();
        var id = await CountAsync(db => db.Reviews.Select(r => r.Id).SingleAsync());
        clock.Advance(TimeSpan.FromDays(35));
        await ScheduleAsync();
        Assert.Equal(ReviewState.Expired, await CountAsync(db => db.Reviews.Where(r => r.Id == id).Select(r => r.State).SingleAsync()));
        Assert.Equal(0, await OpenAlertsAsync($"review:{id}:overdue"));
    }

    [DatabaseFact]
    public async Task Review_alerts_clear_when_retention_deletes_the_review()
    {
        await AnnounceAsync();
        await PastDeadlineAsync();
        var id = await CountAsync(db => db.Reviews.Select(r => r.Id).SingleAsync());
        // As earlier releases left them: closed long ago, with alerts still open.
        await WithDbAsync(async db =>
        {
            var review = await db.Reviews.SingleAsync();
            review.State = ReviewState.IssueReported;
            review.ClosedAt = clock.GetUtcNow();
            db.Alerts.Add(new Alert { Key = $"review:{id}:issue", Message = new Msg("review.issue-alert").Encode(), OpenedAt = clock.GetUtcNow(), Revision = 1 });
            await db.SaveChangesAsync();
        });
        await RetainAsync();
        Assert.Equal((0, 1), (await OpenAlertsAsync($"review:{id}:overdue"), await OpenAlertsAsync($"review:{id}:issue")));
        clock.Advance(TimeSpan.FromDays(400));
        await RetainAsync();
        Assert.Equal(0, await CountAsync(db => db.Reviews.CountAsync()));
        Assert.Equal(0, await OpenAlertsAsync($"review:{id}:"));
    }

    private async Task RetainAsync()
    {
        var worker = new AcreWorker(services.GetRequiredService<IServiceScopeFactory>(), new WorkerPulse(clock), new WorkerSignal(clock), clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AcreWorker>.Instance);
        await using var scope = services.CreateAsyncScope();
        await worker.RetainAsync(scope.ServiceProvider, CancellationToken.None);
    }

    [DatabaseFact]
    public async Task Sending_again_after_a_mailbox_was_repaired_reaches_the_owner()
    {
        await AnnounceAsync();
        await WithDbAsync(async db =>
        {
            var r = await db.Reviews.SingleAsync();
            r.RejectedOwnerId = r.RoutedOwnerId; r.RejectedOwnerEmail = r.RoutedEmail;
            await db.SaveChangesAsync();
        });
        await ScheduleAsync();
        var id = await CountAsync(db => db.Reviews.Select(r => r.Id).SingleAsync());
        await WithReviewsAsync(r => r.ReissueAsync(id, false, "admin:test", default));
        Assert.Equal("a@example.test", await CountAsync(db => db.Reviews.Select(r => r.RoutedEmail).SingleAsync()));
    }

    [DatabaseFact]
    public async Task One_mail_per_recipient_follow_ups_reminders_and_decisions()
    {
        await MigrateAsync();
        var ids = await SeedAsync(groups: 300);
        directory.Set("owner-a", OwnerStatus.Enabled, "a@example.test");
        directory.Set("owner-b", OwnerStatus.Enabled, "b@example.test");
        directory.Set("owner-c", OwnerStatus.Enabled, "c@example.test");

        // The round starts; nothing is mailed until the packets settled.
        await ScheduleAsync();
        await DeliverAsync();
        Assert.Empty(transport.Sent);
        Assert.Equal(300, await CountAsync(db => db.Reviews.CountAsync(r => r.State == ReviewState.Open)));

        clock.Advance(TimeSpan.FromMinutes(16));
        await ScheduleAsync();
        await DeliverAsync();
        Assert.Equal(new[] { "a@example.test", "b@example.test", "c@example.test", Fallback }, transport.Sent.Select(m => m.To).Order().ToArray());
        Assert.Contains("288", transport.To(Fallback).Single().Message.Subject);
        Assert.Contains("6", transport.To("a@example.test").Single().Message.Subject);
        Assert.StartsWith("Hello ", transport.To("a@example.test").Single().Message.Body);
        Assert.Equal(300, await CountAsync(db => db.Reviews.CountAsync(r => r.AnnouncedAt != null && r.Deadline != null)));

        // A membership change and further passes send nothing.
        await WithDbAsync(async db =>
        {
            db.Edges.Add(new MembershipEdge { GroupId = ids.Groups[0], MemberId = ids.Extra });
            await db.SaveChangesAsync();
        });
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(20));
            await ScheduleAsync();
            await DeliverAsync();
        }
        Assert.Equal(4, transport.Sent.Count);
        var changed = await CountAsync(db => db.Reviews.Where(r => r.GroupId == ids.Groups[0]).Select(r => r.Id).SingleAsync());
        Assert.Equal(2, await CountAsync(db => db.Snapshots.CountAsync(s => s.ReviewId == changed)));

        // Owner C is disabled: the two groups move to the fallback, announced once a day at most.
        directory.Set("owner-c", OwnerStatus.Disabled);
        clock.Advance(TimeSpan.FromMinutes(31));
        await ScheduleAsync();
        await DeliverAsync();
        Assert.Equal(4, transport.Sent.Count);
        Assert.Equal(290, await CountAsync(db => db.Reviews.CountAsync(r => r.RoutedOwnerId == null && r.State == ReviewState.Open)));
        clock.Advance(TimeSpan.FromHours(23));
        await ScheduleAsync();
        await DeliverAsync();
        var followUp = transport.To(Fallback).Last();
        Assert.Equal(5, transport.Sent.Count);
        Assert.Contains("290", followUp.Message.Subject);
        Assert.Contains("2 more reviews came to this mailbox", followUp.Message.Body, StringComparison.Ordinal);

        // Owner A decides through the portal: a stale version is skipped, the rest is recorded and the packet closes.
        var token = Regex.Match(transport.To("a@example.test").Single().Message.Body, @"token=([A-Za-z0-9_\-]{43})").Groups[1].Value;
        await WithReviewsAsync(async reviews =>
        {
            var credential = await reviews.ExchangeAsync(token, default) ?? throw new InvalidOperationException("Token rejected.");
            var view = await reviews.PortalAsync(credential, default);
            Assert.Equal(PortalStatus.Ready, view.Status);
            Assert.Equal(6, view.Items.Length);
            var items = view.Items.Select(i => (i.ReviewId, i.Version)).ToList();
            items[0] = (items[0].ReviewId, items[0].Version + 1);
            var first = await reviews.DecideAsync(credential, items.Take(5).ToArray(), ReviewDecision.Approve, null, "203.0.113.7", default);
            Assert.Equal((4, 1), first);
            var rest = view.Items.Where(i => i.ReviewId == items[0].ReviewId || i.ReviewId == items[5].ReviewId).Select(i => (i.ReviewId, i.Version)).ToArray();
            Assert.Equal((2, 0), await reviews.DecideAsync(credential, rest, ReviewDecision.Issue, "Remove the intern.", null, default));
            Assert.Equal(PortalStatus.Done, (await reviews.PortalAsync(credential, default)).Status);
        });
        // Each decided item remembers when it was last reviewed.
        Assert.Equal(6, await CountAsync(db => db.GroupSettings.CountAsync(g => g.LastReviewedAt == clock.GetUtcNow())));
        // Each decision keeps the address it came from.
        Assert.Equal(4, await CountAsync(db => db.Decisions.CountAsync(d => d.ClientIp == "203.0.113.7")));

        // Only owner B is still waiting: one reminder, never a second one.
        clock.Advance(TimeSpan.FromDays(5));
        await ScheduleAsync();
        await DeliverAsync();
        clock.Advance(TimeSpan.FromDays(1));
        await ScheduleAsync();
        await DeliverAsync();
        var reminders = transport.Sent.Skip(5).ToArray();
        Assert.Equal(new[] { "b@example.test" }, reminders.Select(m => m.To).ToArray());
        Assert.StartsWith("Reminder", reminders[0].Message.Subject);
        Assert.DoesNotContain("token=", reminders[0].Message.Body);

        // The administrator approves fallback reviews in bulk.
        var fallbackItems = await CountAsync(db => db.Reviews.Where(r => r.RoutedOwnerId == null && r.State == ReviewState.Open)
            .OrderBy(r => r.Id).Take(50).Select(r => new { r.Id, r.Version }).ToArrayAsync());
        await WithReviewsAsync(async reviews =>
            Assert.Equal((50, 0), await reviews.DecideAsAdminAsync(fallbackItems.Select(r => (r.Id, r.Version)).ToArray(),
                ReviewDecision.Approve, null, "admin:test", null, default)));
        Assert.Equal(6, transport.Sent.Count);

        // The administrator can also decide owner B's reviews, and cancels everything else; nothing is mailed.
        var ownerB = await CountAsync(db => db.Reviews.Where(r => r.RoutedEmail == "b@example.test" && r.State == ReviewState.Open)
            .OrderBy(r => r.Id).Select(r => new { r.Id, r.Version }).ToArrayAsync());
        await WithReviewsAsync(async reviews =>
            Assert.Equal((1, 0), await reviews.DecideAsAdminAsync([(ownerB[0].Id, ownerB[0].Version)], ReviewDecision.Issue,
                "Wrong members.", "admin:test", "2001:db8::5", default)));
        Assert.Equal("2001:db8::5", await CountAsync(db => db.Decisions.Where(d => d.ReviewId == ownerB[0].Id).Select(d => d.ClientIp).SingleAsync()));
        var active = await CountAsync(db => db.Reviews.Where(r => r.State == ReviewState.Open || r.State == ReviewState.Blocked)
            .Select(r => r.Id).ToArrayAsync());
        await WithReviewsAsync(async reviews =>
            Assert.Equal((active.Length, 1), await reviews.CancelAsAdminAsync([.. active, ownerB[0].Id], "admin:test", default)));
        Assert.Equal(0, await CountAsync(db => db.Reviews.CountAsync(r => r.State == ReviewState.Open || r.State == ReviewState.Blocked)));
        Assert.Equal(0, await CountAsync(db => db.Packets.CountAsync(p => p.ClosedAt == null)));
        Assert.Equal(0, await CountAsync(db => db.PacketLinks.CountAsync(l => l.RevokedAt == null)));
        Assert.Equal(active.Length, await CountAsync(db => db.Audit.CountAsync(a => a.Action == "review.cancelled" && a.Actor == "admin:test")));
        clock.Advance(TimeSpan.FromDays(1));
        await ScheduleAsync();
        await DeliverAsync();
        Assert.Equal(6, transport.Sent.Count);
        Assert.Equal(0, await CountAsync(db => db.Reviews.CountAsync(r => r.State == ReviewState.Blocked || r.State == ReviewState.Open)));
    }

    [DatabaseFact]
    public async Task A_directory_outage_keeps_reviews_going_and_raises_one_alert()
    {
        await MigrateAsync();
        await SeedAsync(groups: 300);
        directory.Set("owner-a", OwnerStatus.Enabled, "a@example.test");
        directory.Set("owner-b", OwnerStatus.Enabled, "b@example.test");
        directory.Set("owner-c", OwnerStatus.Enabled, "c@example.test");
        await ScheduleAsync();
        clock.Advance(TimeSpan.FromMinutes(16));
        await ScheduleAsync();
        await DeliverAsync();
        Assert.Equal(4, transport.Sent.Count);

        // A short outage: routing goes on with the last good check, nothing is blocked, and after 30 minutes one alert
        // names the source instead of one alert per group.
        directory.Down = true;
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(20));
            await ScheduleAsync();
        }
        Assert.Equal(0, await CountAsync(db => db.Reviews.CountAsync(r => r.State == ReviewState.Blocked)));
        Assert.Equal(0, await OpenAlertsAsync("owner:group:"));
        Assert.Equal(1, await OpenAlertsAsync(ReviewService.OwnerChecksAlert));

        // Decisions always need a check that just succeeded.
        var ownerReview = await CountAsync(db => db.Reviews.Where(r => r.RoutedEmail == "a@example.test").OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.Version }).FirstAsync());
        await WithReviewsAsync(async reviews => Assert.Equal((0, 1),
            await reviews.DecideAsAdminAsync([(ownerReview.Id, ownerReview.Version)], ReviewDecision.Approve, null, "admin:test", null, default)));

        // After the grace period the owners' reviews wait as blocked; they keep their packet and the alert stays single.
        clock.Advance(TimeSpan.FromHours(25));
        await ScheduleAsync();
        clock.Advance(TimeSpan.FromMinutes(31));
        await ScheduleAsync();
        Assert.Equal(12, await CountAsync(db => db.Reviews.CountAsync(r => r.State == ReviewState.Blocked && r.PacketId != null)));
        Assert.Equal(0, await OpenAlertsAsync("owner:group:"));
        Assert.Equal(1, await OpenAlertsAsync(ReviewService.OwnerChecksAlert));

        // Recovery: everything is open again, the alert clears and nothing is announced twice.
        directory.Down = false;
        clock.Advance(TimeSpan.FromMinutes(2));
        await ScheduleAsync();
        await DeliverAsync();
        Assert.Equal(0, await CountAsync(db => db.Reviews.CountAsync(r => r.State == ReviewState.Blocked)));
        Assert.Equal(0, await OpenAlertsAsync(ReviewService.OwnerChecksAlert));
        Assert.Equal(4, transport.Sent.Count);
    }

    [DatabaseFact]
    public async Task A_flapping_condition_cannot_flood_the_fallback_with_digests()
    {
        await MigrateAsync();
        await SeedAsync(groups: 1);
        for (var i = 0; i < 100; i++)
        {
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
                var alerts = scope.ServiceProvider.GetRequiredService<AlertService>();
                await using var tx = await db.WriteAsync(default);
                await alerts.SetAsync("test:flapping", new Msg("alert.source-sync", "corp", i), null, default);
                await db.SaveChangesAsync();
                await alerts.QueueDigestAsync(default);
                await db.SaveChangesAsync();
                await tx.CommitAsync();
                await db.Outbox.Where(j => j.Kind == JobKind.Alert).ExecuteUpdateAsync(u => u.SetProperty(j => j.State, JobState.Accepted));
            }
            clock.Advance(TimeSpan.FromMinutes(6));
        }
        // Twelve digests five minutes apart, then one an hour: 20 in ten hours, at most 36 a day.
        Assert.Equal(20, await CountAsync(db => db.Outbox.CountAsync(j => j.Kind == JobKind.Alert)));
    }

    [DatabaseFact]
    public async Task The_daily_export_lists_groups_owners_and_members_once_a_day()
    {
        await MigrateAsync();
        await SeedAsync(groups: 3);
        await using var scope = services.CreateAsyncScope();
        var exports = scope.ServiceProvider.GetRequiredService<Acre.Administration.MembershipExports>();

        // Not before 02.00 in the organization's time zone (UTC here), then once a day.
        clock.SetUtcNow(new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero));
        await exports.RunDueAsync(default);
        Assert.Equal(0, await CountAsync(db => db.Exports.CountAsync()));
        clock.SetUtcNow(new DateTimeOffset(2026, 12, 2, 2, 15, 0, TimeSpan.Zero));
        await exports.RunDueAsync(default);
        await exports.RunDueAsync(default);
        var export = await CountAsync(db => db.Exports.SingleAsync());
        Assert.Equal((3, 3, new DateOnly(2026, 12, 2)), (export.Groups, export.Rows, export.Day));

        var csv = System.Text.Encoding.UTF8.GetString(await Acre.Administration.MembershipExports.ReadAsync(export, default));
        var lines = csv.TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.StartsWith("Review item,Review item source,Review item ID,Folder,Owner assignment,Owner,Owner mail", lines[0]);
        Assert.Equal("Group 0001,corp,group-1,,Direct,Owner A,owner-a@example.test,corp,Member,User,member@example.test,corp,member", lines[1]);
        Assert.Equal(1, await CountAsync(db => db.Audit.CountAsync(a => a.Action == "export.create")));
    }

    [DatabaseFact]
    public async Task Membership_changes_are_recorded_mailed_at_the_mail_times_or_start_a_review()
    {
        await MigrateAsync();
        var seeded = await SeedAsync(groups: 13);
        var groups = seeded.Groups;
        directory.Set("owner-a", OwnerStatus.Enabled, "owner-a@example.test");
        await WithDbAsync(async db =>
        {
            // No scheduled review is due, and this morning's summary already went out.
            var settings = await db.Settings.SingleAsync();
            settings.ScheduleJson = ScheduleRule.Write(Rule() with { Start = new DateOnly(2027, 1, 1) });
            settings.ChangeMailSlotAt = new DateTimeOffset(2026, 12, 1, 7, 0, 0, TimeSpan.Zero);
            var owner = await db.Objects.SingleAsync(o => o.ExternalId == "owner-a");
            var folder = new Folder { Name = "Shares", OwnerId = owner.Id, ChangePolicy = ChangePolicy.Mail };
            db.Folders.Add(folder);
            await db.SaveChangesAsync();
            var first = await db.GroupSettings.SingleAsync(g => g.GroupId == groups[0]);
            first.FolderId = folder.Id;
            first.Description = "Finance share";
            (await db.GroupSettings.SingleAsync(g => g.GroupId == groups[1])).ChangePolicy = ChangePolicy.Review;
            // Unowned, so its summary goes to the fallback mailbox.
            db.GroupSettings.Add(new GroupSetting { GroupId = groups[12], ChangePolicy = ChangePolicy.Mail });
            var sourceId = owner.SourceId;
            foreach (var index in new[] { 0, 1, 2, 12 })
                db.Changes.Add(new MembershipChange { SourceId = sourceId, GroupId = groups[index], MemberId = seeded.Extra, Kind = ChangeKind.MemberAdded, At = Start });
            await db.SaveChangesAsync();
        });

        await ScheduleAsync();
        // Record is handled at once, Review opened a review of group 2, Mail waits for 13.00.
        var review = await CountAsync(db => db.Reviews.SingleAsync());
        Assert.Equal((groups[1], Start), (review.GroupId, review.ChangesFrom));
        Assert.Equal(1, await CountAsync(db => db.Audit.CountAsync(a => a.Action == "review.changes")));
        Assert.Equal(2, await CountAsync(db => db.Changes.CountAsync(c => c.HandledAt == null)));
        Assert.Equal(0, await CountAsync(db => db.Outbox.CountAsync(j => j.Kind == JobKind.Changes)));
        await WithReviewsAsync(async reviews =>
        {
            var changes = await reviews.ReviewChangesAsync(review.Id, Start, PortalChange.Limit, default);
            Assert.Equal(("Extra", ChangeKind.MemberAdded), (changes.Single().MemberName, changes.Single().Kind));
        });

        clock.SetUtcNow(new DateTimeOffset(2026, 12, 1, 13, 5, 0, TimeSpan.Zero));
        await ScheduleAsync();
        await ScheduleAsync();
        Assert.Equal(0, await CountAsync(db => db.Changes.CountAsync(c => c.HandledAt == null)));
        var jobs = await CountAsync(db => db.Outbox.Where(j => j.Kind == JobKind.Changes).ToArrayAsync());
        Assert.Equal(2, jobs.Length);
        await DeliverAsync();
        var ownerMail = transport.To("owner-a@example.test").Single(m => m.Message.Subject.Contains("membership changes"));
        Assert.Contains("Group 0001", ownerMail.Message.Body);
        Assert.Contains("Finance share", ownerMail.Message.Body);
        Assert.Contains("Added: Extra <extra@example.test>", ownerMail.Message.Body);
        Assert.DoesNotContain("Group 0013", ownerMail.Message.Body);
        var fallbackMail = transport.To(Fallback).Single(m => m.Message.Subject.Contains("membership changes"));
        Assert.Contains("Group 0013", fallbackMail.Message.Body);

        // Nothing more until the next mail time.
        await ScheduleAsync();
        Assert.Equal(2, await CountAsync(db => db.Outbox.CountAsync(j => j.Kind == JobKind.Changes)));
    }

    [DatabaseFact]
    public async Task An_owner_who_is_also_the_fallback_mailbox_gets_both_summaries_without_stalling_the_worker()
    {
        await MigrateAsync();
        var seeded = await SeedAsync(groups: 13);
        var groups = seeded.Groups;
        await WithDbAsync(async db =>
        {
            var settings = await db.Settings.SingleAsync();
            settings.FallbackEmail = "owner-a@example.test";
            settings.ChangePolicy = ChangePolicy.Mail;
            // A zone with an offset: the mail slot must still be stored in UTC.
            settings.ScheduleJson = ScheduleRule.Write(Rule() with { Start = new DateOnly(2027, 1, 1), TimeZone = "Europe/Zurich" });
            settings.ChangeMailSlotAt = new DateTimeOffset(2026, 11, 30, 13, 0, 0, TimeSpan.Zero);
            var sourceId = await db.Sources.Select(s => s.Id).SingleAsync();
            // Group 1 belongs to owner A, group 13 has no owner and goes to the same mailbox as fallback.
            foreach (var index in new[] { 0, 12 })
                db.Changes.Add(new MembershipChange { SourceId = sourceId, GroupId = groups[index], MemberId = seeded.Extra, Kind = ChangeKind.MemberAdded, At = Start });
            await db.SaveChangesAsync();
        });

        await ScheduleAsync();
        var jobs = await CountAsync(db => db.Outbox.Where(j => j.Kind == JobKind.Changes).Select(j => j.Payload!).ToArrayAsync());
        Assert.Equal(2, jobs.Length);
        var payloads = jobs.Select(j => System.Text.Json.JsonSerializer.Deserialize<ChangeMailPayload>(j)!).ToArray();
        Assert.All(payloads, p => Assert.Equal("owner-a@example.test", p.To));
        Assert.Equal(new[] { false, true }, payloads.Select(p => p.Fallback).Order().ToArray());
        Assert.Equal(0, await CountAsync(db => db.Changes.CountAsync(c => c.HandledAt == null)));
    }

    [DatabaseFact]
    public async Task An_Entra_copy_of_an_AD_group_is_reviewed_through_the_AD_group_only()
    {
        await MigrateAsync();
        var seeded = await SeedAsync(groups: 1);
        const string sid = "S-1-5-21-1000-2000-3000-1105";
        long copy = 0, cloud = 0, adSource = 0;
        await WithDbAsync(async db =>
        {
            (await db.Settings.SingleAsync()).ChangePolicy = ChangePolicy.Review;
            var original = await db.Objects.SingleAsync(o => o.Id == seeded.Groups[0]);
            original.Sid = sid;
            adSource = original.SourceId;
            var entra = new DirectorySource { Kind = DirectoryKind.Entra, Name = "tenant", TenantId = "t", LastSuccessAt = Start };
            db.Sources.Add(entra);
            await db.SaveChangesAsync();
            DirectoryObject Group(string id, string? groupSid) => new()
            {
                SourceId = entra.Id, ExternalId = id, Kind = ObjectKind.Group, Name = "Group 0001", Sid = groupSid,
                CoverageComplete = true, MembershipAt = Start
            };
            var member = new DirectoryObject { SourceId = entra.Id, ExternalId = "cloud-member", Kind = ObjectKind.User, Name = "Member", Enabled = true };
            var synced = Group("entra-copy", sid);
            var cloudOnly = Group("entra-cloud", null);
            db.Objects.AddRange(member, synced, cloudOnly);
            await db.SaveChangesAsync();
            db.Edges.AddRange(new MembershipEdge { GroupId = synced.Id, MemberId = member.Id },
                new MembershipEdge { GroupId = cloudOnly.Id, MemberId = member.Id });
            // The same change shows on both sides of the sync; only the AD group acts on it.
            db.Changes.Add(new MembershipChange { SourceId = entra.Id, GroupId = synced.Id, MemberId = member.Id, Kind = ChangeKind.MemberAdded, At = Start });
            await db.SaveChangesAsync();
            (copy, cloud) = (synced.Id, cloudOnly.Id);
        });

        await ScheduleAsync();
        var reviewed = await CountAsync(db => db.Reviews.Where(r => r.State == ReviewState.Open || r.State == ReviewState.Blocked)
            .Select(r => r.GroupId).OrderBy(id => id).ToArrayAsync());
        // The same name alone links nothing: the cloud-only group keeps its own review.
        Assert.Equal(new[] { seeded.Groups[0], cloud }, reviewed);
        Assert.Equal(0, await CountAsync(db => db.Changes.CountAsync(c => c.HandledAt == null)));
        await WithReviewsAsync(async reviews =>
        {
            var error = await Assert.ThrowsAsync<UserError>(() => reviews.StartAsync(copy, "admin", default));
            Assert.Equal("err.group-linked", error.Text.Key);
        });
        var link = await CountAsync(db => GroupLinks.Query(db).SingleAsync());
        Assert.Equal((copy, seeded.Groups[0]), (link.CopyId, link.OriginalId));

        // Without its AD group under review, the copy is reviewed itself.
        await WithDbAsync(db => db.Sources.Where(s => s.Id == adSource).ExecuteUpdateAsync(u => u.SetProperty(s => s.Enabled, false)));
        await ScheduleAsync();
        var own = await CountAsync(db => db.Reviews.SingleAsync(r => r.GroupId == copy));
        Assert.Equal(ReviewState.Open, own.State);

        // Once the AD group is back, the copy's review is cancelled in favour of the AD group's.
        await WithDbAsync(db => db.Sources.Where(s => s.Id == adSource).ExecuteUpdateAsync(u => u.SetProperty(s => s.Enabled, true)));
        await ScheduleAsync();
        own = await CountAsync(db => db.Reviews.SingleAsync(r => r.GroupId == copy));
        Assert.Equal(ReviewState.Cancelled, own.State);
        Assert.Contains("close.group-linked", own.CloseReason);
    }

    [Fact]
    public void Change_mails_use_the_latest_mail_time_in_the_local_zone()
    {
        var zurich = TimeZoneInfo.FindSystemTimeZoneById("Europe/Zurich");
        // 06.30 UTC is 07.30 in Zurich in winter: the 07.00 slot of the same day, in UTC so PostgreSQL can store it.
        var slot = ReviewService.LatestChangeSlot("07:00,13:00", zurich, new DateTimeOffset(2026, 12, 1, 6, 30, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 7, 0, 0, TimeSpan.FromHours(1)), slot);
        Assert.Equal(TimeSpan.Zero, slot!.Value.Offset);
        // Before the first time of the day, the last slot of yesterday.
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 13, 0, 0, TimeSpan.FromHours(1)),
            ReviewService.LatestChangeSlot("13:00,07:00", zurich, new DateTimeOffset(2026, 12, 1, 5, 0, 0, TimeSpan.Zero)));
        Assert.Null(ChangeMail.Parse("07:00,07:00"));
        Assert.Null(ChangeMail.Parse("07:00,12:00,18:00"));
        Assert.Equal("07:00,13:00", ChangeMail.Write(ChangeMail.Parse("13:00, 7:00")!));
    }

    private Task<int> OpenAlertsAsync(string keyPrefix) =>
        CountAsync(db => db.Alerts.CountAsync(a => a.Key.StartsWith(keyPrefix) && a.ClearedAt == null));

    [DatabaseFact]
    public async Task The_brake_pauses_all_sending_until_resumed()
    {
        await MigrateAsync();
        await SeedAsync(groups: 5);
        directory.Set("owner-a", OwnerStatus.Enabled, "a@example.test");
        await WithDbAsync(async db =>
        {
            (await db.Settings.SingleAsync()).MailDailyLimit = 1;
            await db.SaveChangesAsync();
        });
        await ScheduleAsync();
        clock.Advance(TimeSpan.FromMinutes(16));
        await ScheduleAsync();
        await DeliverAsync();
        Assert.Single(transport.Sent);

        // A resend inside the window trips the brake: nothing goes out, and sending stays paused.
        var reviewId = await CountAsync(db => db.Reviews.Select(r => r.Id).FirstAsync());
        await WithReviewsAsync(reviews => reviews.ReissueAsync(reviewId, false, "admin:test", default));
        await DeliverAsync();
        Assert.Single(transport.Sent);
        Assert.True(await CountAsync(db => db.Settings.Select(s => s.MailPaused).SingleAsync()));
        Assert.Equal(1, await CountAsync(db => db.Outbox.CountAsync(j => j.State == JobState.Pending && j.Kind != JobKind.Alert)));

        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<MailControl>().ResumeAsync("admin:test", default);
        await DeliverAsync();
        Assert.Equal(2, transport.Sent.Count(m => m.Message.Subject.Contains("Access review", StringComparison.Ordinal)));
    }

    [DatabaseFact]
    public async Task Upgrade_cancels_the_old_queue_and_bundles_what_is_left()
    {
        var t0 = DateTimeOffset.UtcNow;
        clock.SetUtcNow(t0);
        var sent = t0.AddMinutes(-30).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var due = t0.AddDays(7).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AcreDb>().GetService<IMigrator>().MigrateAsync("20261205140939_SmtpSecurityMode");
        // The state an earlier release left behind: three open fallback reviews, one invitation sent, two still queued.
        await ExecuteAsync($$"""
            INSERT INTO "Settings" ("Id", "FallbackEmail", "BaseUrl", "Language", "ScheduleJson", "SnapshotHours", "RetentionDays", "SmtpPort",
                "SmtpSecurity", "SmtpHost", "SmtpSender", "SmtpTestedAt", "BrandName", "BrandColor", "BrandBase", "BrandFont", "BrandRadius", "BrandVersion")
            VALUES (1, '{{Fallback}}', 'https://acre.test', 'en', '{{ScheduleRule.Write(Rule())}}', 24, 365, 25, 1, 'smtp.test', 'acre@example.test',
                now(), 'Acre', '#0054a6', 'neutral', 'inter', 'default', 1);
            INSERT INTO "Sources" ("Id", "Kind", "Name", "Enabled", "Port", "StartTls", "UseGlobalCatalog", "SyncMinutes", "Revision", "LastSuccessAt")
            VALUES (1, 0, 'corp', true, 636, false, true, 60, 1, now());
            INSERT INTO "Objects" ("Id", "SourceId", "ExternalId", "Kind", "Name", "Missing", "Foreign", "CoverageComplete", "MembershipAt")
            SELECT g, 1, 'g' || g, 0, 'Group ' || g, false, false, true, now() FROM generate_series(1, 3) g;
            INSERT INTO "Reviews" ("Id", "GroupId", "OccurrenceAt", "OpenedAt", "State", "Version", "RoutedEmail", "RouteReason", "ForceFallback",
                "Overdue", "ReminderQueued", "ResponseDays", "ReminderDays", "FirstAcceptedAt", "Deadline")
            SELECT g, g, '2026-12-01T09:00:00Z', '2026-12-01T09:00:00Z', 1, 1, '{{Fallback}}', '{{OwnerReasons.Unowned}}', false, false, false, 7, 5,
                CASE WHEN g = 1 THEN '{{sent}}'::timestamptz END, CASE WHEN g = 1 THEN '{{due}}'::timestamptz END
            FROM generate_series(1, 3) g;
            INSERT INTO "Snapshots" ("ReviewId", "Version", "CapturedAt", "Fingerprint", "DataJson")
            SELECT g, 1, now(), 'f' || g, '{"GroupName":"Group","SourceName":"corp","Direct":[],"Effective":[],"Groups":[],"Edges":[]}' FROM generate_series(1, 3) g;
            INSERT INTO "Invitations" ("Id", "ReviewId", "Version", "Digest", "Email", "IssuedAt")
            SELECT g, g, 1, 'd' || g, '{{Fallback}}', now() FROM generate_series(1, 3) g;
            INSERT INTO "Outbox" ("Id", "Key", "Kind", "State", "ReviewId", "InvitationId", "ProtectedToken", "CreatedAt", "DueAt", "Attempts", "AcceptedAt")
            SELECT g, 'invite:' || g, 0, CASE WHEN g = 1 THEN 1 ELSE 0 END, g, g, CASE WHEN g = 1 THEN NULL ELSE 'secret' END, now(), now(), 0,
                CASE WHEN g = 1 THEN '{{sent}}'::timestamptz END
            FROM generate_series(1, 3) g;
            SELECT setval(pg_get_serial_sequence('"' || t || '"', 'Id'), 100) FROM (VALUES ('Outbox'), ('Reviews'), ('Invitations'), ('Objects'), ('Sources')) v(t);
            """);
        await MigrateAsync();

        Assert.Equal(0, await CountAsync(db => db.Outbox.CountAsync(j => j.State == JobState.Pending)));
        Assert.Equal(0, await CountAsync(db => db.Outbox.CountAsync(j => j.ProtectedToken != null)));
        var packet = await CountAsync(db => db.Packets.SingleAsync());
        Assert.Equal(Fallback, packet.Email);
        Assert.Equal(t0.AddMinutes(-30).ToUnixTimeSeconds(), packet.LastMailAt?.ToUnixTimeSeconds());
        Assert.Equal(1, await CountAsync(db => db.Reviews.CountAsync(r => r.AnnouncedAt != null)));
        Assert.Equal(3, await CountAsync(db => db.Reviews.CountAsync(r => r.PacketId == packet.Id)));

        // The two unannounced reviews go out together, a day after the last mail of the old release.
        await PlanAsync();
        await DeliverAsync();
        Assert.Empty(transport.Sent);
        clock.Advance(TimeSpan.FromDays(1));
        await PlanAsync();
        await DeliverAsync();
        Assert.Single(transport.Sent);
        Assert.Contains("2 more reviews came to this mailbox", transport.Sent[0].Message.Body, StringComparison.Ordinal);
    }

    private static ScheduleRule Rule() => new(Recurrence.Monthly, new DateOnly(2026, 11, 1), new TimeOnly(9, 0), "UTC", 1, 1, 7, 5);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new Npgsql.NpgsqlConnection(postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task MigrateAsync()
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AcreDb>().Database.MigrateAsync();
    }

    private sealed record Seeded(long[] Groups, long Extra);

    /// <summary>Groups 1-6 belong to owner A, 7-10 to B, 11-12 to C; the rest has no owner.</summary>
    private async Task<Seeded> SeedAsync(int groups)
    {
        Seeded? seeded = null;
        await WithDbAsync(async db =>
        {
            db.Settings.Add(new Settings
            {
                FallbackEmail = Fallback, BaseUrl = "https://acre.test", ScheduleJson = ScheduleRule.Write(Rule()), SmtpHost = "smtp.test",
                SmtpSender = "acre@example.test", SmtpTestedAt = Start
            });
            var source = new DirectorySource { Kind = DirectoryKind.AdDs, Name = "corp", Host = "dc.test", LastSuccessAt = Start };
            db.Sources.Add(source);
            await db.SaveChangesAsync();
            DirectoryObject User(string id, string name) => new()
            {
                SourceId = source.Id, ExternalId = id, Kind = ObjectKind.User, Name = name, Address = $"{id}@example.test", Enabled = true,
                CoverageComplete = true, MembershipAt = Start
            };
            var owners = new[] { User("owner-a", "Owner A"), User("owner-b", "Owner B"), User("owner-c", "Owner C") };
            var member = User("member", "Member");
            var extra = User("extra", "Extra");
            db.Objects.AddRange([.. owners, member, extra]);
            var created = Enumerable.Range(1, groups).Select(i => new DirectoryObject
            {
                SourceId = source.Id, ExternalId = $"group-{i}", Kind = ObjectKind.Group, Name = $"Group {i:D4}", CoverageComplete = true, MembershipAt = Start
            }).ToArray();
            db.Objects.AddRange(created);
            await db.SaveChangesAsync();
            for (var i = 0; i < created.Length; i++)
            {
                db.Edges.Add(new MembershipEdge { GroupId = created[i].Id, MemberId = member.Id });
                long? owner = i < 6 ? owners[0].Id : i < 10 ? owners[1].Id : i < 12 ? owners[2].Id : null;
                if (owner is not null)
                    db.GroupSettings.Add(new GroupSetting { GroupId = created[i].Id, OwnerId = owner });
            }
            await db.SaveChangesAsync();
            seeded = new Seeded(created.Select(g => g.Id).ToArray(), extra.Id);
        });
        return seeded!;
    }

    /// <summary>One scheduler pass, as the worker runs it.</summary>
    private async Task ScheduleAsync()
    {
        // Snapshots must stay fresh while the clock moves on.
        await WithDbAsync(db => db.Objects.ExecuteUpdateAsync(u => u.SetProperty(o => o.MembershipAt, clock.GetUtcNow())));
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
        await using (var tx = await db.WriteAsync(default))
        {
            await scope.ServiceProvider.GetRequiredService<OwnershipMonitor>().SummarizeAsync(default);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        await scope.ServiceProvider.GetRequiredService<ReviewService>().TickAsync(default);
    }

    private async Task PlanAsync()
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ReviewService>().PlanMailAsync(default);
    }

    /// <summary>Outbox passes until nothing is due. Alert digests are left out: they are not review mail.</summary>
    private async Task DeliverAsync()
    {
        await WithDbAsync(db => db.Outbox.Where(j => j.Kind == JobKind.Alert && j.State == JobState.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.State, JobState.Cancelled)));
        for (var pass = 0; pass < 50; pass++)
        {
            var before = transport.Sent.Count;
            await using (var scope = services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<OutboxDelivery>().TickAsync(default);
            if (transport.Sent.Count == before)
                return;
        }
    }

    private async Task WithDbAsync(Func<AcreDb, Task> act)
    {
        await using var scope = services.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<AcreDb>());
    }

    private async Task<T> CountAsync<T>(Func<AcreDb, Task<T>> read)
    {
        await using var scope = services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<AcreDb>());
    }

    private async Task WithReviewsAsync(Func<ReviewService, Task> act)
    {
        await using var scope = services.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<ReviewService>());
    }

    private sealed class FakeDirectory : IDirectoryConnector
    {
        private readonly Dictionary<string, OwnerLookup> owners = new(StringComparer.Ordinal);
        public DirectoryKind Kind => DirectoryKind.AdDs;
        public void Set(string id, OwnerStatus status, string? address = null)
        {
            lock (owners)
                owners[id] = new OwnerLookup(status, address);
        }
        public Task TestAsync(DirectorySource source, CancellationToken ct) => Task.CompletedTask;
        public Task<DirectoryInventory> ReadAsync(DirectorySource source, CancellationToken ct) => throw new NotSupportedException();
        /// <summary>Simulates an unreachable directory: every owner lookup fails.</summary>
        public bool Down { get; set; }
        public Task<OwnerLookup> LookupOwnerAsync(DirectorySource source, string externalId, CancellationToken ct)
        {
            if (Down)
                throw new DirectoryFailure("dir.test-timeout");
            lock (owners)
                return Task.FromResult(owners.TryGetValue(externalId, out var found) ? found : new OwnerLookup(OwnerStatus.Missing));
        }
    }

    private sealed class RecordingTransport : IMailTransport
    {
        private readonly List<(string To, MailMessageText Message)> sent = [];
        public MailFailure? Failure { get; set; }
        public IReadOnlyList<(string To, MailMessageText Message)> Sent { get { lock (sent) return sent.ToArray(); } }
        public IEnumerable<(string To, MailMessageText Message)> To(string address) => Sent.Where(m => m.To == address);
        public Task SendAsync(Settings settings, string recipient, MailMessageText message, CancellationToken ct)
        {
            if (Failure is { } failure) throw failure;
            lock (sent)
                sent.Add((recipient, message));
            return Task.CompletedTask;
        }
    }
}
