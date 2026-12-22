using System.Text.Json;
using System.Text.RegularExpressions;
using Acre.Localization;
using Xunit;

namespace Acre.Tests;

public partial class LocalizationTests
{
    private static readonly Text Text = new();
    private static readonly TimeZoneInfo Zurich = TimeZoneInfo.FindSystemTimeZoneById("Europe/Zurich");

    [Fact]
    public void Every_language_has_the_same_keys_and_placeholders()
    {
        var english = Text.Table(Cultures.Default);
        foreach (var language in Cultures.Supported)
        {
            var table = Text.Table(language);
            Assert.Empty(english.Keys.Except(table.Keys));
            Assert.Empty(table.Keys.Except(english.Keys));
            foreach (var (key, value) in english)
                Assert.True(Placeholders(value).SetEquals(Placeholders(table[key])), $"{language}: {key}");
        }
    }

    [Fact]
    public void German_follows_Swiss_conventions()
    {
        foreach (var (key, value) in Text.Table("de"))
        {
            Assert.False(value.Contains('ß'), key);
            Assert.False(value.IndexOfAny(['–', '—', '„', '“', '”', '«', '»', '’']) >= 0, key);
        }
    }

    [Fact]
    public void Every_template_formats()
    {
        var args = Enumerable.Range(0, 5).Select(i => (object?)i).ToArray();
        foreach (var language in Cultures.Supported)
        {
            var formatting = Cultures.Formatting(language, Zurich);
            foreach (var key in Text.Table(language).Keys.Where(k => !k.StartsWith("fmt.", StringComparison.Ordinal)))
                _ = string.Format(formatting.Culture, Text.Get(language, key), args);
        }
    }

    [Fact]
    public void Every_key_used_in_the_source_exists()
    {
        var root = SourceRoot();
        var known = Text.Table(Cultures.Default);
        var prefixes = known.Keys.Select(k => k[..k.IndexOf('.')]).ToHashSet(StringComparer.Ordinal);
        // Audit codes are shown through the audit.action and audit.outcome prefixes.
        var audit = known.Keys.Where(k => k.StartsWith("audit.action.", StringComparison.Ordinal))
            .Select(k => k["audit.action.".Length..]).ToHashSet(StringComparer.Ordinal);
        var files = System.IO.Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".cshtml", StringComparison.Ordinal))
            .Where(f => !Regex.IsMatch(f, @"[/\\](bin|obj|tests|Migrations|node_modules)[/\\]"));
        var missing = new List<string>();
        foreach (var file in files)
            foreach (Match match in KeyLiteral().Matches(File.ReadAllText(file)))
            {
                var key = match.Groups[1].Value;
                if (prefixes.Contains(key[..key.IndexOf('.')]) && !known.ContainsKey(key) && !audit.Contains(key) &&
                    key is not ("audit.action" or "audit.outcome" or "graph.microsoft.com"))
                    missing.Add($"{Path.GetRelativePath(root, file)}: {key}");
            }
        Assert.Empty(missing);
    }

    [Fact]
    public void Dynamic_keys_exist()
    {
        foreach (var language in Cultures.Supported)
            Assert.True(Text.Has($"language.{language}"));
        foreach (var tab in Acre.Pages.Admin.OperationsModel.TabKeys)
        {
            Assert.True(Text.Has($"ops.tab.{tab}"), tab);
            Assert.True(Text.Has($"ops.search.{tab}"), tab);
        }
        foreach (var kind in Enum.GetNames<Acre.Notifications.SmtpSettings.SampleKind>())
            Assert.True(Text.Has($"settings.mail-template.{kind.ToLowerInvariant()}"), kind);
        foreach (var (tab, _) in Acre.Pages.Admin.SettingsModel.Tabs)
            Assert.True(Text.Has($"settings.tab.{tab}"), tab);
        foreach (var region in Acre.Web.TimeZones.All.Select(z => z.Region).Distinct())
            Assert.True(Text.Has($"tz.region.{region}"), region);
        foreach (var value in Acre.Web.Brand.Bases)
            Assert.True(Text.Has($"branding.base.{value}"), value);
        foreach (var value in Acre.Web.Brand.Fonts)
            Assert.True(Text.Has($"branding.font.{value}"), value);
        foreach (var value in Acre.Web.Brand.Radii)
            Assert.True(Text.Has($"branding.radius.{value}"), value);
        foreach (var kind in Enum.GetValues<Acre.Data.DirectoryKind>())
            foreach (var step in Acre.Web.SetupGuides.For(kind))
            {
                Assert.True(Text.Has(step.Title), step.Title);
                Assert.True(Text.Has(step.Text), step.Text);
            }
        foreach (var guide in new[] { "ad", "entra" })
            Assert.True(Text.Has($"guide.{guide}.intro"), guide);
        foreach (var worker in new[] { "scheduler", "outbox", "directory", "retention", "certificates", "access" })
            Assert.True(Text.Has($"worker.{worker}"));
        foreach (var role in Enum.GetNames<Acre.Administration.ConsoleRole>())
            Assert.True(Text.Has($"notice.sso-group.{role}"), role);
        foreach (var kind in Enum.GetNames<Acre.Data.JobKind>())
            Assert.True(Text.Has($"audit.action.mail.{kind.ToLowerInvariant()}"), kind);
        foreach (var state in new[] { "approved", "issuereported", "expired", "cancelled" })
            Assert.True(Text.Has($"audit.action.review.{state}"), state);
        AssertEnum<Acre.Data.ObjectKind>();
        AssertEnum<Acre.Data.Recurrence>();
        AssertEnum<Acre.Data.ReviewState>();
        AssertEnum<Acre.Data.ReviewDecision>();
        AssertEnum<Acre.Data.DirectoryKind>();
        AssertEnum<Acre.Data.SignInKind>();
        AssertEnum<Acre.Data.MailRoute>();
        AssertEnum<Acre.Data.JobKind>();
        AssertEnum<Acre.Data.JobState>();
        AssertEnum<Acre.Data.CertificateSource>();
        AssertEnum<Acre.Certificates.RequestKeyType>();
    }

    [Fact]
    public void Stored_messages_round_trip_and_render_per_reader()
    {
        var at = new DateTimeOffset(2026, 11, 5, 12, 30, 0, TimeSpan.Zero);
        var stored = new Msg("alert.review", 42, new Msg("dir.coverage-incomplete", 1200), at).Encode();
        Assert.True(Msg.TryDecode(stored, out var decoded));
        Assert.Equal("alert.review", decoded!.Key);

        var german = Text.Render(Cultures.Formatting("de", Zurich), stored);
        Assert.Contains("Überprüfung #42", german);
        Assert.Contains("1'200 Prüfobjekt(en)", german);
        var english = Text.Render(Cultures.Formatting("en", Zurich), stored);
        Assert.Contains("1,200", english);
    }

    [Fact]
    public void Times_use_the_reader_language_and_zone()
    {
        var at = new DateTimeOffset(2026, 11, 5, 12, 30, 0, TimeSpan.Zero);
        Assert.Equal("05.11.2026, 13.30 Uhr (Europe/Zurich)", Text.Time(Cultures.Formatting("de", Zurich), at));
        Assert.Equal("2026-11-05 13:30 (Europe/Zurich)", Text.Time(Cultures.Formatting("en", Zurich), at));
    }

    [Fact]
    public void Plain_stored_text_is_shown_as_written()
    {
        Assert.Equal("legacy reason", Text.Render(Cultures.Formatting("de", Zurich), "legacy reason"));
        Assert.False(Msg.TryDecode("{\"k\":", out _));
    }

    [Theory]
    [InlineData("de-CH", "de")]
    [InlineData("DE_de", "de")]
    [InlineData("en-US", "en")]
    [InlineData("fr-CH", null)]
    [InlineData(" ", null)]
    public void Language_tags_normalize(string value, string? expected) => Assert.Equal(expected, Cultures.Normalize(value));

    private static void AssertEnum<T>() where T : struct, Enum
    {
        foreach (var name in Enum.GetNames<T>())
            Assert.True(Text.Has($"enum.{typeof(T).Name}.{name}"), $"{typeof(T).Name}.{name}");
    }

    private static HashSet<string> Placeholders(string value) =>
        Placeholder().Matches(value).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    private static string SourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Acre.csproj")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Acre.csproj was not found above the test output.");
    }

    [GeneratedRegex(@"\{(\d+)")]
    private static partial Regex Placeholder();

    [GeneratedRegex("\"([a-z]+(?:\\.[a-z0-9-]+)+)\"")]
    private static partial Regex KeyLiteral();
}
