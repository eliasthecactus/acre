using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Acre.Audit;
using Acre.Data;
using Acre.Localization;
using Acre.Organization;
using Acre.Pages.Admin;
using Microsoft.EntityFrameworkCore;

namespace Acre.Administration;

/// <summary>
/// Which exports to keep: every export of the last week, the first of each week for a month, the first of each
/// two-week period for six months and the first of each month for two years. Buckets nest (weeks count from a Monday),
/// so an export kept at one step is the one kept at the next.
/// </summary>
public static class ExportRetention
{
    private static readonly DateOnly Monday = new(2001, 1, 1);

    public static IReadOnlySet<long> Keep(IEnumerable<(long Id, DateOnly Day, DateTimeOffset CreatedAt)> exports, DateOnly today)
    {
        var ordered = exports.OrderBy(e => e.Day).ThenBy(e => e.CreatedAt).ThenBy(e => e.Id).ToArray();
        var keep = new HashSet<long>();
        void FirstOf(DateOnly from, Func<DateOnly, long> bucket)
        {
            foreach (var group in ordered.Where(e => e.Day >= from).GroupBy(e => bucket(e.Day)))
                keep.Add(group.First().Id);
        }
        foreach (var export in ordered.Where(e => e.Day > today.AddDays(-7)))
            keep.Add(export.Id);
        FirstOf(today.AddMonths(-1), Week);
        FirstOf(today.AddMonths(-6), day => Week(day) / 2);
        FirstOf(today.AddYears(-2), day => day.Year * 12L + day.Month);
        return keep;
    }

    private static long Week(DateOnly day) => (day.DayNumber - Monday.DayNumber) / 7;
}

/// <summary>
/// Daily CSV exports of groups, effective owners and direct members, stored compressed in the database so they are
/// part of every volume backup. Made after <see cref="DailyAt"/> in the organization's time zone, thinned out by
/// <see cref="ExportRetention"/>.
/// </summary>
public sealed class MembershipExports(AcreDb db, Text text, AuditLog audit, TimeProvider time)
{
    public static readonly TimeSpan DailyAt = TimeSpan.FromHours(2);
    private const string Worker = "system:worker";

    /// <summary>Makes today's export once it is due, then applies the retention. Called by the worker.</summary>
    public async Task RunDueAsync(CancellationToken ct)
    {
        var settings = await db.Settings.AsNoTracking().SingleOrDefaultAsync(ct);
        if (settings is null)
            return;
        var local = TimeZoneInfo.ConvertTime(time.GetUtcNow(), SiteDefaults.ZoneOf(settings.ScheduleJson));
        var today = DateOnly.FromDateTime(local.DateTime);
        if (local.TimeOfDay >= DailyAt && !await db.Exports.AnyAsync(e => e.Day == today && !e.Manual, ct))
            await CreateAsync(false, Worker, ct);
        await PruneAsync(today, ct);
    }

    /// <summary>Makes an export now.</summary>
    public async Task<MembershipExport> CreateAsync(bool manual, string actor, CancellationToken ct)
    {
        var settings = await db.Settings.AsNoTracking().SingleAsync(ct);
        var language = Cultures.Normalize(settings.Language) ?? Cultures.Default;
        var now = time.GetUtcNow();
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, SiteDefaults.ZoneOf(settings.ScheduleJson)).DateTime);
        var (csv, groups, rows) = await BuildAsync(language, ct);

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray();
        using var buffer = new MemoryStream();
        await using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
            await gzip.WriteAsync(bytes, ct);
        var export = new MembershipExport
        {
            CreatedAt = now, Day = day, Manual = manual, Groups = groups, Rows = rows, Content = buffer.ToArray(),
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes))
        };
        await using var tx = await db.WriteAsync(ct);
        db.Exports.Add(export);
        await db.SaveChangesAsync(ct);
        audit.Record(actor, "export.create", Target(export.Id));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return export;
    }

    /// <summary>The CSV of an export, as it was written (UTF-8 with a byte order mark).</summary>
    public static async Task<byte[]> ReadAsync(MembershipExport export, CancellationToken ct)
    {
        using var source = new MemoryStream(export.Content);
        await using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var target = new MemoryStream();
        await gzip.CopyToAsync(target, ct);
        return target.ToArray();
    }

    public void RecordDownload(MembershipExport export, string actor) => audit.Record(actor, "export.download", Target(export.Id));

    internal static string Target(long id) => $"export:{id}";

    internal async Task PruneAsync(DateOnly today, CancellationToken ct)
    {
        var all = await db.Exports.AsNoTracking().Select(e => new { e.Id, e.Day, e.CreatedAt }).ToArrayAsync(ct);
        var keep = ExportRetention.Keep(all.Select(e => (e.Id, e.Day, e.CreatedAt)), today);
        var drop = all.Select(e => e.Id).Where(id => !keep.Contains(id)).ToArray();
        if (drop.Length == 0)
            return;
        await using var tx = await db.WriteAsync(ct);
        await db.Exports.Where(e => drop.Contains(e.Id)).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>One row per group and direct member; a group without members gets one row without a member.</summary>
    private async Task<(string Csv, int Groups, int Rows)> BuildAsync(string language, CancellationToken ct)
    {
        string T(string key) => text.Get(language, key);
        var sources = await db.Sources.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        var folders = await db.Folders.AsNoTracking().ToDictionaryAsync(f => f.Id, ct);
        var settings = await db.GroupSettings.AsNoTracking().ToDictionaryAsync(s => s.GroupId, ct);
        var groups = await db.Objects.AsNoTracking().Where(o => o.Kind == ObjectKind.Group && !o.Missing && !o.Foreign)
            .Select(o => new { o.Id, o.Name, o.ExternalId, o.SourceId }).ToArrayAsync(ct);
        var members = (await (from edge in db.Edges.AsNoTracking()
                              join member in db.Objects.AsNoTracking() on edge.MemberId equals member.Id
                              select new { edge.GroupId, member.Name, member.Kind, member.Address, member.ExternalId, member.SourceId })
                .ToArrayAsync(ct)).ToLookup(m => m.GroupId);

        var owners = new Dictionary<long, (long? Owner, string Assignment)>();
        foreach (var group in groups)
        {
            var setting = settings.GetValueOrDefault(group.Id);
            var owner = EffectiveOwner.Of(folders, setting?.OwnerId, setting?.FolderId);
            owners[group.Id] = (owner, owner is null ? "export.owner.none" : setting?.OwnerId is not null ? "export.owner.direct" : "export.owner.inherited");
        }
        var ownerIds = owners.Values.Select(o => o.Owner).OfType<long>().Distinct().ToArray();
        var people = await db.Objects.AsNoTracking().Where(o => ownerIds.Contains(o.Id))
            .Select(o => new { o.Id, o.Name, o.Address, o.SourceId }).ToDictionaryAsync(o => o.Id, ct);

        string Path(long? folderId)
        {
            var names = new List<string>();
            for (var id = folderId; id is { } current && folders.TryGetValue(current, out var folder) && names.Count < 64; id = folder.ParentId)
                names.Add(folder.Name);
            names.Reverse();
            return string.Join(" / ", names);
        }

        var rows = new List<string?[]>();
        foreach (var group in groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Id))
        {
            var (ownerId, assignment) = owners[group.Id];
            var owner = ownerId is { } id ? people.GetValueOrDefault(id) : null;
            string?[] prefix =
            [
                group.Name, sources.GetValueOrDefault(group.SourceId), group.ExternalId, Path(settings.GetValueOrDefault(group.Id)?.FolderId),
                T(assignment), owner?.Name, owner?.Address, owner is null ? null : sources.GetValueOrDefault(owner.SourceId)
            ];
            var direct = members[group.Id].OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            if (direct.Length == 0)
                rows.Add([.. prefix, null, null, null, null, null]);
            foreach (var member in direct)
                rows.Add([.. prefix, member.Name, T($"enum.ObjectKind.{member.Kind}"), member.Address, sources.GetValueOrDefault(member.SourceId), member.ExternalId]);
        }
        string[] header =
        [
            "export.col.group", "export.col.group-source", "export.col.group-id", "export.col.folder", "export.col.assignment",
            "export.col.owner", "export.col.owner-mail", "export.col.owner-source", "export.col.member", "export.col.member-kind",
            "export.col.member-mail", "export.col.member-source", "export.col.member-id"
        ];
        var csv = Csv.Write(header.Select(T), rows, Cultures.For(language).TextInfo.ListSeparator);
        return (csv, groups.Length, rows.Count);
    }
}
