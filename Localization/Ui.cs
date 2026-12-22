using Acre.Data;
using Acre.Web;
using Microsoft.EntityFrameworkCore;

namespace Acre.Localization;

/// <summary>Organization-wide language, display time zone and branding, cached briefly for request rendering.</summary>
public sealed class SiteDefaults(TimeProvider time)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private volatile Snapshot? current;

    public string Language => current?.Language ?? Cultures.Default;
    public TimeZoneInfo Zone => current?.Zone ?? TimeZoneInfo.Utc;
    public Brand Brand => current?.Brand ?? Brand.Default;
    /// <summary>False until the first administrator has completed setup.</summary>
    public bool Configured => current?.Configured ?? true;

    public async Task RefreshAsync(AcreDb db, CancellationToken ct)
    {
        if (current is { } loaded && time.GetUtcNow() - loaded.At < Lifetime)
            return;
        var settings = await db.Settings.AsNoTracking().SingleOrDefaultAsync(ct);
        var assets = await db.BrandAssets.AsNoTracking().Select(a => a.Kind).ToArrayAsync(ct);
        current = new Snapshot(Cultures.Normalize(settings?.Language) ?? Cultures.Default, ZoneOf(settings?.ScheduleJson),
            settings is null ? Brand.Default : BrandOf(settings, assets), settings is not null, time.GetUtcNow());
    }

    public void Invalidate() => current = null;

    public static TimeZoneInfo ZoneOf(string? scheduleJson)
    {
        if (scheduleJson is null)
            return TimeZoneInfo.Utc;
        try
        {
            return TimeZoneInfo.TryFindSystemTimeZoneById(ScheduleRule.Read(scheduleJson).TimeZone, out var zone) ? zone : TimeZoneInfo.Utc;
        }
        catch (System.Text.Json.JsonException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    public static Brand BrandOf(Settings settings, IEnumerable<string> assets) =>
        new(settings.BrandName, settings.BrandColor, settings.BrandBase, settings.BrandFont, settings.BrandRadius, settings.SupportEmail,
            settings.BrandVersion, assets.ToHashSet());

    public static Formatting For(Settings settings, string? language = null) =>
        Cultures.Formatting(Cultures.Normalize(language) ?? settings.Language, ZoneOf(settings.ScheduleJson));

    private sealed record Snapshot(string Language, TimeZoneInfo Zone, Brand Brand, bool Configured, DateTimeOffset At);
}

/// <summary>Per-request rendering helpers for pages: localized text, stored messages, instants and enum labels.</summary>
public sealed class Ui(Text text, SiteDefaults defaults)
{
    private Formatting? formatting;

    public Formatting Formatting => formatting ??= Cultures.Formatting(Cultures.Current, defaults.Zone);
    public string Language => Formatting.Language;
    public string ZoneId => Formatting.Zone.Id;
    public Brand Brand => defaults.Brand;

    public string T(string key, params object?[] args) => text.Format(Formatting, key, args);
    public string Msg(string? stored) => text.Render(Formatting, stored);
    public string Msg(Msg message) => text.Render(Formatting, message);
    public string Time(DateTimeOffset? value, string noneKey = "common.none") => value is { } at ? text.Time(Formatting, at) : T(noneKey);
    public string Stamp(DateTimeOffset? value, string noneKey = "common.none") => value is { } at ? text.Stamp(Formatting, at) : T(noneKey);
    /// <summary>An occurrence with its weekday, in the time zone of its schedule.</summary>
    public string Occurrence(DateTimeOffset value, string zoneId)
    {
        var own = TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone) ? Cultures.Formatting(Language, zone) : Formatting;
        return TimeZoneInfo.ConvertTime(value, own.Zone).ToString("dddd", own.Culture) + ", " + text.Time(own, value);
    }
    public string Date(DateOnly value) => text.Date(Formatting, value);
    public string Enum<T>(T value) where T : struct, System.Enum => text.Enum(Formatting, value);
    public string Number(long value) => value.ToString("N0", Formatting.Culture);

    /// <summary>A stored technical code with an optional label (audit actions and outcomes); unknown codes are shown as stored.</summary>
    public string Code(string prefix, string? value) =>
        value is null ? "" : text.Has($"{prefix}.{value}") ? T($"{prefix}.{value}") : Msg(value);
}
