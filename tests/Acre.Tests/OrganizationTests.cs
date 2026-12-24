using Acre.Audit;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Acre.Organization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Testcontainers.PostgreSql;
using Xunit;

namespace Acre.Tests;

/// <summary>Folder rules (an owner on create, replace but never remove, no cycles) and the change history of directory syncs.</summary>
public sealed class OrganizationTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private const string Actor = "admin:test";
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly FakeTimeProvider clock = new(Start);
    private readonly InventoryDirectory directory = new();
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
        collection.AddSingleton<WorkerSignal>();
        collection.AddScoped<AuditLog>();
        collection.AddScoped<AlertService>();
        collection.AddScoped<OwnershipMonitor>();
        collection.AddScoped<OrganizationService>();
        collection.AddScoped<FolderRuleService>();
        collection.AddScoped(sp => new DirectoryService(sp.GetRequiredService<AcreDb>(), sp.GetRequiredService<AlertService>(),
            sp.GetRequiredService<AuditLog>(), sp.GetRequiredService<SecretBox>(), sp.GetRequiredService<WorkerSignal>(), clock, [directory]));
        services = collection.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AcreDb>().Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await services.DisposeAsync();
        await postgres.DisposeAsync();
    }

    [DatabaseFact]
    public async Task Folders_need_an_owner_that_can_be_replaced_but_not_removed()
    {
        var (alice, bob) = await SeedPeopleAsync();
        await using var scope = services.CreateAsyncScope();
        var organization = scope.ServiceProvider.GetRequiredService<OrganizationService>();

        var missing = await Assert.ThrowsAsync<UserError>(() => organization.CreateFolderAsync("IT", null, null, Actor, default));
        Assert.Equal("err.folder-owner-required", missing.Text.Key);
        var it = await organization.CreateFolderAsync(" IT ", null, alice, Actor, default);
        var apps = await organization.CreateFolderAsync("Apps", it, alice, Actor, default);
        var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
        Assert.Equal("IT", (await db.Folders.AsNoTracking().SingleAsync(f => f.Id == it)).Name);

        var cleared = await Assert.ThrowsAsync<UserError>(() => organization.SetFolderOwnerAsync(it, null, Actor, default));
        Assert.Equal("err.folder-owner-required", cleared.Text.Key);
        Assert.True(await organization.SetFolderOwnerAsync(it, bob, Actor, default));

        // Handing over is allowed, clearing every assignment of a folder owner is not.
        var reassign = await Assert.ThrowsAsync<UserError>(() => organization.ReassignOwnerAsync(alice, null, Actor, default));
        Assert.Equal("err.folder-owner-reassign", reassign.Text.Key);
        Assert.Equal((0, 1), await organization.ReassignOwnerAsync(alice, bob, Actor, default));

        // A folder cannot move into its own subtree; moving to the root and back works.
        var cycle = await Assert.ThrowsAsync<UserError>(() => organization.MoveFolderAsync(it, apps, Actor, default));
        Assert.Equal("err.folder-parent", cycle.Text.Key);
        Assert.True(await organization.MoveFolderAsync(apps, null, Actor, default));
        Assert.False(await organization.MoveFolderAsync(apps, null, Actor, default));
        Assert.True(await organization.MoveFolderAsync(it, apps, Actor, default));
        Assert.True(await organization.RenameFolderAsync(it, "Informatik", Actor, default));
        Assert.False(await organization.RenameFolderAsync(it, "Informatik ", Actor, default));

        // Saving name and place together: an invalid place saves neither.
        var failed = await Assert.ThrowsAsync<UserError>(() => organization.UpdateFolderAsync(it, "IT", 999_999, Actor, default));
        Assert.Equal("err.folder-parent", failed.Text.Key);
        db.ChangeTracker.Clear();
        var unchanged = await db.Folders.AsNoTracking().SingleAsync(f => f.Id == it);
        Assert.Equal(("Informatik", (long?)apps), (unchanged.Name, unchanged.ParentId));
        Assert.Equal(1, await db.Audit.CountAsync(a => a.Action == "folder.rename"));
        Assert.True(await organization.UpdateFolderAsync(it, "IT", null, Actor, default));
        Assert.False(await organization.UpdateFolderAsync(it, " IT ", null, Actor, default));
    }

    [DatabaseFact]
    public async Task A_single_failed_sync_between_good_ones_raises_no_alert()
    {
        var source = await SeedSourceAsync();
        var key = $"directory:{source}:sync";
        async Task<bool> AlertOpenAsync() => await CountAsync(db => db.Alerts.CountAsync(a => a.Key == key && a.ClearedAt == null)) > 0;

        directory.Next = Inventory(("g1", ["u1"]));
        await SyncAsync(source);

        // One slow Graph page: shown on the source, no alert.
        directory.Failure = new DirectoryFailure("graph.timeout");
        clock.Advance(TimeSpan.FromMinutes(20));
        await SyncAsync(source);
        Assert.False(await AlertOpenAsync());
        Assert.Equal(1, await CountAsync(db => db.Sources.CountAsync(s => s.Id == source && s.LastError != null)));

        // The second failure in a row is an alert; the next good run clears it.
        clock.Advance(TimeSpan.FromMinutes(20));
        await SyncAsync(source);
        Assert.True(await AlertOpenAsync());
        directory.Failure = null;
        clock.Advance(TimeSpan.FromMinutes(20));
        await SyncAsync(source);
        Assert.False(await AlertOpenAsync());

        // A source that never synchronized alerts at once.
        var fresh = await SeedSourceAsync("fresh");
        directory.Failure = new DirectoryFailure("graph.timeout");
        await SyncAsync(fresh);
        Assert.Equal(1, await CountAsync(db => db.Alerts.CountAsync(a => a.Key == $"directory:{fresh}:sync" && a.ClearedAt == null)));
        directory.Failure = null;
    }

    [DatabaseFact]
    public async Task Changes_after_a_password_rotation_are_recorded()
    {
        var source = await SeedSourceAsync();
        directory.Next = Inventory(("g1", ["u1"]));
        await SyncAsync(source);
        clock.Advance(TimeSpan.FromHours(1));
        await using (var scope = services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<DirectoryService>();
            await service.SaveSourceAsync(source, new SourceInput(DirectoryKind.AdDs, "corp", true, 60, "dc.test", 636, false, true,
                null, null, null, null, null, "new-password", false), Actor, default);
            Assert.Null(await service.TestSourceAsync(source, Actor, default));
        }
        directory.Next = Inventory(("g1", ["u1", "u2"]));
        await SyncAsync(source);
        Assert.Equal(2, await CountAsync(db => db.Edges.CountAsync()));
        Assert.Contains(("g1", "u2", ChangeKind.MemberAdded), (await ChangesAsync()).Select(c => (c.Group, c.Member, c.Kind)));
    }

    [DatabaseFact]
    public async Task A_restart_during_a_sync_does_not_block_the_source()
    {
        var source = await SeedSourceAsync();
        directory.Hang = true;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using (var scope = services.CreateAsyncScope())
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.ServiceProvider.GetRequiredService<DirectoryService>().RunDueAsync(stop.Token));
        directory.Hang = false;
        directory.Next = Inventory(("g1", ["u1"]));
        clock.Advance(TimeSpan.FromMinutes(1));
        await using (var scope = services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<DirectoryService>();
            await service.RecoverInterruptedAsync(default);
            await service.RunDueAsync(default);
        }
        Assert.NotNull(await CountAsync(db => db.Sources.Select(s => s.LastSuccessAt).SingleAsync()));
    }

    [DatabaseFact]
    public async Task A_source_interrupted_twice_waits_for_its_interval()
    {
        await SeedSourceAsync();
        await WithDbAsync(async db =>
        {
            var id = await db.Sources.Select(s => s.Id).SingleAsync();
            var interrupted = new Msg("dir.interrupted").Encode();
            db.SyncRuns.Add(new SyncRun { SourceId = id, StartedAt = clock.GetUtcNow(), CompletedAt = clock.GetUtcNow(), Error = interrupted });
            await db.SaveChangesAsync();
            db.SyncRuns.Add(new SyncRun { SourceId = id, StartedAt = clock.GetUtcNow() });
            await db.Sources.ExecuteUpdateAsync(u => u.SetProperty(s => s.SyncRequestedAt, (DateTimeOffset?)null));
            await db.SaveChangesAsync();
        });
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DirectoryService>().RecoverInterruptedAsync(default);
        Assert.Equal(0, await CountAsync(db => db.SyncRuns.CountAsync(r => r.CompletedAt == null)));
        Assert.Null(await CountAsync(db => db.Sources.Select(s => s.SyncRequestedAt).SingleAsync()));
    }

    [DatabaseFact]
    public async Task An_unexpected_error_during_a_sync_closes_the_run()
    {
        var source = await SeedSourceAsync();
        directory.Crash = new InvalidOperationException("test");
        await using (var scope = services.CreateAsyncScope())
            await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<DirectoryService>().RunDueAsync(default));
        Assert.Equal(0, await CountAsync(db => db.SyncRuns.CountAsync(r => r.CompletedAt == null)));
        directory.Crash = null;
        directory.Next = Inventory(("g1", ["u1"]));
        await SyncAsync(source);
        Assert.NotNull(await CountAsync(db => db.Sources.Select(s => s.LastSuccessAt).SingleAsync()));
    }

    [DatabaseFact]
    public async Task Pausing_an_item_does_not_log_a_schedule_change()
    {
        await SeedPeopleAsync();
        long id = 0;
        await WithDbAsync(async db =>
        {
            var g = new DirectoryObject { SourceId = await db.Sources.Select(s => s.Id).SingleAsync(), ExternalId = "g", Kind = ObjectKind.Group, Name = "G" };
            db.Objects.Add(g); await db.SaveChangesAsync(); id = g.Id;
        });
        var rule = new ScheduleRule(Recurrence.Monthly, new DateOnly(2026, 1, 1), new TimeOnly(8, 0), "UTC", 1, 1, 14, 7);
        await using var scope = services.CreateAsyncScope();
        var o = scope.ServiceProvider.GetRequiredService<OrganizationService>();
        await o.SetGroupScheduleAsync(id, rule, null, Actor, default);
        await o.SetGroupScheduleAsync(id, rule, "on hold", Actor, default);
        Assert.Equal(1, await CountAsync(db => db.Audit.CountAsync(a => a.Action == "group.schedule.change")));
    }

    [DatabaseFact]
    public async Task Syncs_record_membership_changes_after_the_baseline()
    {
        var source = await SeedSourceAsync();

        // The first sync is the baseline.
        directory.Next = Inventory(("g1", ["u1"]), ("g2", ["u1", "u2"]), ("g3", ["u2"]));
        await SyncAsync(source);
        Assert.Equal(0, await CountAsync(db => db.Changes.CountAsync()));
        Assert.Equal(4, await CountAsync(db => db.Edges.CountAsync()));

        // g1 gains u2, g2 loses u2, g3 is read incompletely, g4 is new with a member.
        clock.Advance(TimeSpan.FromHours(1));
        var second = Inventory(("g1", ["u1", "u2"]), ("g2", ["u1"]), ("g3", []), ("g4", ["u1"]));
        second.Groups["g3"].Incomplete("dir.test-timeout");
        directory.Next = second;
        await SyncAsync(source);
        var changes = await ChangesAsync();
        Assert.Equal(
            new[] { ("g1", "u2", ChangeKind.MemberAdded), ("g2", "u2", ChangeKind.MemberRemoved), ("g4", (string?)null, ChangeKind.GroupAdded) },
            changes.Select(c => (c.Group, c.Member, c.Kind)).Order().ToArray());
        Assert.All(changes, c => Assert.Equal(Start.AddHours(1), c.At));

        // g1 disappears and comes back later; g4 loses its member.
        clock.Advance(TimeSpan.FromHours(1));
        directory.Next = Inventory(("g2", ["u1"]), ("g3", ["u2"]), ("g4", []));
        await SyncAsync(source);
        clock.Advance(TimeSpan.FromHours(1));
        directory.Next = Inventory(("g1", ["u1", "u2"]), ("g2", ["u1"]), ("g3", ["u2"]), ("g4", []));
        await SyncAsync(source);
        var later = (await ChangesAsync()).Where(c => c.At > Start.AddHours(1)).Select(c => (c.Group, c.Member, c.Kind)).Order().ToArray();
        Assert.Equal(
            new[] { ("g1", (string?)null, ChangeKind.GroupAdded), ("g1", null, ChangeKind.GroupRemoved), ("g4", "u1", ChangeKind.MemberRemoved) },
            later);

        // The history query resolves names and filters by the folder a group is in now.
        await WithDbAsync(async db =>
        {
            var folder = new Folder { Name = "Apps" };
            db.Folders.Add(folder);
            await db.SaveChangesAsync();
            var g4 = await db.Objects.SingleAsync(o => o.ExternalId == "g4");
            db.GroupSettings.Add(new GroupSetting { GroupId = g4.Id, FolderId = folder.Id });
            await db.SaveChangesAsync();
            var all = await Acre.Administration.ChangeHistory.Newest(Acre.Administration.ChangeHistory.Query(db)).ToArrayAsync();
            Assert.Equal(6, all.Length);
            Assert.Equal(ChangeKind.GroupAdded, all[0].Kind);
            var removed = all.Single(c => c.Kind == ChangeKind.MemberRemoved && c.GroupName == "G4");
            Assert.Equal(("U1", "u1@example.test", ObjectKind.User, "corp"), (removed.MemberName, removed.MemberAddress, removed.MemberKind, removed.Source));
            var inFolder = await Acre.Administration.ChangeHistory.InFolders(Acre.Administration.ChangeHistory.Query(db), [folder.Id]).ToArrayAsync();
            Assert.Equal(new[] { ChangeKind.MemberRemoved, ChangeKind.GroupAdded }, inFolder.Select(c => c.Kind).Order().ToArray());
            Assert.All(inFolder, c => Assert.Equal(folder.Id, c.FolderId));
        });
    }

    [DatabaseFact]
    public async Task The_first_complete_read_of_a_group_is_its_baseline()
    {
        var source = await SeedSourceAsync();
        directory.Next = Inventory(("g1", ["u1"]));
        await SyncAsync(source);

        // g2 is new but read only partly: u2 was missed.
        clock.Advance(TimeSpan.FromHours(1));
        var partial = Inventory(("g1", ["u1"]), ("g2", ["u1"]));
        partial.Groups["g2"].Incomplete("dir.test-timeout");
        directory.Next = partial;
        await SyncAsync(source);
        // Its first complete read finds u2, which is not a change.
        clock.Advance(TimeSpan.FromHours(1));
        directory.Next = Inventory(("g1", ["u1"]), ("g2", ["u1", "u2"]));
        await SyncAsync(source);
        Assert.Equal(new[] { ("g2", (string?)null, ChangeKind.GroupAdded) }, (await ChangesAsync()).Select(c => (c.Group, c.Member, c.Kind)).ToArray());

        // From then on its changes are recorded.
        clock.Advance(TimeSpan.FromHours(1));
        directory.Next = Inventory(("g1", ["u1"]), ("g2", ["u1"]));
        await SyncAsync(source);
        Assert.Contains(("g2", "u2", ChangeKind.MemberRemoved), (await ChangesAsync()).Select(c => (c.Group, c.Member, c.Kind)));
    }

    [DatabaseFact]
    public async Task Groups_in_a_scope_that_could_not_be_read_stay_blocked_instead_of_removed()
    {
        var source = await SeedSourceAsync();
        directory.Next = Inventory(("g1", ["u1"]), ("folder:1:a:b", ["u1"]), ("folder:10:a:b", ["u2"]));
        await SyncAsync(source);

        // One folder's permissions fail to load: its group keeps its members and is blocked, not removed.
        // folder:10 shares the digits but not the scope, so its absence is a real removal.
        clock.Advance(TimeSpan.FromHours(1));
        var unread = Inventory(("g1", ["u1"]));
        unread.MarkUnread("folder:1:", new Msg("app.unavailable"));
        directory.Next = unread;
        await SyncAsync(source);
        await WithDbAsync(async db =>
        {
            var kept = await db.Objects.SingleAsync(o => o.ExternalId == "folder:1:a:b");
            Assert.False(kept.Missing);
            Assert.False(kept.CoverageComplete);
            Assert.NotNull(kept.CoverageError);
            Assert.Equal(1, await db.Edges.CountAsync(e => e.GroupId == kept.Id));
            Assert.True(await db.Objects.Where(o => o.ExternalId == "folder:10:a:b").Select(o => o.Missing).SingleAsync());
        });
        Assert.Equal(new[] { ("folder:10:a:b", (string?)null, ChangeKind.GroupRemoved) },
            (await ChangesAsync()).Select(c => (c.Group, c.Member, c.Kind)).ToArray());

        // Read again, it is complete and nothing about it changed.
        clock.Advance(TimeSpan.FromHours(1));
        directory.Next = Inventory(("g1", ["u1"]), ("folder:1:a:b", ["u1"]));
        await SyncAsync(source);
        Assert.True(await CountAsync(db => db.Objects.Where(o => o.ExternalId == "folder:1:a:b").Select(o => o.CoverageComplete).SingleAsync()));
        Assert.Single(await ChangesAsync());

        // Gone while its scope was read is a removal.
        clock.Advance(TimeSpan.FromHours(1));
        directory.Next = Inventory(("g1", ["u1"]));
        await SyncAsync(source);
        Assert.Contains(("folder:1:a:b", (string?)null, ChangeKind.GroupRemoved), (await ChangesAsync()).Select(c => (c.Group, c.Member, c.Kind)));
    }

    [DatabaseFact]
    public async Task A_sync_keeps_the_SID_of_each_group()
    {
        var source = await SeedSourceAsync();
        var inventory = Inventory(("g1", ["u1"]), ("g2", ["u1"]));
        inventory.Observe(new ObservedObject("g1", ObjectKind.Group, "G1", HasMetadata: true, Sid: "s-1-5-21-1-2-3-1105"));
        directory.Next = inventory;
        await SyncAsync(source);
        Assert.Equal("S-1-5-21-1-2-3-1105", await CountAsync(db => db.Objects.Where(o => o.ExternalId == "g1").Select(o => o.Sid).SingleAsync()));

        // A group that is no longer synchronized loses its SID, and with it the link to its AD group.
        clock.Advance(TimeSpan.FromHours(1));
        directory.Next = Inventory(("g1", ["u1"]), ("g2", ["u1"]));
        await SyncAsync(source);
        Assert.Null(await CountAsync(db => db.Objects.Where(o => o.ExternalId == "g1").Select(o => o.Sid).SingleAsync()));
    }

    [DatabaseFact]
    public async Task A_sync_keeps_account_details_and_does_not_lose_sign_in_dates_to_a_failed_read()
    {
        var source = await SeedSourceAsync();
        var signIn = Start.AddDays(-20).AddTicks(1234567);
        async Task<DirectoryObject> SyncUserAsync(DateTimeOffset? at, bool read, Msg? error = null)
        {
            var inventory = Inventory(("g1", ["u1"]));
            inventory.Observe(new ObservedObject("u1", ObjectKind.User, "U1", Enabled: true, HasMetadata: true, Sid: "s-1-5-21-1-2-3-1200",
                LastSignInAt: at, CreatedAt: Start.AddYears(-3), ExpiresAt: Start.AddDays(30)));
            (inventory.SignInsRead, inventory.SignInError) = (read, error);
            directory.Next = inventory;
            clock.Advance(TimeSpan.FromHours(1));
            await SyncAsync(source);
            return await CountAsync(db => db.Objects.AsNoTracking().SingleAsync(o => o.ExternalId == "u1"));
        }
        Task<DateTimeOffset?> ReadAtAsync() => CountAsync(db => db.Sources.Select(s => s.SignInsReadAt).SingleAsync());
        Task<bool> AlertAsync() => CountAsync(db => db.Alerts.AnyAsync(a => a.Key == $"directory:{source}:signins" && a.ClearedAt == null));

        var user = await SyncUserAsync(signIn, true);
        Assert.Equal(("S-1-5-21-1-2-3-1200", Start.AddDays(-20), Start.AddYears(-3), Start.AddDays(30)),
            (user.Sid, user.LastSignInAt, user.AccountCreatedAt, user.AccountExpiresAt));
        var readAt = await ReadAtAsync();
        Assert.Equal(clock.GetUtcNow(), readAt);

        // The permission is gone: the sync still counts, the known date stays, and someone hears about it.
        user = await SyncUserAsync(null, false, new Msg("graph.signins-forbidden"));
        Assert.Equal(Start.AddDays(-20), user.LastSignInAt);
        Assert.Equal(readAt, await ReadAtAsync());
        Assert.True(await AlertAsync());
        Assert.Equal(clock.GetUtcNow(), await CountAsync(db => db.Sources.Select(s => s.LastSuccessAt).SingleAsync()));
        // A passing failure neither raises nor clears it; the next good read does.
        await SyncUserAsync(null, false, new Msg("graph.signins-failed", new Msg("graph.timeout")));
        Assert.True(await AlertAsync());
        user = await SyncUserAsync(null, true);
        Assert.Null(user.LastSignInAt);
        Assert.False(await AlertAsync());

        // Not read at all any more: old dates must not look current.
        await SyncUserAsync(signIn, true);
        user = await SyncUserAsync(null, false);
        Assert.Null(user.LastSignInAt);
        Assert.Null(await ReadAtAsync());
    }

    [DatabaseFact]
    public async Task A_sync_keeps_first_and_last_name_of_users_for_the_mail_greeting()
    {
        var source = await SeedSourceAsync();
        var inventory = Inventory(("g1", ["u1"]));
        inventory.Observe(new ObservedObject("u1", ObjectKind.User, "Muster Max", "u1@example.test", true, true, GivenName: " Max ", Surname: "Muster"));
        directory.Next = inventory;
        await SyncAsync(source);
        Assert.Equal("Max|Muster", await CountAsync(db => db.Objects.Where(o => o.ExternalId == "u1").Select(o => o.GivenName + "|" + o.Surname).SingleAsync()));

        // A name removed in the directory is removed here too.
        clock.Advance(TimeSpan.FromHours(1));
        inventory = Inventory(("g1", ["u1"]));
        inventory.Observe(new ObservedObject("u1", ObjectKind.User, "Muster Max", "u1@example.test", true, true, GivenName: "", Surname: null));
        directory.Next = inventory;
        await SyncAsync(source);
        Assert.Null(await CountAsync(db => db.Objects.Where(o => o.ExternalId == "u1").Select(o => o.GivenName).SingleAsync()));
    }

    [DatabaseFact]
    public async Task Dynamic_rules_place_new_items_ask_before_items_leave_and_never_move_manual_ones()
    {
        var (alice, bob) = await SeedPeopleAsync();
        var source = await CountAsync(db => db.Sources.Select(s => s.Id).SingleAsync());
        await WithDbAsync(db => db.Sources.ExecuteUpdateAsync(u => u.SetProperty(s => s.ConnectionTestedAt, Start)));
        DirectoryInventory People(params string[] groups)
        {
            var inventory = Inventory(groups.Select(g => (g, new[] { "u1" })).ToArray());
            foreach (var user in new[] { "alice", "bob" })
                inventory.Observe(new ObservedObject(user, ObjectKind.User, user, $"{user}@example.test", true, true));
            return inventory;
        }
        directory.Next = People("app-1", "app-2", "other");
        await SyncAsync(source);
        var ids = await CountAsync(db => db.Objects.Where(o => o.Kind == ObjectKind.Group).ToDictionaryAsync(o => o.ExternalId, o => o.Id));
        async Task<T> Org<T>(Func<OrganizationService, Task<T>> act) { await using var scope = services.CreateAsyncScope(); return await act(scope.ServiceProvider.GetRequiredService<OrganizationService>()); }
        async Task<RuleOutcome> Rules(Func<FolderRuleService, Task<RuleOutcome>> act) { await using var scope = services.CreateAsyncScope(); return await act(scope.ServiceProvider.GetRequiredService<FolderRuleService>()); }
        async Task<string> PlacesAsync() => string.Join(' ', (await CountAsync(async db =>
            (await (from o in db.Objects
                    join g in db.GroupSettings on o.Id equals g.GroupId
                    join f in db.Folders on g.FolderId equals f.Id into fs
                    from f in fs.DefaultIfEmpty()
                    where o.Kind == ObjectKind.Group
                    orderby o.ExternalId
                    select new { o.ExternalId, Folder = f == null ? "-" : f.Name, g.FolderRuleId, g.RootPinned }).ToArrayAsync())
            .Select(x => $"{x.ExternalId}:{x.Folder}{(x.FolderRuleId is null ? x.Folder != "-" || x.RootPinned ? "!" : "" : "")}"))));
        Task<bool> AlertAsync(long rule) => CountAsync(db => db.Alerts.AnyAsync(a => a.Key == $"folder-rule:{rule}" && a.ClearedAt == null));

        var it = await Org(o => o.CreateFolderAsync("IT", null, alice, Actor, default));
        var apps = await Org(o => o.CreateFolderAsync("Apps", it, bob, Actor, default));
        var hr = await Org(o => o.CreateFolderAsync("HR", null, bob, Actor, default));
        Assert.True(await Org(o => o.MoveGroupAsync(ids["app-2"], hr, Actor, default)));

        // A new rule is previewed first and saves nothing; the item placed by hand is counted, not moved.
        var input = new RuleInput("Apps", apps, " app-* \n\nAPP-*", null, null, null, true);
        var preview = (await Rules(r => r.SaveAsync(null, input, null, Actor, default))).Preview!;
        Assert.Equal((1, 0, 1, false), (preview.Moves.Count, preview.Leaving, preview.FixedMatches, preview.Stale));
        Assert.Equal(0, await CountAsync(db => db.FolderRules.CountAsync()));
        Assert.Equal("app-2:HR!", await PlacesAsync());
        Assert.True((await Rules(r => r.SaveAsync(null, input, new RuleAnswer("old", null), Actor, default))).Preview!.Stale);
        Assert.Equal(new RuleOutcome(null, 1), await Rules(r => r.SaveAsync(null, input, new RuleAnswer(preview.Token, null), Actor, default)));
        Assert.Equal("app-1:Apps app-2:HR!", await PlacesAsync());
        var rule = await CountAsync(db => db.FolderRules.AsNoTracking().SingleAsync());
        Assert.Equal("app-*", rule.Patterns);

        // A synchronization places a new item at once.
        clock.Advance(TimeSpan.FromHours(1));
        directory.Next = People("app-1", "app-2", "app-3", "other");
        await SyncAsync(source);
        Assert.Equal("app-1:Apps app-2:HR! app-3:Apps", await PlacesAsync());
        ids = await CountAsync(db => db.Objects.Where(o => o.Kind == ObjectKind.Group).ToDictionaryAsync(o => o.ExternalId, o => o.Id));

        // Narrowing the rule asks about the item that would leave; without a choice nothing is saved.
        var narrow = input with { Patterns = "app-1" };
        preview = (await Rules(r => r.SaveAsync(rule.Id, narrow, null, Actor, default))).Preview!;
        Assert.Equal(1, preview.Leaving);
        Assert.NotNull((await Rules(r => r.SaveAsync(rule.Id, narrow, new RuleAnswer(preview.Token, null), Actor, default))).Preview);
        Assert.Equal(new RuleOutcome(null, 0, 1), await Rules(r => r.SaveAsync(rule.Id, narrow, new RuleAnswer(preview.Token, true), Actor, default)));
        Assert.Equal("app-1:Apps app-2:HR! app-3:Apps!", await PlacesAsync());

        // Given back to the rules, an item goes where they say: here to the root, and later to the widened rule.
        Assert.Equal(1, await Org(o => o.ReleaseGroupsAsync([ids["app-3"]], Actor, default)));
        Assert.Equal(0, await Org(o => o.ReleaseGroupsAsync([ids["app-3"]], Actor, default)));
        Assert.Equal("app-1:Apps app-2:HR! app-3:-", await PlacesAsync());
        preview = (await Rules(r => r.SaveAsync(rule.Id, input, null, Actor, default))).Preview!;
        await Rules(r => r.SaveAsync(rule.Id, input, new RuleAnswer(preview.Token, null), Actor, default));
        // Choosing by hand the folder a rule already chose fixes the item there; the root can be fixed too.
        Assert.True(await Org(o => o.MoveGroupAsync(ids["app-3"], apps, Actor, default)));
        Assert.False(await Org(o => o.MoveGroupAsync(ids["app-3"], apps, Actor, default)));
        Assert.Equal(1, await Org(o => o.MoveGroupsAsync([ids["app-2"]], null, Actor, default)));
        clock.Advance(TimeSpan.FromHours(1));
        await SyncAsync(source);
        Assert.Equal("app-1:Apps app-2:-! app-3:Apps!", await PlacesAsync());

        // Deleting the folder asks about the rule's items, keeps the rule without a folder and raises an alert.
        Assert.Equal("err.folder-delete-rules", (await Assert.ThrowsAsync<UserError>(() => Org(o => o.DeleteFolderAsync(apps, Actor, default)))).Text.Key);
        Assert.False(await AlertAsync(rule.Id));
        Assert.Equal(new FolderRemoval("Apps", it, 1, 0, 1), await Org(o => o.DeleteFolderAsync(apps, Actor, default, false)));
        Assert.Equal("app-1:- app-2:-! app-3:IT!", await PlacesAsync());
        rule = await CountAsync(db => db.FolderRules.AsNoTracking().SingleAsync());
        Assert.Equal((null, "IT / Apps", true), (rule.FolderId, rule.LostFolder, rule.Enabled));
        Assert.True(await AlertAsync(rule.Id));
        clock.Advance(TimeSpan.FromHours(1));
        await SyncAsync(source);
        Assert.Equal("app-1:- app-2:-! app-3:IT!", await PlacesAsync());

        // A new folder repairs it; then its deletion with "keep" fixes the item where it is.
        preview = (await Rules(r => r.SaveAsync(rule.Id, input with { FolderId = hr }, null, Actor, default))).Preview!;
        await Rules(r => r.SaveAsync(rule.Id, input with { FolderId = hr }, new RuleAnswer(preview.Token, null), Actor, default));
        Assert.False(await AlertAsync(rule.Id));
        Assert.Equal("app-1:HR app-2:-! app-3:IT!", await PlacesAsync());
        preview = (await Rules(r => r.DeleteAsync(rule.Id, null, Actor, default))).Preview!;
        Assert.Equal(new RuleOutcome(null, 0, 1), await Rules(r => r.DeleteAsync(rule.Id, new RuleAnswer(preview.Token, true), Actor, default)));
        Assert.Equal("app-1:HR! app-2:-! app-3:IT!", await PlacesAsync());
        Assert.Equal(0, await CountAsync(db => db.FolderRules.CountAsync()));
    }

    [DatabaseFact]
    public async Task The_order_of_dynamic_rules_decides_and_a_lost_rule_can_be_turned_off_or_deleted()
    {
        var (alice, _) = await SeedPeopleAsync();
        long group = 0;
        await WithDbAsync(async db =>
        {
            var item = new DirectoryObject { SourceId = await db.Sources.Select(s => s.Id).SingleAsync(), ExternalId = "g", Kind = ObjectKind.Group, Name = "APP-SAP" };
            db.Objects.Add(item);
            await db.SaveChangesAsync();
            group = item.Id;
        });
        await using var scope = services.CreateAsyncScope();
        var organization = scope.ServiceProvider.GetRequiredService<OrganizationService>();
        var service = scope.ServiceProvider.GetRequiredService<FolderRuleService>();
        async Task<RuleOutcome> Confirm(Func<RuleAnswer?, Task<RuleOutcome>> act, bool? keep = false) =>
            await act(null) is { Preview: { } preview } ? await act(new RuleAnswer(preview.Token, keep)) : new RuleOutcome(null);
        Task<long?> Where() => CountAsync(db => db.GroupSettings.Where(g => g.GroupId == group).Select(g => g.FolderId).SingleOrDefaultAsync());
        var one = await organization.CreateFolderAsync("One", null, alice, Actor, default);
        var two = await organization.CreateFolderAsync("Two", null, alice, Actor, default);
        await Confirm(a => service.SaveAsync(null, new RuleInput("one", one, "APP-*", null, null, null, true), a, Actor, default));
        await Confirm(a => service.SaveAsync(null, new RuleInput("two", two, "APP-SAP*", null, null, null, true), a, Actor, default));
        var ids = await CountAsync(db => db.FolderRules.OrderBy(r => r.Position).Select(r => r.Id).ToArrayAsync());
        Assert.Equal(one, await Where());
        Assert.Equal("err.rule-duplicate", (await Assert.ThrowsAsync<UserError>(() => service.SaveAsync(null, new RuleInput("ONE", one, "x", null, null, null, true), null, Actor, default))).Text.Key);
        Assert.Equal("err.rule-pattern", (await Assert.ThrowsAsync<UserError>(() => service.SaveAsync(null, new RuleInput("x", one, " \n ", null, null, null, true), null, Actor, default))).Text.Key);
        Assert.Equal(1, (await Confirm(a => service.ReorderAsync(ids[1], true, a, Actor, default))).Moved);
        Assert.Equal(two, await Where());
        // Turned off, the next rule takes over; a folder at the root needs no choice when deleted.
        Assert.Equal(1, (await Confirm(a => service.EnableAsync(ids[1], false, a, Actor, default))).Moved);
        Assert.Equal(one, await Where());
        await Confirm(a => service.EnableAsync(ids[1], true, a, Actor, default));
        Assert.Equal(1, (await organization.DeleteFolderAsync(two, Actor, default)).Released);
        Assert.Equal(one, await Where());
        Task<int> Alerts() => CountAsync(db => db.Alerts.CountAsync(a => a.Key.StartsWith("folder-rule:") && a.ClearedAt == null));
        Assert.Equal(1, await Alerts());
        Assert.Null((await service.EnableAsync(ids[1], false, null, Actor, default)).Preview);
        Assert.Equal(0, await Alerts());
        Assert.Equal("err.rule-folder", (await Assert.ThrowsAsync<UserError>(() => service.EnableAsync(ids[1], true, null, Actor, default))).Text.Key);
        Assert.Null((await service.DeleteAsync(ids[1], null, Actor, default)).Preview);
        Assert.Equal(one, await Where());
    }

    private static DirectoryInventory Inventory(params (string Group, string[] Members)[] groups)
    {
        var inventory = new DirectoryInventory();
        inventory.EnumeratedKinds.Add(ObjectKind.User);
        inventory.EnumeratedKinds.Add(ObjectKind.Group);
        foreach (var user in new[] { "u1", "u2" })
            inventory.Observe(new ObservedObject(user, ObjectKind.User, user.ToUpperInvariant(), $"{user}@example.test", true, true));
        foreach (var (group, members) in groups)
        {
            inventory.Observe(new ObservedObject(group, ObjectKind.Group, group.ToUpperInvariant(), HasMetadata: true));
            var membership = new GroupMembership();
            membership.Members.UnionWith(members);
            inventory.Groups[group] = membership;
        }
        return inventory;
    }

    [DatabaseFact]
    public async Task Groups_inherit_schedule_and_change_policy_from_the_nearest_folder_and_keep_a_description()
    {
        var (alice, _) = await SeedPeopleAsync();
        long groupId = 0;
        await WithDbAsync(async db =>
        {
            var source = await db.Sources.FirstAsync();
            var group = new DirectoryObject { SourceId = source.Id, ExternalId = "g", Kind = ObjectKind.Group, Name = "Group" };
            db.Objects.Add(group);
            await db.SaveChangesAsync();
            groupId = group.Id;
        });
        await using var scope = services.CreateAsyncScope();
        var organization = scope.ServiceProvider.GetRequiredService<OrganizationService>();
        var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
        var it = await organization.CreateFolderAsync("IT", null, alice, Actor, default);
        var apps = await organization.CreateFolderAsync("Apps", it, alice, Actor, default);
        Assert.True(await organization.MoveGroupAsync(groupId, apps, Actor, default));

        var monthly = new ScheduleRule(Recurrence.Monthly, new DateOnly(2026, 1, 1), new TimeOnly(8, 0), "UTC", 1, 1, 14, 7);
        Assert.True(await organization.SetFolderScheduleAsync(it, monthly, Actor, default));
        Assert.True(await organization.SetFolderChangePolicyAsync(it, ChangePolicy.Mail, Actor, default));
        Assert.False(await organization.SetFolderChangePolicyAsync(it, ChangePolicy.Mail, Actor, default));

        async Task<(string? Schedule, long? From, ChangePolicy Policy)> EffectiveAsync()
        {
            db.ChangeTracker.Clear();
            var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id);
            var setting = await db.GroupSettings.AsNoTracking().SingleAsync(g => g.GroupId == groupId);
            var (schedule, from) = FolderInheritance.Schedule(folders, setting.FolderId);
            return (schedule, from, FolderInheritance.ChangePolicy(folders, setting.ChangePolicy, setting.FolderId, ChangePolicy.Record));
        }
        // Apps sets nothing, so the group follows IT.
        var inherited = await EffectiveAsync();
        Assert.Equal((monthly, it, ChangePolicy.Mail), (ScheduleRule.Read(inherited.Schedule!), inherited.From, inherited.Policy));
        Assert.False(await organization.SetFolderScheduleAsync(it, monthly, Actor, default));
        // The nearer folder wins, and the group's own policy wins over every folder.
        Assert.True(await organization.SetFolderChangePolicyAsync(apps, ChangePolicy.Record, Actor, default));
        Assert.Equal(ChangePolicy.Record, (await EffectiveAsync()).Policy);
        Assert.True(await organization.SetGroupChangePolicyAsync(groupId, ChangePolicy.Review, Actor, default));
        Assert.Equal(ChangePolicy.Review, (await EffectiveAsync()).Policy);
        Assert.True(await organization.SetFolderScheduleAsync(it, null, Actor, default));
        Assert.Equal((null, null), ((await EffectiveAsync()).Schedule, (await EffectiveAsync()).From));
        await Assert.ThrowsAsync<UserError>(() => organization.SetGroupChangePolicyAsync(groupId, (ChangePolicy)42, Actor, default));

        // The description is trimmed, bounded and removed when empty.
        Assert.True(await organization.SetGroupDescriptionAsync(groupId, "  Shared drive S:\r\nFinance  ", Actor, default));
        Assert.Equal("Shared drive S:\nFinance", await db.GroupSettings.AsNoTracking().Where(g => g.GroupId == groupId).Select(g => g.Description).SingleAsync());
        var tooLong = await Assert.ThrowsAsync<UserError>(() => organization.SetGroupDescriptionAsync(groupId, new string('x', GroupDescription.MaxLength + 1), Actor, default));
        Assert.Equal("err.description-length", tooLong.Text.Key);
        Assert.True(await organization.SetGroupDescriptionAsync(groupId, "   ", Actor, default));
        Assert.Null(await db.GroupSettings.AsNoTracking().Where(g => g.GroupId == groupId).Select(g => g.Description).SingleAsync());
        Assert.Equal(2, await db.Audit.CountAsync(a => a.Action.StartsWith("group.description.")));
    }

    [DatabaseFact]
    public async Task The_Entra_copy_of_a_group_counts_nowhere_as_unowned_or_unreviewed()
    {
        var (alice, _) = await SeedPeopleAsync();
        await WithDbAsync(async db =>
        {
            var corp = await db.Sources.FirstAsync();
            var entra = new DirectorySource { Kind = DirectoryKind.Entra, Name = "tenant", Enabled = true, LastSuccessAt = Start };
            db.Sources.Add(entra);
            await db.SaveChangesAsync();
            DirectoryObject Item(DirectorySource source, string name, string? sid = null) =>
                new() { SourceId = source.Id, ExternalId = name, Kind = ObjectKind.Group, Name = name, Sid = sid };
            var finance = Item(corp, "Finance", "S-1-5-21-7-1001");
            var folder = new Folder { Name = "Nobody" };
            db.Settings.Add(new Settings { FallbackEmail = "fallback@example.test", BaseUrl = "https://acre.example.test" });
            var placed = Item(entra, "Placed copy", "S-1-5-21-7-1001");
            db.AddRange(finance, folder, placed, Item(entra, "Finance copy", "S-1-5-21-7-1001"), Item(entra, "Cloud"));
            await db.SaveChangesAsync();
            // The AD group has an owner and was reviewed yesterday, so only the cloud group is left to do.
            db.GroupSettings.AddRange(new GroupSetting { GroupId = finance.Id, OwnerId = alice, LastReviewedAt = Start.AddDays(-1) },
                new GroupSetting { GroupId = placed.Id, FolderId = folder.Id });
            await db.SaveChangesAsync();
        });
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
        var organization = scope.ServiceProvider.GetRequiredService<OrganizationService>();
        var all = await Pages.Admin.Organization.LoadAsync(db, [], default);
        async Task<string> ListAsync(Action<Pages.Admin.GroupsModel> filter)
        {
            var model = new Pages.Admin.GroupsModel(db, organization, scope.ServiceProvider.GetRequiredService<AuditLog>(), clock);
            filter(model);
            return string.Join(',', await model.Matching(all).Select(r => r.Row.Group.Name).ToArrayAsync());
        }

        Assert.Equal("Cloud,Finance,Finance copy,Placed copy", await ListAsync(_ => { }));
        Assert.Equal("Cloud", await ListAsync(m => m.Unowned = true));
        Assert.Equal("Cloud", await ListAsync(m => m.Review = "never"));
        Assert.Equal("Cloud", await ListAsync(m => m.Review = "older"));
        Assert.Equal(1, (await Pages.Admin.OwnerIndex.LoadAsync(db, default)).Unowned);
        var folders = new Pages.Admin.FoldersModel(db, organization, new Acre.Reviews.ScheduleForecast(db, clock));
        await folders.OnGetAsync(null, default);
        Assert.Equal(1, folders.Insights.Unowned);
        // The folder still counts the copy placed in it, which has a row in the list, but not as a gap.
        await folders.OnGetAsync(await db.Folders.Select(f => f.Id).SingleAsync(), default);
        Assert.Equal((1, 0), (folders.Insights.SubtreeGroups, folders.Insights.Unowned));
    }

    [DatabaseFact]
    public async Task The_item_list_filters_by_type_source_folder_owner_and_review_and_sorts()
    {
        var (alice, bob) = await SeedPeopleAsync();
        var ids = new Dictionary<string, long>();
        await WithDbAsync(async db =>
        {
            var corp = await db.Sources.FirstAsync();
            var docs = new DirectorySource { Kind = DirectoryKind.DVelop, Name = "docs", Host = "https://dms.test", Enabled = true };
            db.Sources.Add(docs);
            await db.SaveChangesAsync();
            DirectoryObject Item(DirectorySource source, string name, string? facet = null, bool missing = false) =>
                new() { SourceId = source.Id, ExternalId = name.ToLowerInvariant(), Kind = ObjectKind.Group, Name = name, Facet = facet, Missing = missing };
            var items = new[]
            {
                Item(corp, "Alpha"), Item(corp, "Beta", Facets.Role), Item(corp, "Gamma"), Item(corp, "Delta"),
                Item(corp, "Removed", missing: true), Item(docs, "Perm", Facets.Permission)
            };
            db.Objects.AddRange(items);
            await db.SaveChangesAsync();
            foreach (var item in items)
                ids[item.Name] = item.Id;
            db.Edges.AddRange(new MembershipEdge { GroupId = ids["Delta"], MemberId = alice }, new MembershipEdge { GroupId = ids["Delta"], MemberId = bob });
            // The last decision is kept on the item, also after old reviews are deleted.
            db.GroupSettings.AddRange(new GroupSetting { GroupId = ids["Alpha"], LastReviewedAt = Start.AddDays(-400) },
                new GroupSetting { GroupId = ids["Beta"], LastReviewedAt = Start.AddDays(-10) });
            db.Reviews.Add(new Review { GroupId = ids["Beta"], OpenedAt = Start.AddDays(-5), State = ReviewState.Open, Overdue = true });
            await db.SaveChangesAsync();
        });
        await using var scope = services.CreateAsyncScope();
        var organization = scope.ServiceProvider.GetRequiredService<OrganizationService>();
        var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
        var it = await organization.CreateFolderAsync("IT", null, alice, Actor, default);
        var apps = await organization.CreateFolderAsync("Apps", it, bob, Actor, default);
        Assert.True(await organization.SetGroupOwnerAsync(ids["Alpha"], bob, Actor, default));
        Assert.True(await organization.MoveGroupAsync(ids["Beta"], it, Actor, default));
        Assert.True(await organization.MoveGroupAsync(ids["Gamma"], apps, Actor, default));

        async Task<string> ListAsync(Action<Pages.Admin.GroupsModel> filter)
        {
            var model = new Pages.Admin.GroupsModel(db, organization, scope.ServiceProvider.GetRequiredService<AuditLog>(), clock);
            filter(model);
            var all = await Pages.Admin.Organization.LoadAsync(db, [], default);
            return string.Join(',', await model.Matching(all).Select(r => r.Row.Group.Name).ToArrayAsync());
        }

        Assert.Equal("Alpha,Beta,Delta,Gamma,Perm", await ListAsync(_ => { }));
        Assert.Equal("Alpha,Beta,Delta,Gamma,Perm,Removed", await ListAsync(m => m.IncludeRemoved = true));
        // Type: "group" also covers items without a facet; a source kind narrows to its sources.
        Assert.Equal("Alpha,Delta,Gamma", await ListAsync(m => m.Type = "group"));
        Assert.Equal("Beta", await ListAsync(m => m.Type = Facets.Role));
        Assert.Equal("Perm", await ListAsync(m => m.Kind = DirectoryKind.DVelop));
        // A folder alone, with its subfolders, and the root.
        Assert.Equal("Beta", await ListAsync(m => m.FolderId = it));
        Assert.Equal("Beta,Gamma", await ListAsync(m => { m.FolderId = it; m.Sub = true; }));
        Assert.Equal("Alpha,Delta,Perm", await ListAsync(m => m.FolderId = 0));
        // Assignment and the effective owner, direct or inherited from the closest folder owner.
        Assert.Equal("Alpha", await ListAsync(m => m.Assignment = "direct"));
        Assert.Equal("Beta,Gamma", await ListAsync(m => m.Assignment = "inherited"));
        Assert.Equal("Delta,Perm", await ListAsync(m => m.Assignment = "none"));
        Assert.Equal("Delta,Perm", await ListAsync(m => m.Unowned = true));
        Assert.Equal("Beta", await ListAsync(m => m.OwnerId = alice));
        Assert.Equal("Alpha,Gamma", await ListAsync(m => m.OwnerId = bob));
        // Review state: open and overdue reviews, never decided, and no decision in the last days.
        Assert.Equal("Beta", await ListAsync(m => m.Review = "open"));
        Assert.Equal("Beta", await ListAsync(m => m.Review = "overdue"));
        Assert.Equal("Delta,Gamma,Perm", await ListAsync(m => m.Review = "never"));
        Assert.Equal("Alpha,Delta,Gamma,Perm", await ListAsync(m => m.Review = "older"));
        Assert.Equal("Delta,Gamma,Perm", await ListAsync(m => { m.Review = "older"; m.Days = 500; }));
        // Ignored items, also below the ignored folder, are listed and marked, but are no gaps to fill.
        Assert.True(await organization.MoveGroupAsync(ids["Delta"], apps, Actor, default));
        Assert.True(await organization.SetFolderIgnoredAsync(it, "Built in", Actor, default));
        Assert.Equal("Alpha,Beta,Delta,Gamma,Perm", await ListAsync(_ => { }));
        Assert.Equal("Beta,Delta,Gamma", await ListAsync(m => m.Review = "ignored"));
        Assert.Equal("Perm", await ListAsync(m => m.Review = "never"));
        Assert.Equal("Alpha,Perm", await ListAsync(m => m.Review = "older"));
        Assert.Equal("Perm", await ListAsync(m => m.Assignment = "none"));
        Assert.True(await organization.SetFolderIgnoredAsync(it, null, Actor, default));
        Assert.Equal("", await ListAsync(m => m.Review = "ignored"));
        Assert.True(await organization.MoveGroupAsync(ids["Delta"], null, Actor, default));
        // Sorting; never reviewed counts as the oldest review.
        Assert.StartsWith("Delta,", await ListAsync(m => m.Sort = "-members"));
        Assert.Equal("Perm,Gamma,Delta,Beta,Alpha", await ListAsync(m => m.Sort = "-name"));
        Assert.Equal("Delta,Gamma,Perm,Alpha,Beta", await ListAsync(m => m.Sort = "reviewed"));
        Assert.Equal("Beta,Alpha,Delta,Gamma,Perm", await ListAsync(m => m.Sort = "-reviewed"));
        Assert.Equal("Alpha,Beta,Delta,Gamma,Perm", await ListAsync(m => m.Sort = "bogus"));

        // A saved view keeps only what differs from the defaults.
        var saved = new Pages.Admin.GroupsModel(db, organization, scope.ServiceProvider.GetRequiredService<AuditLog>(), clock)
        {
            Type = Facets.Role, FolderId = it, Sub = true, Review = "older", Sort = "-reviewed", P = 3
        };
        Assert.Equal("type=role&folderId=" + it + "&sub=true&review=older&days=365&sort=-reviewed",
            Pages.Admin.GroupsModel.QueryString(saved.Route(withPage: false)));
    }

    private async Task<long> SeedSourceAsync(string name = "corp")
    {
        long id = 0;
        await WithDbAsync(async db =>
        {
            var source = new DirectorySource { Kind = DirectoryKind.AdDs, Name = name, Host = "dc.test", Enabled = true, ConnectionTestedAt = Start };
            db.Sources.Add(source);
            await db.SaveChangesAsync();
            id = source.Id;
        });
        return id;
    }

    [DatabaseFact]
    public async Task A_folder_is_ignored_for_a_reason_and_its_items_raise_no_owner_alert()
    {
        var (alice, _) = await SeedPeopleAsync();
        long item = 0;
        await WithDbAsync(async db =>
        {
            db.Settings.Add(new Settings { FallbackEmail = "f@example.test", BaseUrl = "https://acre.test" });
            var group = new DirectoryObject { SourceId = (await db.Sources.FirstAsync()).Id, ExternalId = "g", Kind = ObjectKind.Group, Name = "Built-in" };
            db.Objects.Add(group);
            // As created before folders needed an owner.
            db.Folders.Add(new Folder { Name = "Old" });
            await db.SaveChangesAsync();
            item = group.Id;
        });
        await using var scope = services.CreateAsyncScope();
        var organization = scope.ServiceProvider.GetRequiredService<OrganizationService>();
        var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
        var folder = await db.Folders.Select(f => f.Id).SingleAsync();
        var below = await organization.CreateFolderAsync("Below", folder, alice, Actor, default);
        Task<bool> UnownedAsync() => CountAsync(d => d.Alerts.AnyAsync(a => a.Key == "owner:unowned" && a.ClearedAt == null));

        Assert.True(await organization.MoveGroupAsync(item, folder, Actor, default));
        Assert.True(await UnownedAsync());
        Assert.True(await organization.SetFolderIgnoredAsync(folder, "  Built in  ", Actor, default));
        Assert.False(await organization.SetFolderIgnoredAsync(folder, "Built in", Actor, default));
        Assert.False(await UnownedAsync());
        Assert.Equal("Built in", await CountAsync(d => d.Audit.Where(a => a.Action == "folder.ignore").Select(a => a.Outcome).SingleAsync()));
        var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id);
        Assert.Equal(folder, FolderInheritance.Ignoring(folders, below)?.Id);
        Assert.Null(FolderInheritance.Ignoring(folders, null));
        var error = await Assert.ThrowsAsync<UserError>(() => organization.SetFolderIgnoredAsync(folder, new string('x', Folder.IgnoreReasonLength + 1), Actor, default));
        Assert.Equal("err.ignore-reason-length", error.Text.Key);

        Assert.True(await organization.SetFolderIgnoredAsync(folder, null, Actor, default));
        Assert.True(await UnownedAsync());
        Assert.Equal(1, await CountAsync(d => d.Audit.CountAsync(a => a.Action == "folder.unignore")));
    }

    [DatabaseFact]
    public async Task A_forecast_counts_the_reviews_a_schedule_would_start_at_once()
    {
        await SeedPeopleAsync();
        static ScheduleRule Every(int days, DateOnly start) => new(Recurrence.EveryNDays, start, new TimeOnly(9, 0), "UTC", 1, days, 7, 5);
        var past = Every(30, new DateOnly(2026, 11, 20));
        var ids = new Dictionary<string, long>();
        long folder = 0;
        await WithDbAsync(async db =>
        {
            var source = await db.Sources.FirstAsync();
            // The next date is 10.12.2026; nobody is due before.
            db.Settings.Add(new Settings { FallbackEmail = "f@example.test", BaseUrl = "https://acre.test", ScheduleJson = ScheduleRule.Write(Every(30, new DateOnly(2026, 12, 10))) });
            var it = new Folder { Name = "IT" };
            db.Folders.Add(it);
            foreach (var name in new[] { "Free", "Placed", "Own", "Paused", "Done", "Removed" })
                db.Objects.Add(new DirectoryObject { SourceId = source.Id, ExternalId = name, Kind = ObjectKind.Group, Name = name, Missing = name == "Removed" });
            await db.SaveChangesAsync();
            folder = it.Id;
            foreach (var item in await db.Objects.Where(o => o.Kind == ObjectKind.Group).ToArrayAsync())
                ids[item.Name] = item.Id;
            db.GroupSettings.AddRange(new GroupSetting { GroupId = ids["Placed"], FolderId = folder },
                new GroupSetting { GroupId = ids["Own"], ScheduleJson = ScheduleRule.Write(Every(90, new DateOnly(2027, 1, 1))) },
                new GroupSetting { GroupId = ids["Paused"], PauseReason = "Later" },
                new GroupSetting { GroupId = ids["Done"], LastScheduledAt = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero) });
            await db.SaveChangesAsync();
        });
        await WithDbAsync(async db =>
        {
            var forecasts = new Acre.Reviews.ScheduleForecast(db, clock);
            async Task<string> After(long? group, long? within, ScheduleRule? rule, bool paused = false)
            {
                var result = await forecasts.AfterAsync(new Acre.Reviews.ScheduleChange(group, within, rule, paused), default);
                return $"{result.Starts} {(result.Next.Count == 0 ? "none" : result.Next[0].ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))}";
            }
            // Free and Placed; not the item with its own schedule, the paused one, the removed one, or the one that had this date.
            Assert.Equal("2 2026-12-20", await After(null, null, past));
            Assert.Equal("0 2026-12-10", await After(null, null, Every(30, new DateOnly(2026, 12, 10))));
            Assert.Equal("1 2026-12-20", await After(null, folder, past));
            Assert.Equal("0 2026-12-10", await After(null, folder, null));
            Assert.Equal("0 2026-12-10", await After(ids["Placed"], null, null));
            Assert.Equal("1 2026-12-20", await After(ids["Own"], null, past));
            Assert.Equal("0 2026-12-10", await After(ids["Own"], null, null));
            Assert.Equal("0 none", await After(ids["Paused"], null, past, paused: true));
            Assert.Equal("1 2026-12-20", await After(ids["Paused"], null, past));
            Assert.Equal("0 2026-12-20", await After(ids["Done"], null, past));
            Assert.False((await forecasts.AfterAsync(new Acre.Reviews.ScheduleChange(ids["Removed"], null, past), default)).Scheduled);
            // An ignored folder starts nothing and has no next review; an item that just left one starts nothing at once.
            await db.Folders.ExecuteUpdateAsync(u => u.SetProperty(f => f.IgnoreReason, "Built in"));
            Assert.Equal("1 2026-12-20", await After(null, null, past));
            Assert.Equal("0 none", await After(null, folder, past));
            Assert.True((await forecasts.AfterAsync(new Acre.Reviews.ScheduleChange(ids["Placed"], null, past), default)).Ignored);
            await db.Folders.ExecuteUpdateAsync(u => u.SetProperty(f => f.IgnoreReason, (string?)null));
            await db.GroupSettings.Where(g => g.GroupId == ids["Placed"]).ExecuteUpdateAsync(u => u.SetProperty(g => g.IgnoredAt, Start));
            Assert.Equal("0 2026-12-20", await After(null, folder, past));
            // Nothing was changed by asking.
            Assert.Null((await db.Folders.AsNoTracking().SingleAsync()).ScheduleJson);
        });
    }

    private async Task<(long Alice, long Bob)> SeedPeopleAsync()
    {
        (long, long) ids = default;
        await WithDbAsync(async db =>
        {
            var source = new DirectorySource { Kind = DirectoryKind.AdDs, Name = "corp", Host = "dc.test", Enabled = true, LastSuccessAt = Start };
            db.Sources.Add(source);
            await db.SaveChangesAsync();
            DirectoryObject User(string id) => new()
            {
                SourceId = source.Id, ExternalId = id, Kind = ObjectKind.User, Name = id, Address = $"{id}@example.test", Enabled = true
            };
            var alice = User("alice");
            var bob = User("bob");
            db.Objects.AddRange(alice, bob);
            await db.SaveChangesAsync();
            ids = (alice.Id, bob.Id);
        });
        return ids;
    }

    private async Task SyncAsync(long sourceId)
    {
        await WithDbAsync(db => db.Sources.Where(s => s.Id == sourceId).ExecuteUpdateAsync(u => u.SetProperty(s => s.SyncRequestedAt, clock.GetUtcNow())));
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DirectoryService>().RunDueAsync(default);
    }

    private async Task<(string Group, string? Member, ChangeKind Kind, DateTimeOffset At)[]> ChangesAsync()
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
        var names = await db.Objects.AsNoTracking().ToDictionaryAsync(o => o.Id, o => o.ExternalId);
        var changes = await db.Changes.AsNoTracking().ToArrayAsync();
        return changes.Select(c => (names[c.GroupId], c.MemberId is { } m ? names[m] : null, c.Kind, c.At)).ToArray();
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

    /// <summary>A directory that returns the next prepared inventory.</summary>
    private sealed class InventoryDirectory : IDirectoryConnector
    {
        public DirectoryInventory Next { get; set; } = new();
        public DirectoryKind Kind => DirectoryKind.AdDs;
        public Task TestAsync(DirectorySource source, CancellationToken ct) => Task.CompletedTask;
        public DirectoryFailure? Failure { get; set; }
        public bool Hang { get; set; }
        public Exception? Crash { get; set; }
        private static async Task<DirectoryInventory> HangAsync(CancellationToken ct) { await Task.Delay(-1, ct); return new(); }
        public Task<DirectoryInventory> ReadAsync(DirectorySource source, CancellationToken ct) =>
            Hang ? HangAsync(ct) : Crash is { } crash ? Task.FromException<DirectoryInventory>(crash) :
            Failure is { } failure ? Task.FromException<DirectoryInventory>(failure) : Task.FromResult(Next);
        public Task<OwnerLookup> LookupOwnerAsync(DirectorySource source, string externalId, CancellationToken ct) =>
            Task.FromResult(new OwnerLookup(OwnerStatus.Enabled, $"{externalId}@example.test"));
    }
}
