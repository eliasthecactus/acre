using Acre.Data;
using Acre.Localization;
using Acre.Notifications;
using Xunit;

namespace Acre.Tests;

public class MailTests
{
    private static readonly MailTemplates Templates = new(new Text());
    private static readonly TimeZoneInfo Zurich = TimeZoneInfo.FindSystemTimeZoneById("Europe/Zurich");

    private static PacketMailContent Owner(PacketMailKind kind = PacketMailKind.Invitation, string? link = "https://acre.example/Review?token=abc",
        int count = 2) =>
        new(kind, false, count, count + 1, [new PacketMailGroup("Finance", "corp.example"), new PacketMailGroup("HR", "corp.example")],
            kind == PacketMailKind.Reminder ? new DateTimeOffset(2026, 11, 5, 8, 0, 0, TimeSpan.Zero) : null, 7, link, [], "https://acre.example");

    [Fact]
    public void Owner_mail_lists_every_group_once_in_German()
    {
        var mail = Templates.Packet(Owner(), Cultures.Formatting("de", Zurich));
        Assert.Equal("Zugriffsprüfung: Bitte prüfen Sie 2 Prüfobjekte", mail.Subject);
        Assert.Contains("- Finance (corp.example)", mail.Body);
        Assert.Contains("- HR (corp.example)", mail.Body);
        Assert.Contains("innert 7 Tagen ab.", mail.Body);
        Assert.Contains("https://acre.example/Review?token=abc", mail.Body);
    }

    [Fact]
    public void Long_packets_are_cut_with_a_count()
    {
        var groups = Enumerable.Range(1, 30).Select(i => new PacketMailGroup($"Group {i}", "corp")).ToArray();
        var content = new PacketMailContent(PacketMailKind.Invitation, false, 1200, 1200, groups.Take(PacketMailContent.ListLimit).ToArray(),
            null, 7, "https://acre.example/Review?token=abc", [], "https://acre.example");
        var mail = Templates.Packet(content, Cultures.Formatting("de", Zurich));
        Assert.Contains("Group 25", mail.Body);
        Assert.DoesNotContain("Group 26", mail.Body);
        Assert.Contains("und 1'175 weitere", mail.Body);
    }

    [Fact]
    public void Follow_up_names_the_new_groups_and_the_total()
    {
        var mail = Templates.Packet(Owner(PacketMailKind.Update), Cultures.Formatting("en", Zurich));
        Assert.Equal("Access review: 2 more review items for you", mail.Subject);
        Assert.Contains("3 review items are now open in total", mail.Body);
    }

    [Theory]
    [InlineData(PacketMailKind.Invitation)]
    [InlineData(PacketMailKind.Update)]
    [InlineData(PacketMailKind.Reminder)]
    public void Accounts_have_their_own_wording_and_section(PacketMailKind kind)
    {
        var german = Cultures.Formatting("de", Zurich);
        var both = Owner(kind) with { Accounts = 1, Groups = [new("Finance", "corp.example"), new("svc-backup", "corp.example", true)] };
        var mail = Templates.Packet(both, german);
        Assert.Contains("Prüfobjekte", mail.Subject);
        Assert.Matches("Gruppen, Rollen und Berechtigungen:\\s+- Finance[^-]+Konten:\\s+- svc-backup", mail.Body);
        Assert.DoesNotContain("weitere\n", mail.Body);

        var one = Templates.Packet(both with { Count = 1, Groups = [both.Groups[1]] }, german);
        Assert.Contains("Konto", one.Subject);
        Assert.DoesNotContain("Prüfobjekt", one.Subject + one.Body);
        Assert.DoesNotContain("Berechtigungen:", one.Body);
        Assert.DoesNotContain("mail.packet", mail.Body + one.Body + Templates.Packet(both with { Accounts = 2 }, german).Body);
    }

    [Fact]
    public void Reminder_never_contains_a_link()
    {
        var mail = Templates.Packet(Owner(PacketMailKind.Reminder, link: null), Cultures.Formatting("en", Zurich));
        Assert.StartsWith("Reminder", mail.Subject);
        Assert.DoesNotContain("token=", mail.Body);
        Assert.Contains("05.11.2026", Templates.Packet(Owner(PacketMailKind.Reminder, link: null), Cultures.Formatting("de", Zurich)).Body);
    }

    [Fact]
    public void Fallback_mail_summarizes_reasons_and_links_to_the_administration()
    {
        var content = new PacketMailContent(PacketMailKind.Invitation, true, 3000, 3000, [], null, 7, null,
            [new PacketMailReason(new Msg("route.unowned").Encode(), 2990), new PacketMailReason(new Msg("route.disabled").Encode(), 10)],
            "https://acre.example");
        var mail = Templates.Packet(content, Cultures.Formatting("de", Zurich));
        Assert.Equal("Acre: 3'000 Prüfobjekte ohne erreichbare verantwortliche Person", mail.Subject);
        Assert.Contains("- Keine verantwortliche Person zugewiesen: 2'990", mail.Body);
        Assert.Contains("- Konto der verantwortlichen Person deaktiviert: 10", mail.Body);
        Assert.Contains("https://acre.example/Admin/Groups?unowned=true", mail.Body);
        Assert.Contains("https://acre.example/Admin/Reviews?status=fallback", mail.Body);
        Assert.DoesNotContain("token=", mail.Body);
    }

    [Fact]
    public void Mails_to_the_fallback_mailbox_have_no_links_when_they_are_turned_off()
    {
        Assert.Equal("https://acre.example", new Settings { BaseUrl = "https://acre.example" }.FallbackBaseUrl);
        var off = new Settings { BaseUrl = "https://acre.example", FallbackLinks = false }.FallbackBaseUrl;
        var f = Cultures.Formatting("de", Zurich);
        var review = Templates.Packet(new PacketMailContent(PacketMailKind.Invitation, true, 3, 3, [], null, 7, null,
            [new PacketMailReason(new Msg("route.unowned").Encode(), 3)], off), f);
        var digest = Templates.Digest([new Alert { Key = "a", Message = new Msg("alert.unowned", 3).Encode(), Link = "/Admin/Groups" }], off, f);
        ChangeMailGroup[] groups = [new("Finance", "corp", null, [new(ChangeKind.MemberAdded, "Kim")])];
        var changes = Templates.Changes(groups, true, 1, off, f);
        foreach (var mail in new[] { review, digest, changes })
        {
            Assert.DoesNotContain("/Admin", mail.Body);
            Assert.DoesNotContain("href=", mail.Html);
        }
        Assert.Contains("Keine verantwortliche Person zugewiesen: 3", review.Body);
        Assert.Contains("3 importierte Prüfobjekt(e)", digest.Html);
        Assert.Contains("https://acre.example/Admin/Operations?tab=changes", Templates.Changes(groups, true, 1, "https://acre.example", f).Body);
    }

    [Fact]
    public void Digest_lists_alerts_in_the_reader_language()
    {
        var alerts = new[]
        {
            new Alert { Key = "a", Message = new Msg("alert.unowned", 3).Encode(), Link = "/Admin/Groups" },
            new Alert { Key = "b", Message = new Msg("alert.smtp-failed").Encode(), Link = "https://evil.example/" }
        };
        var mail = Templates.Digest(alerts, "https://acre.example", Cultures.Formatting("de", Zurich));
        Assert.Equal("Acre: 2 Meldungen brauchen Ihre Aufmerksamkeit", mail.Subject);
        Assert.Contains("https://acre.example/Admin/Groups", mail.Body);
        Assert.DoesNotContain("evil.example", mail.Body);
        Assert.Contains("3 importierte Prüfobjekt(e)", mail.Body);
    }
}

public class BrandedMailTests
{
    private static readonly MailTemplates Templates = new(new Text());

    [Fact]
    public void Html_part_carries_the_brand_and_escapes_content()
    {
        var brand = new MailBrand("Contoso Reviews", "#dc2626", "help@contoso.example", new MailImage([1, 2, 3], "image/png"));
        var content = new PacketMailContent(PacketMailKind.Invitation, false, 1, 1, [new PacketMailGroup("<Finance & Co>", "corp")], null, 7,
            "https://acre.example/Review?token=abc", [], "https://acre.example");
        var mail = Templates.Packet(content, Cultures.Formatting("en", TimeZoneInfo.Utc), brand);
        Assert.NotNull(mail.Html);
        Assert.Contains("cid:brand-logo", mail.Html);
        Assert.Contains("background:#dc2626", mail.Html);
        Assert.Contains("&lt;Finance &amp; Co&gt;", mail.Html);
        Assert.DoesNotContain("<Finance", mail.Html);
        Assert.Contains("help@contoso.example", mail.Html);
        Assert.Contains("Contoso Reviews only records your decision", mail.Body);
        Assert.Same(brand.Logo, mail.Logo);
    }

    [Fact]
    public void Message_has_text_html_and_inline_logo()
    {
        var message = new MailMessageText("s", "plain", "<p>html</p>", new MailImage([0x89, 0x50], "image/png"));
        var entity = SmtpTransport.Compose(message);
        var parts = entity is MimeKit.Multipart multipart ? Flatten(multipart).ToList() : [entity];
        Assert.Contains(parts, p => p.ContentType.MimeType == "text/plain");
        Assert.Contains(parts, p => p.ContentType.MimeType == "text/html");
        Assert.Contains(parts, p => p.ContentType.MimeType == "image/png" && p.ContentId == "brand-logo");
    }

    private static readonly PacketMailContent Invitation = new(PacketMailKind.Invitation, false, 1, 1, [new PacketMailGroup("Finance", "corp")],
        null, 7, "https://acre.example/Review?token=abc", [], "https://acre.example");

    [Theory]
    [InlineData(MailDesign.Standard)]
    [InlineData(MailDesign.Plain)]
    [InlineData(MailDesign.Bold)]
    public void Every_template_has_a_dark_design_and_swaps_to_the_dark_logo(string template)
    {
        var brand = new MailBrand("Contoso", "#0f766e", null, new MailImage([1], "image/png"), new MailImage([2], "image/png", MailBrand.DarkLogoId),
            template);
        var mail = Templates.Packet(Invitation, Cultures.Formatting("de", TimeZoneInfo.Utc), brand);
        Assert.Contains("prefers-color-scheme:dark", mail.Html);
        Assert.Contains("[data-ogsc] .x-tx", mail.Html);
        Assert.Contains("[data-ogsb] .x-page", mail.Html);
        Assert.Contains("name=\"color-scheme\" content=\"light dark\"", mail.Html);
        Assert.Contains("https://acre.example/Review?token=abc", mail.Html);
        if (template == MailDesign.Bold)
        {
            // The band is dark teal, so it shows the logo made for dark backgrounds and needs no swap.
            Assert.Contains("cid:" + MailBrand.DarkLogoId, mail.Html);
            Assert.DoesNotContain("cid:brand-logo\"", mail.Html);
            Assert.Null(mail.Logo);
            Assert.NotNull(mail.DarkLogo);
        }
        else
        {
            Assert.Contains("class=\"x-lgt\" src=\"cid:brand-logo\"", mail.Html);
            Assert.Contains("class=\"x-ldk\"", mail.Html);
            Assert.NotNull(mail.Logo);
            Assert.NotNull(mail.DarkLogo);
        }
    }

    [Fact]
    public void Plain_template_reads_like_a_letter()
    {
        var brand = new MailBrand("Contoso", "#0f766e", null, null, Template: MailDesign.Plain);
        var mail = Templates.Packet(Invitation, Cultures.Formatting("de", TimeZoneInfo.Utc), brand);
        Assert.DoesNotContain("<h1", mail.Html);
        Assert.Contains(">Guten Tag</p>", mail.Html);
        Assert.Contains("Freundliche Grüsse&#xA;Contoso", mail.Html);
        Assert.Contains("text-decoration:underline", mail.Html);
        Assert.Null(mail.Logo);
    }

    private static PacketMailContent For(MailRecipient? recipient, bool fallback = false) => Invitation with { Fallback = fallback, Recipient = recipient };

    [Theory]
    [InlineData(MailDesign.Standard)]
    [InlineData(MailDesign.Plain)]
    [InlineData(MailDesign.Bold)]
    public void Owners_are_greeted_by_name_in_every_template_and_in_the_mail_font(string template)
    {
        var brand = new MailBrand("Contoso", "#0f766e", null, null, Template: template, SignatureDe: "Freundliche Grüsse\nIhre Informatik");
        var mail = Templates.Packet(For(new MailRecipient("Max", "Muster", "Muster Max (IT)")), Cultures.Formatting("de", TimeZoneInfo.Utc), brand);
        Assert.StartsWith("Guten Tag Max Muster\n\n", mail.Body);
        Assert.Matches("style=\"font-family:[^\"]+\">Guten Tag Max Muster</p>", mail.Html);
        // The closing lines use the same font as the rest of the text.
        Assert.Matches("style=\"font-family:[^\"]+\">Freundliche Grüsse&#xA;Ihre Informatik</p>", mail.Html);
        Assert.Contains("<!--[if mso]><style>", mail.Html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(mail.Html!, "Guten Tag Max Muster"));
        Assert.True(mail.Html!.IndexOf("Guten Tag Max Muster", StringComparison.Ordinal) < mail.Html.IndexOf("https://acre.example/Review", StringComparison.Ordinal));
    }

    [Fact]
    public void Informal_greetings_use_the_given_name_and_the_formal_one_falls_back_to_the_display_name()
    {
        var de = Cultures.Formatting("de", TimeZoneInfo.Utc);
        var en = Cultures.Formatting("en", TimeZoneInfo.Utc);
        var informal = new MailBrand("Contoso", "#0f766e", null, null, Salutation: MailDesign.SalutationInformal);
        Assert.StartsWith("Hallo Max\n\n", Templates.Packet(For(new MailRecipient("Max", "Muster", "Max Muster")), de, informal).Body);
        Assert.StartsWith("Hi Alex\n\n", Templates.Packet(For(new MailRecipient(" Alex ", "Smith", "Alex Smith")), en, informal).Body);

        var formal = new MailBrand("Contoso", "#0f766e", null, null);
        Assert.StartsWith("Hello Smith Alex (IT)\n\n", Templates.Packet(For(new MailRecipient(null, " ", "Smith Alex (IT)")), en, formal).Body);
        // Without a given name, for example before the first sync after an upgrade, the informal greeting falls back to
        // the formal one with the display name.
        var nameless = Templates.Packet(For(new MailRecipient(null, null, "Muster Max (IT)")), de, informal);
        Assert.StartsWith("Guten Tag Muster Max (IT)\n\n", nameless.Body);
        Assert.Contains(">Guten Tag Muster Max (IT)</p>", nameless.Html);

        var none = new MailBrand("Contoso", "#0f766e", null, null, Salutation: MailDesign.SalutationNone);
        var plainNone = none with { Template = MailDesign.Plain };
        Assert.DoesNotContain("Max", Templates.Packet(For(new MailRecipient("Max", "Muster", "Max Muster")), de, none).Body);
        Assert.DoesNotContain("Max", Templates.Packet(For(new MailRecipient("Max", "Muster", "Max Muster")), de, plainNone).Html);
    }

    [Fact]
    public void A_single_review_item_reads_in_the_singular()
    {
        var de = Templates.Packet(Invitation, Cultures.Formatting("de", TimeZoneInfo.Utc));
        Assert.Equal("Zugriffsprüfung: Bitte prüfen Sie ein Prüfobjekt", de.Subject);
        Assert.Contains("Sie sind für das folgende Prüfobjekt verantwortlich", de.Body);
        var en = Templates.Packet(Invitation with { Kind = PacketMailKind.Reminder, Link = null }, Cultures.Formatting("en", TimeZoneInfo.Utc));
        Assert.Equal("Reminder: one review item is still open", en.Subject);
        Assert.DoesNotContain("(s)", en.Body);
        Assert.DoesNotContain("(e)", de.Body);
    }

    [Fact]
    public void The_fallback_mailbox_is_never_greeted_by_name()
    {
        var brand = new MailBrand("Contoso", "#0f766e", null, null);
        var mail = Templates.Packet(For(new MailRecipient("Max", "Muster", "Max Muster"), fallback: true) with { Groups = [] },
            Cultures.Formatting("de", TimeZoneInfo.Utc), brand);
        Assert.DoesNotContain("Max", mail.Body);
        Assert.DoesNotContain("Max", mail.Html);
    }

    [Fact]
    public void Closing_lines_follow_the_language_and_unused_logos_are_not_sent()
    {
        var brand = new MailBrand("Contoso", "#0f766e", null, new MailImage([1], "image/png"), Header: MailDesign.HeaderName,
            SignatureDe: "Freundliche Grüsse\nIhre Informatik", SignatureEn: "Kind regards\nIT");
        var german = Templates.Packet(Invitation, Cultures.Formatting("de", TimeZoneInfo.Utc), brand);
        var english = Templates.Packet(Invitation, Cultures.Formatting("en", TimeZoneInfo.Utc), brand);
        Assert.EndsWith("\n\nFreundliche Grüsse\nIhre Informatik", german.Body);
        Assert.Contains("Freundliche Grüsse&#xA;Ihre Informatik", german.Html);
        Assert.EndsWith("\n\nKind regards\nIT", english.Body);
        // The header shows only the name, so the logo is neither referenced nor attached.
        Assert.DoesNotContain("cid:", german.Html);
        Assert.Null(german.Logo);
    }

    [Fact]
    public void A_logo_without_dark_variant_keeps_a_light_frame_in_dark_mode()
    {
        var brand = new MailBrand("Contoso", "#0f766e", null, new MailImage([1], "image/png"));
        var mail = Templates.Packet(Invitation, Cultures.Formatting("en", TimeZoneInfo.Utc), brand);
        Assert.Contains("class=\"x-frame\"", mail.Html);
        Assert.DoesNotContain("x-ldk\"", mail.Html);
        Assert.Null(mail.DarkLogo);
        var dark = new MailTemplates(new Text()) { PreviewDark = true }.Packet(Invitation, Cultures.Formatting("en", TimeZoneInfo.Utc), brand);
        Assert.DoesNotContain("prefers-color-scheme", dark.Html);
        Assert.Contains(".x-card{background:#1d2024!important", dark.Html);
    }

    [Fact]
    public void Message_carries_both_logos_inline()
    {
        var message = new MailMessageText("s", "plain", "<p>html</p>", new MailImage([0x89, 0x50], "image/png"),
            new MailImage([0x89, 0x51], "image/png", MailBrand.DarkLogoId));
        var entity = SmtpTransport.Compose(message);
        var parts = entity is MimeKit.Multipart multipart ? Flatten(multipart).ToList() : [entity];
        Assert.Contains(parts, p => p.ContentId == "brand-logo");
        Assert.Contains(parts, p => p.ContentId == MailBrand.DarkLogoId);
    }

    [Theory]
    [InlineData("#0f766e", 0.45, "#7bb4af")]
    [InlineData("#000000", 0.5, "#808080")]
    public void Links_are_lightened_for_dark_mode(string color, double amount, string expected) =>
        Assert.Equal(expected, MailHtml.Lighten(color, amount));

    [Theory]
    [InlineData("#ffffff", "#182433")]
    [InlineData("#facc15", "#182433")]
    [InlineData("#0f766e", "#ffffff")]
    [InlineData("#1e3a8a", "#ffffff")]
    public void Button_text_stays_readable(string background, string expected) => Assert.Equal(expected, MailHtml.Foreground(background));

    private static IEnumerable<MimeKit.MimeEntity> Flatten(MimeKit.Multipart multipart) =>
        multipart.SelectMany(p => p is MimeKit.Multipart inner ? Flatten(inner) : [p]);
}
