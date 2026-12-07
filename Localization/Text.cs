using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Acre.Localization;

/// <summary>How to render text for one reader: the language, its number culture, and the time zone for instants.</summary>
public sealed record Formatting(string Language, CultureInfo Culture, TimeZoneInfo Zone);

public static class Cultures
{
    public const string Default = "en";
    public static readonly IReadOnlyList<string> Supported = ["en", "de"];

    private static readonly CultureInfo English = Build("en-GB", null);
    // Swiss convention: 1'000 with a straight apostrophe, rather than the ICU typographic one.
    private static readonly CultureInfo German = Build("de-CH", "'");

    public static CultureInfo For(string language) => language == "de" ? German : English;

    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var language = value.Trim().Split('-', '_')[0].ToLowerInvariant();
        return Supported.Contains(language) ? language : null;
    }

    public static string Current => Normalize(CultureInfo.CurrentUICulture.Name) ?? Default;

    public static Formatting Formatting(string? language, TimeZoneInfo zone)
    {
        var chosen = Normalize(language) ?? Default;
        return new Formatting(chosen, For(chosen), zone);
    }

    public static void Apply(string language)
    {
        var culture = For(Normalize(language) ?? Default);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    private static CultureInfo Build(string name, string? groupSeparator)
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo(name).Clone();
        if (groupSeparator is not null)
        {
            culture.NumberFormat.NumberGroupSeparator = groupSeparator;
            culture.NumberFormat.CurrencyGroupSeparator = groupSeparator;
            culture.NumberFormat.PercentGroupSeparator = groupSeparator;
        }
        return CultureInfo.ReadOnly(culture);
    }
}

/// <summary>Resource tables for every supported language, loaded from embedded JSON files.</summary>
public sealed class Text
{
    private readonly FrozenDictionary<string, FrozenDictionary<string, string>> tables;

    public Text()
    {
        var assembly = typeof(Text).Assembly;
        tables = Cultures.Supported.ToFrozenDictionary(language => language, language => Load(assembly, language));
    }

    public IReadOnlyDictionary<string, string> Table(string language) => tables[language];

    public bool Has(string key) => tables[Cultures.Default].ContainsKey(key);

    public string Get(string language, string key) =>
        tables.TryGetValue(language, out var table) && table.TryGetValue(key, out var value) ? value
        : tables[Cultures.Default].TryGetValue(key, out var fallback) ? fallback
        : key;

    public string Format(Formatting formatting, string key, params object?[] args)
    {
        var template = Get(formatting.Language, key);
        if (args.Length == 0)
            return template;
        var values = new object?[args.Length];
        for (var i = 0; i < args.Length; i++)
            values[i] = Value(formatting, args[i]);
        try { return string.Format(formatting.Culture, template, values); }
        catch (FormatException) { return template; }
    }

    /// <summary>Formats a text that depends on a count: "key.one" when the count is 1 and the language has that form.</summary>
    public string Count(Formatting formatting, string key, long count, params object?[] args)
    {
        var one = key + ".one";
        var useOne = count == 1 && tables.TryGetValue(formatting.Language, out var table) && table.ContainsKey(one);
        return Format(formatting, useOne ? one : key, args);
    }

    public string Render(Formatting formatting, Msg message) => Format(formatting, message.Key, [.. message.Args]);

    /// <summary>Renders a stored value: an encoded <see cref="Msg"/> is localized, anything else is shown as written.</summary>
    public string Render(Formatting formatting, string? stored) =>
        stored is null ? "" : Msg.TryDecode(stored, out var message) ? Render(formatting, message!) : stored;

    public string Time(Formatting formatting, DateTimeOffset value)
    {
        var local = TimeZoneInfo.ConvertTime(value, formatting.Zone);
        return string.Format(CultureInfo.InvariantCulture, Get(formatting.Language, "fmt.time"), local.DateTime, formatting.Zone.Id);
    }

    /// <summary>A time in the reader's zone without naming the zone, for tables that name it once.</summary>
    public string Stamp(Formatting formatting, DateTimeOffset value) =>
        string.Format(CultureInfo.InvariantCulture, Get(formatting.Language, "fmt.stamp"), TimeZoneInfo.ConvertTime(value, formatting.Zone).DateTime);

    public string Date(Formatting formatting, DateOnly value) =>
        string.Format(CultureInfo.InvariantCulture, Get(formatting.Language, "fmt.date"), value.ToDateTime(TimeOnly.MinValue));

    public string Enum<T>(Formatting formatting, T value) where T : struct, System.Enum =>
        Get(formatting.Language, $"enum.{typeof(T).Name}.{value}");

    private object? Value(Formatting formatting, object? arg) => arg switch
    {
        Msg message => Render(formatting, message),
        string text when Msg.TryDecode(text, out var message) => Render(formatting, message!),
        DateTimeOffset at => Time(formatting, at),
        DateOnly day => Date(formatting, day),
        System.Enum value => Get(formatting.Language, $"enum.{value.GetType().Name}.{value}"),
        _ => arg
    };

    private static FrozenDictionary<string, string> Load(Assembly assembly, string language)
    {
        using var stream = assembly.GetManifestResourceStream($"Acre.Localization.{language}.json")
            ?? throw new InvalidOperationException($"The {language} resource table is missing from the build.");
        return (JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidOperationException($"The {language} resource table is empty.")).ToFrozenDictionary(StringComparer.Ordinal);
    }
}
