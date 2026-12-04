namespace Acre.Web;

/// <summary>The IANA time zones offered in pickers, grouped by region and labelled with their current UTC offset.</summary>
public static class TimeZones
{
    private static readonly string[] Regions =
        ["Africa", "America", "Antarctica", "Arctic", "Asia", "Atlantic", "Australia", "Europe", "Indian", "Pacific"];

    private static readonly Lazy<Zone[]> Zones = new(Load);

    public sealed record Zone(string Id, string Region, string City, TimeZoneInfo Info)
    {
        public string Label(DateTimeOffset now)
        {
            var offset = Info.GetUtcOffset(now);
            var sign = offset < TimeSpan.Zero ? "−" : "+";
            return $"{City} (UTC{sign}{offset.Duration():hh\\:mm})";
        }
    }

    public static IReadOnlyList<Zone> All => Zones.Value;

    public static IEnumerable<IGrouping<string, Zone>> ByRegion => All.GroupBy(z => z.Region);

    public static bool IsKnown(string? id) => id is not null && TimeZoneInfo.TryFindSystemTimeZoneById(id, out _);

    private static Zone[] Load()
    {
        var zones = TimeZoneInfo.GetSystemTimeZones()
            .Select(z => z.Id)
            .Where(id => id.IndexOf('/') is > 0 and var slash && Regions.Contains(id[..slash]))
            .Distinct()
            .Select(id =>
            {
                var slash = id.IndexOf('/');
                var city = id[(slash + 1)..].Replace('_', ' ').Replace("/", " / ");
                return new Zone(id, id[..slash], city, TimeZoneInfo.FindSystemTimeZoneById(id));
            })
            .OrderBy(z => z.Region, StringComparer.Ordinal).ThenBy(z => z.City, StringComparer.Ordinal)
            .ToList();
        if (TimeZoneInfo.TryFindSystemTimeZoneById("UTC", out var utc))
            zones.Insert(0, new Zone("UTC", "UTC", "UTC", utc));
        return [.. zones];
    }
}
