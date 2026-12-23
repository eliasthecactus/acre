using Acre.Data;
using Acre.Localization;

namespace Acre.Notifications;

public enum PacketMailKind { Invitation, Update, Reminder }

public sealed record PacketMailGroup(string Name, string Source, bool Account = false);

/// <summary>Who a mail is addressed to, for the greeting: first and last name from the directory, else the display name.</summary>
public sealed record MailRecipient(string? GivenName, string? Surname, string? Name)
{
    internal static MailRecipient? Of(DirectoryObject? person) => person is null ? null : new(person.GivenName, person.Surname, person.Name);
}

/// <summary>How many fallback reviews share one routing reason (an encoded message).</summary>
public sealed record PacketMailReason(string Reason, int Count);

/// <summary>
/// What a packet mail says: one mail per recipient and schedule occurrence instead of one per group. <see cref="Count"/> is
/// how many groups this mail announces (or still waits for, in a reminder); <see cref="Open"/> is everything still open in
/// the packet, and <see cref="Accounts"/> how many of the announced ones are accounts. A fallback mail summarizes by <see cref="Reasons"/> and links to the administration instead of a token,
/// or to nothing without a <see cref="BaseUrl"/>.
/// </summary>
public sealed record PacketMailContent(PacketMailKind Kind, bool Fallback, int Count, int Open, IReadOnlyList<PacketMailGroup> Groups,
    DateTimeOffset? Deadline, int ResponseDays, string? Link, IReadOnlyList<PacketMailReason> Reasons, string? BaseUrl,
    MailRecipient? Recipient = null, int Accounts = 0)
{
    public const int ListLimit = 25;
}

/// <summary>A participant's decision about a pending job, made with the write lock held.</summary>
/// <summary>One group in a change summary, with its member changes since the last summary.</summary>
public sealed record ChangeMailGroup(string Name, string Source, string? Description, IReadOnlyList<ChangeMailLine> Lines);
public sealed record ChangeMailLine(ChangeKind Kind, string Member);

/// <summary>What a change summary job lists; the change ids are read again when the mail is sent.</summary>
public sealed record ChangeMailPayload(string To, bool Fallback, long[] Ids, int Total)
{
    /// <summary>The changes listed in one mail; a mail for more names only how many were left out.</summary>
    public const int ListLimit = 200;
}

public abstract record Preparation
{
    public sealed record Send(string To, string Language, PacketMailContent Content, string? Payload = null) : Preparation;
    public sealed record Cancel : Preparation;
    public sealed record Postpone(DateTimeOffset Until) : Preparation;
    public sealed record Fail(Msg Error) : Preparation;
}

/// <summary>
/// A module that owns the state behind some outbox jobs. Notifications handles transport, retries and status;
/// the participant decides whether a job is still wanted and what happens when SMTP accepts or rejects it.
/// </summary>
public interface IOutboxParticipant
{
    bool Handles(JobKind kind);
    /// <summary>Runs before the write lock: slow lookups (such as live directory checks) belong here.</summary>
    Task WarmAsync(OutboxJob job, CancellationToken ct);
    Task<Preparation> PrepareAsync(OutboxJob job, Settings settings, CancellationToken ct);
    Task AcceptedAsync(OutboxJob job, DateTimeOffset at, CancellationToken ct);
    /// <summary>Returns true when the participant handled a definitive recipient rejection (for example by rerouting).</summary>
    Task<bool> RecipientRejectedAsync(OutboxJob job, Settings settings, CancellationToken ct);
    Task FailedAsync(OutboxJob job, CancellationToken ct);
    /// <summary>An administrator retries a failed job: restores what failing erased. False when the mail is no longer wanted.</summary>
    Task<bool> RenewAsync(OutboxJob job, CancellationToken ct);
}

/// <summary>Email templates in the recipient's language: a plain-text body plus an HTML alternative in the organization's branding.</summary>
public sealed class MailTemplates(Text text)
{
    public MailMessageText Packet(PacketMailContent mail, Formatting f, MailBrand? brand = null)
    {
        brand ??= MailBrand.Default;
        return mail.Fallback ? Fallback(mail, f, brand) : Owner(mail, f, brand);
    }

    private MailMessageText Owner(PacketMailContent mail, Formatting f, MailBrand brand)
    {
        var (subjectKey, introKey) = mail.Kind switch
        {
            PacketMailKind.Update => ("mail.packet.update-subject", "mail.packet.update-intro"),
            PacketMailKind.Reminder => ("mail.packet.reminder-subject", "mail.packet.reminder-intro"),
            _ => ("mail.packet.subject", "mail.packet.intro")
        };
        // Accounts are asked about differently. In a mail with both, only the first mail and the instructions differ.
        var onlyAccounts = mail.Accounts > 0 && mail.Accounts == mail.Count;
        var mixed = mail.Accounts > 0 && !onlyAccounts;
        if (onlyAccounts)
            (subjectKey, introKey) = (subjectKey + ".accounts", introKey + ".accounts");
        else if (mixed && mail.Kind == PacketMailKind.Invitation)
            introKey += ".mixed";
        var subject = Truncate(text.Count(f, subjectKey, mail.Count, mail.Count, brand.Name));
        var intro = text.Count(f, introKey, mail.Kind == PacketMailKind.Update ? mail.Open : mail.Count, mail.Count, mail.Open);
        var privacy = text.Format(f, "mail.review.privacy", brand.Name);
        var greeting = Greeting(brand, f, mail.Recipient);
        var lines = Opening(greeting, intro);
        var html = Html(brand, f, greeting);
        html.Heading(subject);
        html.Paragraph(intro);

        void Section(string? heading, bool accounts, int total)
        {
            if (total == 0)
                return;
            if (heading is not null)
            {
                lines.Add(text.Format(f, heading));
                html.Paragraph(text.Format(f, heading));
            }
            var items = mail.Groups.Where(g => g.Account == accounts).Take(PacketMailContent.ListLimit)
                .Select(g => text.Format(f, "mail.packet.group", g.Name, g.Source)).ToList();
            if (total > items.Count)
                items.Add(text.Format(f, "mail.digest.more", total - items.Count));
            lines.AddRange(items.Select(g => "- " + g));
            lines.Add("");
            html.Facts(items);
        }
        Section(mixed ? "mail.packet.section-groups" : null, false, mail.Count - mail.Accounts);
        Section(mixed ? "mail.packet.section-accounts" : null, true, mail.Accounts);

        var window = mail.Deadline is { } deadline
            ? text.Format(f, "mail.review.deadline", deadline)
            : text.Count(f, "mail.packet.window", mail.ResponseDays, mail.ResponseDays);
        lines.Add(window);
        html.Paragraph(window);
        var how = text.Format(f, onlyAccounts ? "mail.packet.how.accounts" : mixed ? "mail.packet.how.mixed" : "mail.packet.how");
        lines.Add(how);
        lines.Add("");
        html.Paragraph(how);
        if (mail.Link is { } link)
        {
            lines.Add(text.Format(f, "mail.review.link"));
            lines.Add(link);
            lines.Add("");
            lines.Add(text.Format(f, "mail.review.forwarding"));
            html.Button(text.Format(f, "mail.packet.button"), link);
            html.Small(text.Format(f, "mail.review.link") + " " + link);
            html.Small(text.Format(f, "mail.review.forwarding"));
        }
        else
        {
            lines.Add(text.Format(f, "mail.packet.reminder-link"));
            html.Paragraph(text.Format(f, "mail.packet.reminder-link"));
        }
        lines.Add(privacy);
        return Finish(subject, lines, html, privacy, f, brand);
    }

    private MailMessageText Fallback(PacketMailContent mail, Formatting f, MailBrand brand)
    {
        var subject = Truncate(text.Count(f, "mail.fallback.subject", mail.Open, mail.Open, brand.Name));
        var intro = text.Count(f, mail.Kind == PacketMailKind.Update ? "mail.fallback.update-intro" : "mail.fallback.intro", mail.Open, mail.Open, mail.Count);
        var greeting = Greeting(brand, f, null);
        var lines = Opening(greeting, intro);
        var html = Html(brand, f, greeting);
        html.Heading(subject);
        html.Paragraph(intro);
        var reasons = mail.Reasons.Select(r => text.Format(f, "mail.fallback.reason", ReasonLabel(f, r.Reason), r.Count)).ToList();
        lines.AddRange(reasons.Select(r => "- " + r));
        lines.Add("");
        html.Facts(reasons);
        var next = text.Format(f, "mail.fallback.next");
        lines.Add(next);
        html.Paragraph(next);
        if (mail.BaseUrl is not { } baseUrl)
            return Finish(subject, lines, html, null, f, brand);
        (string Key, string Path)[] targets =
        [
            ("mail.fallback.link-unowned", "/Admin/Groups?unowned=true"),
            ("mail.fallback.link-owners", "/Admin/Owners?problems=true"),
            ("mail.fallback.link-reviews", "/Admin/Reviews?status=fallback")
        ];
        var items = new List<(string Text, string Url)>();
        foreach (var (key, path) in targets)
        {
            var label = text.Format(f, key);
            lines.Add("- " + label + ": " + baseUrl + path);
            items.Add((label, baseUrl + path));
        }
        lines.Add("");
        html.Links(items);
        html.Button(text.Format(f, "mail.fallback.button"), baseUrl + "/Admin/Reviews?status=fallback");
        var signIn = text.Format(f, "mail.fallback.sign-in");
        lines.Add(signIn);
        html.Small(signIn);
        return Finish(subject, lines, html, null, f, brand);
    }

    /// <summary>A short label for a routing reason; reasons from older releases fall back to their full text.</summary>
    private string ReasonLabel(Formatting f, string reason)
    {
        if (Msg.TryDecode(reason, out var message) && message!.Key.StartsWith("route.", StringComparison.Ordinal) &&
            text.Has("mail.fallback." + message.Key))
            return text.Format(f, "mail.fallback." + message.Key);
        return text.Render(f, reason);
    }

    /// <summary>The alerts for the fallback mailbox, without links when there is no base URL.</summary>
    public MailMessageText Digest(IReadOnlyList<Alert> alerts, string? baseUrl, Formatting f, MailBrand? brand = null)
    {
        brand ??= MailBrand.Default;
        var intro = text.Count(f, "mail.digest.intro", alerts.Count, alerts.Count, brand.Name);
        var greeting = Greeting(brand, f, null);
        var lines = Opening(greeting, intro);
        var html = Html(brand, f, greeting);
        html.Paragraph(intro);
        var items = new List<(string Text, string Url)>();
        foreach (var alert in alerts.Take(AlertService.DigestLimit))
        {
            var message = text.Render(f, alert.Message);
            var path = alert.Link is { } link && link.StartsWith("/Admin/", StringComparison.Ordinal) ? link : "/Admin";
            lines.Add("- " + message);
            if (baseUrl is not null)
                lines.Add("  " + baseUrl + path);
            items.Add((message, baseUrl + path));
        }
        if (baseUrl is null)
            html.Facts(items.Select(i => i.Text));
        else
            html.Links(items);
        if (alerts.Count > AlertService.DigestLimit)
        {
            var more = text.Format(f, "mail.digest.more", alerts.Count - AlertService.DigestLimit);
            lines.Add(more);
            html.Small(more);
        }
        lines.Add("");
        if (baseUrl is not null)
        {
            lines.Add(text.Format(f, "mail.digest.dashboard"));
            lines.Add(baseUrl + "/Admin/Operations");
            html.Button(text.Format(f, "mail.digest.button"), baseUrl + "/Admin/Operations");
        }
        var subject = alerts.Count == 1
            ? text.Format(f, "mail.digest.subject-one", text.Render(f, alerts[0].Message), brand.Name)
            : text.Format(f, "mail.digest.subject", alerts.Count, brand.Name);
        subject = Truncate(subject);
        return Finish(subject, lines, html, null, f, brand);
    }

    /// <summary>The summary of membership changes for one owner, or for the fallback mailbox when groups have no usable owner.</summary>
    public MailMessageText Changes(IReadOnlyList<ChangeMailGroup> groups, bool fallback, int total, string? baseUrl, Formatting f, MailBrand? brand = null,
        MailRecipient? recipient = null)
    {
        brand ??= MailBrand.Default;
        var subject = Truncate(text.Count(f, fallback ? "mail.changes.fallback-subject" : "mail.changes.subject", groups.Count, groups.Count, brand.Name));
        var intro = text.Format(f, fallback ? "mail.changes.fallback-intro" : "mail.changes.intro", groups.Count, total);
        var greeting = Greeting(brand, f, fallback ? null : recipient);
        var lines = Opening(greeting, intro);
        var html = Html(brand, f, greeting);
        html.Heading(subject);
        html.Paragraph(intro);
        var listed = 0;
        foreach (var group in groups)
        {
            var title = text.Format(f, "mail.packet.group", group.Name, group.Source);
            lines.Add(title);
            html.Paragraph(title);
            if (group.Description is { } description)
            {
                foreach (var line in description.Split('\n'))
                    lines.Add("  " + line);
                html.Small(description);
            }
            var entries = group.Lines.Select(l => text.Format(f, "mail.changes." + l.Kind, l.Member)).ToList();
            listed += entries.Count;
            lines.AddRange(entries.Select(e => "- " + e));
            lines.Add("");
            html.Facts(entries);
        }
        if (total > listed)
        {
            var more = text.Format(f, "mail.changes.more", total - listed);
            lines.Add(more);
            lines.Add("");
            html.Small(more);
        }
        if (fallback && baseUrl is not null)
        {
            var url = baseUrl + "/Admin/Operations?tab=changes";
            lines.Add(text.Format(f, "mail.changes.history"));
            lines.Add(url);
            html.Button(text.Format(f, "mail.changes.button"), url);
        }
        else if (!fallback)
        {
            var hint = text.Format(f, "mail.changes.hint");
            lines.Add(hint);
            html.Paragraph(hint);
        }
        return Finish(subject, lines, html, null, f, brand);
    }

    public MailMessageText SmtpTest(Formatting f, MailBrand? brand = null)
    {
        brand ??= MailBrand.Default;
        var subject = text.Format(f, "mail.test.subject", brand.Name);
        var body = text.Format(f, "mail.test.body", brand.Name);
        var greeting = Greeting(brand, f, null);
        var html = Html(brand, f, greeting);
        html.Heading(subject);
        html.Paragraph(body);
        return Finish(subject, Opening(greeting, body), html, null, f, brand);
    }

    private MailHtml Html(MailBrand brand, Formatting f, string? greeting) => new(brand, f.Language, greeting, text.Format(f, "mail.closing"));

    /// <summary>
    /// "Guten Tag Max Muster" (formal) or "Hallo Max" (informal) when the recipient's name is known. Without a name, or for
    /// shared mailboxes, only the plain template greets, without a name.
    /// </summary>
    internal string? Greeting(MailBrand brand, Formatting f, MailRecipient? recipient)
    {
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var given = Clean(recipient?.GivenName);
        if (brand.Salutation == MailDesign.SalutationInformal && given is not null)
            return text.Format(f, "mail.greeting.informal", given);
        // Without a first name (not in the directory, or not synchronized yet) the informal greeting falls back to the
        // formal one with the display name, so the owner is still addressed by name.
        if (brand.Salutation is MailDesign.SalutationFormal or MailDesign.SalutationInformal &&
            (given is not null && Clean(recipient?.Surname) is { } surname ? given + " " + surname : Clean(recipient?.Name)) is { } name)
            return text.Format(f, "mail.greeting.formal", name);
        return brand.Template == MailDesign.Plain ? text.Format(f, "mail.greeting") : null;
    }

    private static List<string> Opening(string? greeting, string intro) => greeting is null ? [intro, ""] : [greeting, "", intro, ""];

    /// <summary>The message with the closing lines in both parts and only the logos the HTML shows.</summary>
    private MailMessageText Finish(string subject, List<string> lines, MailHtml html, string? note, Formatting f, MailBrand brand)
    {
        if (brand.Signature(f.Language) is { } signature)
        {
            while (lines.Count > 0 && lines[^1].Length == 0)
                lines.RemoveAt(lines.Count - 1);
            lines.Add("");
            lines.Add(signature);
        }
        var rendered = html.Render(subject, note, Support(f, brand), PreviewDark);
        return new MailMessageText(subject, string.Join('\n', lines), rendered, html.UsedLogo, html.UsedDarkLogo);
    }

    /// <summary>Set only for the settings preview: renders the dark design unconditionally.</summary>
    internal bool PreviewDark { get; init; }

    private string? Support(Formatting f, MailBrand brand) =>
        brand.SupportEmail is { } support ? text.Format(f, "mail.support", support) : null;

    private static string Truncate(string subject) => subject.Length <= 140 ? subject : subject[..139] + "…";
}
