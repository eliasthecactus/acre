using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Acre.Organization;
using Microsoft.EntityFrameworkCore;

namespace Acre.Directory;

public sealed record SourceInput(
    DirectoryKind Kind, string? Name, bool Enabled, int SyncMinutes, string? Host, int Port, bool StartTls, bool UseGlobalCatalog,
    string? SearchBase, string? BindName, string? TenantId, string? ClientId, string? CertificatePath, string? Secret, bool ClearSecret,
    string? BaseUrl = null, bool ReadSignIns = false);

/// <summary>
/// Directory sources: their configuration, connection tests, and staged synchronization into normalized
/// groups, accounts and membership edges. Provider APIs stay in the connectors. Read-only toward directories.
/// </summary>
public sealed class DirectoryService
{
    /// <summary>The longest a sync may run; an unfinished run older than this was interrupted.</summary>
    internal static readonly TimeSpan RunLimit = TimeSpan.FromHours(2);
    private static readonly TimeSpan ClaimLease = RunLimit + TimeSpan.FromMinutes(10);
    private readonly AcreDb db;
    private readonly AlertService alerts;
    private readonly AuditLog audit;
    private readonly SecretBox secrets;
    private readonly WorkerSignal signal;
    private readonly TimeProvider clock;
    private readonly Dictionary<DirectoryKind, IDirectoryConnector> connectors;

    internal DirectoryService(AcreDb db, AlertService alerts, AuditLog audit, SecretBox secrets, WorkerSignal signal, TimeProvider clock,
        IEnumerable<IDirectoryConnector> connectors)
    {
        this.db = db;
        this.alerts = alerts;
        this.audit = audit;
        this.secrets = secrets;
        this.signal = signal;
        this.clock = clock;
        this.connectors = connectors.ToDictionary(c => c.Kind);
    }

    /// <summary>Creates or updates a source and returns its ID. A connection change requires a new test and sync.</summary>
    public async Task<long> SaveSourceAsync(long? id, SourceInput input, string actor, CancellationToken ct)
    {
        var name = Optional(input.Name);
        var host = Optional(input.Host);
        var searchBase = Optional(input.SearchBase);
        var bindName = Optional(input.BindName);
        var tenantId = Optional(input.TenantId);
        var clientId = Optional(input.ClientId);
        var certificate = Optional(input.CertificatePath);
        var application = input.Kind is DirectoryKind.Abacus or DirectoryKind.Delinea or DirectoryKind.DVelop;
        var baseUrl = application ? AppApi.Normalize(input.BaseUrl) : null;
        if (name is null)
            throw new UserError("err.source-name");
        if (!Enum.IsDefined(input.Kind))
            throw new UserError("err.source-kind");
        if (input.ClearSecret && !string.IsNullOrEmpty(input.Secret))
            throw new UserError("err.source-secret-both");
        if (input.SyncMinutes is < 1 or > 43200 || input.Port is < 1 or > 65535)
            throw new UserError("err.source-range");
        if (input.Kind == DirectoryKind.AdDs && host is not null && Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new UserError("err.source-host");
        if (input.Kind == DirectoryKind.Entra && tenantId is not null)
            tenantId = Guid.TryParse(tenantId, out var tenant) && tenant != Guid.Empty ? tenant.ToString("D") : throw new UserError("err.source-tenant");
        if (input.Kind == DirectoryKind.Entra && clientId is not null)
            clientId = Guid.TryParse(clientId, out var client) && client != Guid.Empty ? client.ToString("D") : throw new UserError("err.source-client");
        if (input.Kind == DirectoryKind.Entra && certificate is not null && !Path.IsPathFullyQualified(certificate))
            throw new UserError("err.source-certificate");

        bool reconcile;
        await using (var tx = await db.WriteAsync(ct))
        {
            var source = id is { } key ? await db.Sources.FindAsync([key], ct) ?? throw new UserError("err.source-missing") : null;
            if (source is not null && source.Kind != input.Kind)
                throw new UserError("err.source-kind-change");
            var created = source is null;
            source ??= new DirectorySource { Kind = input.Kind };
            var ad = source.Kind == DirectoryKind.AdDs;
            var entra = source.Kind == DirectoryKind.Entra;
            // Pointing a synced source at another directory or application would turn its objects into someone else's.
            var scopeChanged = source.Kind switch
            {
                DirectoryKind.AdDs => !string.Equals(source.SearchBase, searchBase, StringComparison.OrdinalIgnoreCase),
                DirectoryKind.Entra => source.TenantId != tenantId,
                _ => !SameHost(source.BaseUrl, baseUrl)
            };
            if (!created && scopeChanged &&
                await db.SyncRuns.AnyAsync(r => r.SourceId == source.Id && r.InventoryComplete, ct))
                throw new UserError("err.source-scope");
            if (entra && (source.CertificatePath is not null) != (certificate is not null) && source.Secret is not null &&
                string.IsNullOrEmpty(input.Secret) && !input.ClearSecret)
                throw new UserError("err.source-auth-switch");
            if (await db.Sources.AnyAsync(s => s.Name == name && s.Id != source.Id, ct))
                throw new UserError("err.source-duplicate");

            var protectedSecret = input.ClearSecret ? null : string.IsNullOrEmpty(input.Secret) ? source.Secret : secrets.Protect(input.Secret);
            var connectionChanged = source.Secret != protectedSecret || source.Kind switch
            {
                DirectoryKind.AdDs => source.Host != host || source.Port != input.Port || source.StartTls != input.StartTls ||
                    source.SearchBase != searchBase || source.BindName != bindName || source.UseGlobalCatalog != input.UseGlobalCatalog,
                DirectoryKind.Entra => source.TenantId != tenantId || source.ClientId != clientId || source.CertificatePath != certificate,
                DirectoryKind.Abacus => source.BaseUrl != baseUrl || source.ClientId != clientId,
                DirectoryKind.Delinea => source.BaseUrl != baseUrl || source.BindName != bindName,
                _ => source.BaseUrl != baseUrl
            };
            var toggled = !created && source.Enabled != input.Enabled;
            // Not a changed connection: the inventory stays valid, only the sign-in dates come or go with the next sync.
            var signInsChanged = entra && source.ReadSignIns != input.ReadSignIns;
            var changed = created || connectionChanged || toggled || signInsChanged || source.Name != name || source.SyncMinutes != input.SyncMinutes;
            source.Name = name;
            source.Enabled = input.Enabled;
            source.SyncMinutes = input.SyncMinutes;
            source.Secret = protectedSecret;
            if (ad)
            {
                source.Host = host;
                source.Port = input.Port;
                source.StartTls = input.StartTls;
                source.UseGlobalCatalog = input.UseGlobalCatalog;
                source.SearchBase = searchBase;
                source.BindName = bindName;
            }
            else if (entra)
            {
                source.TenantId = tenantId;
                source.ClientId = clientId;
                source.CertificatePath = certificate;
                source.ReadSignIns = input.ReadSignIns;
            }
            else
            {
                source.BaseUrl = baseUrl;
                if (source.Kind == DirectoryKind.Abacus)
                    source.ClientId = clientId;
                else if (source.Kind == DirectoryKind.Delinea)
                    source.BindName = bindName;
            }

            if (changed)
                source.Revision++;
            if (connectionChanged)
            {
                source.ConnectionTestedAt = null;
                source.LastSuccessAt = null;
                source.LastError = null;
                source.SyncRequestedAt = null;
                if (!created)
                {
                    var reason = new Msg("dir.connection-changed").Encode();
                    await db.Objects.Where(o => o.SourceId == source.Id && o.Kind == ObjectKind.Group && !o.Missing)
                        .ExecuteUpdateAsync(update => update.SetProperty(o => o.CoverageComplete, false)
                            .SetProperty(o => o.CoverageError, reason), ct);
                    await alerts.SetAsync(TestAlert(source.Id), null, null, ct);
                }
            }
            if (!source.Enabled)
            {
                source.SyncRequestedAt = null;
                if (toggled)
                    await alerts.SetAsync(TestAlert(source.Id), null, null, ct);
            }
            else if ((toggled || signInsChanged) && source.ConnectionTestedAt is not null)
                source.SyncRequestedAt = clock.GetUtcNow();

            if (created)
            {
                db.Sources.Add(source);
                await db.SaveChangesAsync(ct);
            }
            if (changed)
                audit.Record(actor, created ? "directory.source.create" : "directory.source.update", $"source:{source.Id}");
            if (toggled)
                audit.Record(actor, source.Enabled ? "directory.source.enable" : "directory.source.disable", $"source:{source.Id}");
            id = source.Id;
            reconcile = !created && (toggled || connectionChanged);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        // Disabling a source revokes its links, pauses its groups and flags its users' assignments: the worker
        // re-routes affected reviews right away.
        if (reconcile)
            signal.RequestReconcile();
        signal.RequestSync();
        return id.Value;
    }

    private static bool SameHost(string? before, string? after) =>
        before is null || after is null || (Uri.TryCreate(before, UriKind.Absolute, out var a) && Uri.TryCreate(after, UriKind.Absolute, out var b) &&
            string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase));

    /// <summary>Tests the saved connection and, when it works on an enabled source, queues the initial sync. Returns the failure, if any.</summary>
    public async Task<Msg?> TestSourceAsync(long id, string actor, CancellationToken ct)
    {
        var candidate = await db.Sources.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct) ?? throw new UserError("err.source-missing");
        Msg? problem = null;
        using (var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2), clock))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token))
        {
            try { await Connector(candidate).TestAsync(candidate, linked.Token); }
            catch (DirectoryFailure error) { problem = Decode(error); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { problem = new Msg("dir.test-timeout"); }
        }

        await using var tx = await db.WriteAsync(ct);
        var source = await db.Sources.FindAsync([id], ct) ?? throw new UserError("err.source-missing");
        if (source.Revision != candidate.Revision)
            throw new UserError("err.source-changed-during-test");
        if (problem is null)
        {
            source.ConnectionTestedAt = clock.GetUtcNow();
            if (source.Enabled)
                source.SyncRequestedAt = source.ConnectionTestedAt;
        }
        audit.Record(actor, "directory.connection.test", $"source:{id}", problem is null ? "ok" : "failed");
        await alerts.SetAsync(TestAlert(id), problem is null ? null : new Msg("alert.source-test", source.Name, problem), $"/Admin/Source/{id}", ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (problem is null)
            signal.RequestSync();
        return problem;
    }

    public async Task RequestSyncAsync(long id, string actor, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var source = await db.Sources.FindAsync([id], ct) ?? throw new UserError("err.source-missing");
        if (!source.Enabled || source.ConnectionTestedAt is null)
            throw new UserError("err.source-untested");
        source.SyncRequestedAt = clock.GetUtcNow();
        audit.Record(actor, "directory.sync.request", $"source:{id}");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        signal.RequestSync();
    }

    /// <summary>Synchronizes every enabled source whose connection test passed and whose interval elapsed or sync was requested.</summary>
    public async Task RunDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var sourceIds = await db.Sources.AsNoTracking()
            .Where(s => s.Enabled && s.ConnectionTestedAt != null && (s.SyncRequestedAt != null || s.LastAttemptAt == null ||
                s.LastAttemptAt.Value.AddMinutes(s.SyncMinutes) <= now))
            .OrderBy(s => s.LastAttemptAt).ThenBy(s => s.Id).Select(s => s.Id).ToListAsync(ct);
        foreach (var id in sourceIds)
        {
            ct.ThrowIfCancellationRequested();
            var claim = await ClaimAsync(id, ct);
            if (claim is null) continue;

            try
            {
                await SynchronizeAsync(claim, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Close the run before the worker reports the error, so it does not block the source until its lease ends.
                db.ChangeTracker.Clear();
                await FinishAsync(claim, null, new Msg("dir.sync-error"), ct);
                throw;
            }
        }
    }

    private async Task SynchronizeAsync(Claim claim, CancellationToken ct)
    {
        DirectoryInventory? inventory = null;
        Msg? failure = null;
        using var limit = new CancellationTokenSource(RunLimit, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            inventory = await Connector(claim.Source).ReadAsync(claim.Source, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
        }
        catch (DirectoryFailure error)
        {
            failure = Decode(error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            inventory = null;
            failure = new Msg("dir.sync-timeout");
        }

        await FinishAsync(claim, inventory, failure, ct);
    }

    /// <summary>
    /// Closes synchronizations that a stopped process left unfinished and queues them again, so a restart does not block
    /// their sources. A source that was interrupted twice in a row waits for its normal interval: it may be what stops the
    /// process. Call once at startup, before <see cref="RunDueAsync"/>.
    /// </summary>
    public async Task RecoverInterruptedAsync(CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var now = clock.GetUtcNow();
        var interrupted = new Msg("dir.interrupted").Encode();
        foreach (var run in await db.SyncRuns.Where(r => r.CompletedAt == null).ToListAsync(ct))
        {
            run.CompletedAt = now;
            run.Error = interrupted;
            var before = await db.SyncRuns.AsNoTracking().Where(r => r.SourceId == run.SourceId && r.Id < run.Id)
                .OrderByDescending(r => r.Id).Select(r => r.Error).FirstOrDefaultAsync(ct);
            if (before != interrupted && await db.Sources.FindAsync([run.SourceId], ct) is { Enabled: true, ConnectionTestedAt: not null } source)
                source.SyncRequestedAt ??= now;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    private static Msg Decode(DirectoryFailure error) => Msg.TryDecode(error.Message, out var message) ? message! : new Msg("ad.operation-failed");
    private static string TestAlert(long id) => $"directory:test:{id}";
    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private IDirectoryConnector Connector(DirectorySource source) =>
        connectors.TryGetValue(source.Kind, out var connector) ? connector : throw new DirectoryFailure("dir.unsupported");

    private sealed record Claim(long RunId, DirectorySource Source);

    private async Task<Claim?> ClaimAsync(long id, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var source = await db.Sources.SingleOrDefaultAsync(s => s.Id == id, ct);
        var now = clock.GetUtcNow();
        if (source is not { Enabled: true, ConnectionTestedAt: not null } || (source.SyncRequestedAt is null &&
            source.LastAttemptAt is { } last && last.AddMinutes(source.SyncMinutes) > now))
        {
            db.ChangeTracker.Clear();
            return null;
        }

        var active = await db.SyncRuns.SingleOrDefaultAsync(r => r.SourceId == id && r.CompletedAt == null, ct);
        if (active is not null)
        {
            if (active.StartedAt + ClaimLease > now)
            {
                db.ChangeTracker.Clear();
                return null;
            }
            active.CompletedAt = now;
            active.Error = new Msg("dir.interrupted").Encode();
        }

        var run = new SyncRun { SourceId = id, StartedAt = now };
        db.SyncRuns.Add(run);
        source.LastAttemptAt = now;
        source.SyncRequestedAt = null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return new Claim(run.Id, source);
    }

    private async Task FinishAsync(Claim claim, DirectoryInventory? inventory, Msg? failure, CancellationToken ct)
    {
        await using var tx = await db.WriteAsync(ct);
        var run = await db.SyncRuns.SingleOrDefaultAsync(r => r.Id == claim.RunId, ct);
        if (run is null || run.CompletedAt is not null)
        {
            db.ChangeTracker.Clear();
            return;
        }

        var now = clock.GetUtcNow();
        var source = await db.Sources.SingleOrDefaultAsync(s => s.Id == claim.Source.Id, ct);
        run.CompletedAt = now;
        var published = false;
        if (source is not { Enabled: true } || source.Revision != claim.Source.Revision)
        {
            run.Error = new Msg("dir.settings-changed").Encode();
        }
        else
        {
            var key = $"directory:{source.Id}";
            var link = $"/Admin/Source/{source.Id}";
            if (inventory is null)
            {
                var error = failure ?? new Msg("dir.inventory-incomplete");
                source.LastError = run.Error = error.Encode();
                // One failed run between good ones (a slow Graph page, a restarting server) is shown on the source and
                // in the sync history; it becomes an alert when the run before failed too, or the source never synced.
                var previous = await db.SyncRuns.AsNoTracking()
                    .Where(r => r.SourceId == source.Id && r.Id != run.Id && r.CompletedAt != null)
                    .OrderByDescending(r => r.Id).Select(r => (bool?)r.InventoryComplete).FirstOrDefaultAsync(ct);
                if (previous != true || source.LastSuccessAt is null)
                    await alerts.SetAsync(key + ":sync", new Msg("alert.source-sync", source.Name, error), link, ct);
            }
            else
            {
                // The first successful sync is the baseline: everything in it is new, so it records no changes. A changed
                // connection clears LastSuccessAt but still reads the same directory, so an earlier read is the baseline then.
                var known = source.LastSuccessAt is not null || await db.Objects.AnyAsync(o => o.SourceId == source.Id &&
                    o.Kind == ObjectKind.Group && o.MembershipAt != null, ct);
                var incomplete = await PublishAsync(source.Id, inventory, now, known, ct);
                if (inventory.SignInError is null)
                    source.SignInsReadAt = inventory.SignInsRead ? now : null;
                source.LastSuccessAt = now;
                run.InventoryComplete = true;
                var coverage = incomplete == 0 ? null : new Msg("dir.coverage-incomplete", incomplete);
                run.Error = source.LastError = (coverage ?? inventory.SignInError)?.Encode();
                await alerts.SetAsync(key + ":sync", null, null, ct);
                await alerts.SetAsync(key + ":coverage", coverage is null ? null : new Msg("alert.source-coverage", source.Name, coverage), link, ct);
                // A missing permission stays until someone acts; any other failure is shown on the source and usually passes.
                if (inventory.SignInError is not { Key: not "graph.signins-forbidden" })
                    await alerts.SetAsync(key + ":signins", inventory.SignInError is { } signIns ? new Msg("alert.source-coverage", source.Name, signIns) : null, link, ct);
                published = true;
            }
        }

        await db.SaveChangesAsync(ct);
        // New and renamed groups go to the folder of their dynamic rule before a review of them is planned.
        if (published)
            await FolderRules.ApplyAsync(db, audit, FolderRules.Worker, ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        // New membership can unblock reviews or replace their snapshots.
        if (published)
            signal.RequestReconcile();
    }

    private static string? Sid(ObservedObject observed) =>
        observed.Sid?.Trim().ToUpperInvariant() is { Length: > 0 and <= 184 } sid ? sid : null;

    /// <summary>Whole seconds: PostgreSQL drops the last digit of a file time, and every sync would write every account again.</summary>
    private static DateTimeOffset? Seconds(DateTimeOffset? value) =>
        value is { } at ? new DateTimeOffset(at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero) : null;

    private async Task<int> PublishAsync(long sourceId, DirectoryInventory inventory, DateTimeOffset now, bool record, CancellationToken ct)
    {
        var existing = await db.Objects.Where(o => o.SourceId == sourceId).ToDictionaryAsync(o => o.ExternalId, ct);
        var changes = new List<MembershipChange>();
        void Record(long groupId, long? memberId, ChangeKind kind)
        {
            if (record)
                changes.Add(new MembershipChange { SourceId = sourceId, GroupId = groupId, MemberId = memberId, Kind = kind, At = now });
        }

        var incomplete = 0;
        foreach (var current in existing.Values)
        {
            if (!inventory.Objects.ContainsKey(current.ExternalId) && (current.Foreign || inventory.EnumeratedKinds.Contains(current.Kind)))
            {
                if (!current.Foreign && current.Kind == ObjectKind.Group && inventory.UnreadError(current.ExternalId) is { } unread)
                {
                    // Not read this time is not removed: keep the group with its last members, and block its reviews.
                    if (!current.Missing)
                    {
                        current.CoverageComplete = false;
                        current.CoverageError = unread;
                        incomplete++;
                    }
                    continue;
                }
                if (!current.Missing && !current.Foreign && current.Kind == ObjectKind.Group)
                    Record(current.Id, null, ChangeKind.GroupRemoved);
                current.Missing = true;
                current.CoverageComplete = false;
            }
        }

        // Groups that appeared in this sync, new or back after being missing; new ones record no members of their own.
        var appeared = new List<DirectoryObject>();
        var created = new HashSet<DirectoryObject>();
        // Groups whose members were never read completely before: their first complete read is the baseline, so members
        // missed by an earlier partial read are not reported as added.
        var baseline = new HashSet<DirectoryObject>();
        foreach (var observed in inventory.Objects.Values)
        {
            var returned = false;
            if (!existing.TryGetValue(observed.Id, out var current))
            {
                current = new DirectoryObject { SourceId = sourceId, ExternalId = observed.Id, Name = observed.Id };
                existing.Add(observed.Id, current);
                db.Objects.Add(current);
                created.Add(current);
            }
            else
            {
                returned = current.Missing;
                if (current.MembershipAt is null)
                    baseline.Add(current);
                // Known before only as a member of another kind: its first group membership is a baseline too.
                if (current.Kind != ObjectKind.Group && observed.Kind == ObjectKind.Group)
                    created.Add(current);
            }

            current.Missing = false;
            current.Foreign = observed.Foreign;
            if (observed.HasMetadata || current.Kind == ObjectKind.Other || observed.Kind != ObjectKind.Other)
                current.Kind = observed.Kind;
            if (!string.IsNullOrWhiteSpace(observed.Name)) current.Name = observed.Name;
            if (observed.HasMetadata && observed.Kind == ObjectKind.Group)
            {
                current.Sid = Sid(observed);
                current.CopyOf = Guid.TryParse(observed.CopyOf, out var origin) && origin != Guid.Empty ? origin.ToString("D") : null;
                current.Facet = Facets.All.Contains(observed.Facet) ? observed.Facet : null;
                current.Detail = observed.Detail is { Length: > 0 and <= 2000 } detail ? detail : null;
            }
            else if (observed.Kind == ObjectKind.Group && current.Facet is null && Facets.All.Contains(observed.Facet))
                current.Facet = observed.Facet; // a group known only from a grant still shows what kind of group it is
            if (observed.HasMetadata && observed.Kind == ObjectKind.User)
            {
                current.Login = observed.Login?.Trim() is { Length: > 0 and <= 256 } login ? login : null;
                current.GivenName = observed.GivenName?.Trim() is { Length: > 0 and <= 128 } given ? given : null;
                current.Surname = observed.Surname?.Trim() is { Length: > 0 and <= 128 } surname ? surname : null;
                current.Address = observed.Foreign ? null : observed.Address;
                current.Enabled = observed.Enabled;
                current.Sid = Sid(observed);
                current.AccountCreatedAt = Seconds(observed.CreatedAt);
                current.AccountExpiresAt = Seconds(observed.ExpiresAt);
                if (inventory.SignInError is null)
                    current.LastSignInAt = inventory.SignInsRead ? Seconds(observed.LastSignInAt) : null;
                current.Language = Cultures.Normalize(observed.Language) ?? (string.IsNullOrWhiteSpace(observed.Language) ? null : observed.Language.Trim()[..Math.Min(observed.Language.Trim().Length, 16)]);
            }
            if (current.Kind != ObjectKind.Group) continue;
            if (current.Foreign)
            {
                // Its membership belongs to another domain; snapshots resolve it through that domain's source.
                current.CoverageComplete = false;
                current.CoverageError = null;
                continue;
            }
            if (returned || created.Contains(current))
                appeared.Add(current);

            if (!inventory.Groups.TryGetValue(observed.Id, out var group))
            {
                current.CoverageComplete = false;
                current.CoverageError = new Msg("dir.not-enumerated").Encode();
                incomplete++;
                continue;
            }

            current.CoverageComplete = group.Error is null;
            current.CoverageError = group.Error;
            if (current.CoverageComplete) current.MembershipAt = now;
            else incomplete++;
        }

        await db.SaveChangesAsync(ct); // Get keys for objects first observed in this inventory.
        foreach (var group in appeared)
            Record(group.Id, null, ChangeKind.GroupAdded);
        var byId = existing.Values.ToDictionary(o => o.Id);
        var edges = from edge in db.Edges.AsNoTracking()
                    join directoryGroup in db.Objects on edge.GroupId equals directoryGroup.Id
                    where directoryGroup.SourceId == sourceId
                    select edge;
        await foreach (var edge in edges.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (!inventory.Groups.TryGetValue(byId[edge.GroupId].ExternalId, out var group)) continue;
            if (!group.Members.Remove(byId[edge.MemberId].ExternalId) && group.Error is null)
            {
                db.Edges.Remove(edge);
                Record(edge.GroupId, edge.MemberId, ChangeKind.MemberRemoved);
            }
        }
        foreach (var (groupId, group) in inventory.Groups)
        {
            var directoryGroup = existing[groupId];
            // Partly read groups would report members as added that were only missed before.
            var recordMembers = group.Error is null && !created.Contains(directoryGroup) && !baseline.Contains(directoryGroup);
            foreach (var memberId in group.Members)
            {
                var member = existing[memberId].Id;
                db.Edges.Add(new MembershipEdge { GroupId = directoryGroup.Id, MemberId = member });
                if (recordMembers)
                    Record(directoryGroup.Id, member, ChangeKind.MemberAdded);
            }
        }
        db.Changes.AddRange(changes);
        return incomplete;
    }
}
