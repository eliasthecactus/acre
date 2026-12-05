using Acre.Data;
using Acre.Localization;

namespace Acre.Notifications;

public enum PacketMailKind { Invitation, Update, Reminder }

public sealed record PacketMailGroup(string Name, string Source);

/// <summary>How many fallback reviews share one routing reason (an encoded message).</summary>
public sealed record PacketMailReason(string Reason, int Count);

/// <summary>
/// What a packet mail says: one mail per recipient and schedule occurrence instead of one per group. <see cref="Count"/> is
/// how many groups this mail announces (or still waits for, in a reminder); <see cref="Open"/> is everything still open in
/// the packet. A fallback mail summarizes by <see cref="Reasons"/> and links to the administration instead of a token.
/// </summary>
public sealed record PacketMailContent(PacketMailKind Kind, bool Fallback, int Count, int Open, IReadOnlyList<PacketMailGroup> Groups,
    DateTimeOffset? Deadline, int ResponseDays, string? Link, IReadOnlyList<PacketMailReason> Reasons, string BaseUrl)
{
    public const int ListLimit = 25;
}

/// <summary>A participant's decision about a pending job, made with the write lock held.</summary>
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
        var subject = Truncate(text.Format(f, subjectKey, mail.Count, brand.Name));
        var intro = text.Format(f, introKey, mail.Count, mail.Open);
        var privacy = text.Format(f, "mail.review.privacy", brand.Name);
        var lines = new List<string> { intro, "" };
        var html = new MailHtml(brand, f.Language);
        html.Heading(subject);
        html.Paragraph(intro);

        var groups = mail.Groups.Take(PacketMailContent.ListLimit).Select(g => text.Format(f, "mail.packet.group", g.Name, g.Source)).ToList();
        if (mail.Count > groups.Count)
            groups.Add(text.Format(f, "mail.digest.more", mail.Count - groups.Count));
        lines.AddRange(groups.Select(g => "- " + g));
        lines.Add("");
        html.Facts(groups);

        var window = mail.Deadline is { } deadline
            ? text.Format(f, "mail.review.deadline", deadline)
            : text.Format(f, "mail.packet.window", mail.ResponseDays);
        lines.Add(window);
        html.Paragraph(window);
        var how = text.Format(f, "mail.packet.how");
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
        return new MailMessageText(subject, string.Join('\n', lines), html.Render(subject, privacy, Support(f, brand)), brand.Logo);
    }

    private MailMessageText Fallback(PacketMailContent mail, Formatting f, MailBrand brand)
    {
        var subject = Truncate(text.Format(f, "mail.fallback.subject", mail.Open, brand.Name));
        var intro = text.Format(f, mail.Kind == PacketMailKind.Update ? "mail.fallback.update-intro" : "mail.fallback.intro", mail.Open, mail.Count);
        var lines = new List<string> { intro, "" };
        var html = new MailHtml(brand, f.Language);
        html.Heading(subject);
        html.Paragraph(intro);
        var reasons = mail.Reasons.Select(r => text.Format(f, "mail.fallback.reason", ReasonLabel(f, r.Reason), r.Count)).ToList();
        lines.AddRange(reasons.Select(r => "- " + r));
        lines.Add("");
        html.Facts(reasons);
        var next = text.Format(f, "mail.fallback.next");
        lines.Add(next);
        html.Paragraph(next);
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
            lines.Add("- " + label + ": " + mail.BaseUrl + path);
            items.Add((label, mail.BaseUrl + path));
        }
        lines.Add("");
        html.Links(items);
        html.Button(text.Format(f, "mail.fallback.button"), mail.BaseUrl + "/Admin/Reviews?status=fallback");
        var signIn = text.Format(f, "mail.fallback.sign-in");
        lines.Add(signIn);
        html.Small(signIn);
        return new MailMessageText(subject, string.Join('\n', lines), html.Render(subject, null, Support(f, brand)), brand.Logo);
    }

    /// <summary>A short label for a routing reason; reasons from older releases fall back to their full text.</summary>
    private string ReasonLabel(Formatting f, string reason)
    {
        if (Msg.TryDecode(reason, out var message) && message!.Key.StartsWith("route.", StringComparison.Ordinal) &&
            text.Has("mail.fallback." + message.Key))
            return text.Format(f, "mail.fallback." + message.Key);
        return text.Render(f, reason);
    }

    public MailMessageText Digest(IReadOnlyList<Alert> alerts, string baseUrl, Formatting f, MailBrand? brand = null)
    {
        brand ??= MailBrand.Default;
        var intro = text.Format(f, "mail.digest.intro", alerts.Count, brand.Name);
        var lines = new List<string> { intro, "" };
        var html = new MailHtml(brand, f.Language);
        html.Paragraph(intro);
        var items = new List<(string Text, string Url)>();
        foreach (var alert in alerts.Take(AlertService.DigestLimit))
        {
            var message = text.Render(f, alert.Message);
            var path = alert.Link is { } link && link.StartsWith("/Admin/", StringComparison.Ordinal) ? link : "/Admin";
            lines.Add("- " + message);
            lines.Add("  " + baseUrl + path);
            items.Add((message, baseUrl + path));
        }
        html.Links(items);
        if (alerts.Count > AlertService.DigestLimit)
        {
            var more = text.Format(f, "mail.digest.more", alerts.Count - AlertService.DigestLimit);
            lines.Add(more);
            html.Small(more);
        }
        lines.Add("");
        lines.Add(text.Format(f, "mail.digest.dashboard"));
        lines.Add(baseUrl + "/Admin/Operations");
        html.Button(text.Format(f, "mail.digest.button"), baseUrl + "/Admin/Operations");
        var subject = alerts.Count == 1
            ? text.Format(f, "mail.digest.subject-one", text.Render(f, alerts[0].Message), brand.Name)
            : text.Format(f, "mail.digest.subject", alerts.Count, brand.Name);
        subject = Truncate(subject);
        return new MailMessageText(subject, string.Join('\n', lines), html.Render(subject, null, Support(f, brand)), brand.Logo);
    }

    public MailMessageText SmtpTest(Formatting f, MailBrand? brand = null)
    {
        brand ??= MailBrand.Default;
        var subject = text.Format(f, "mail.test.subject", brand.Name);
        var body = text.Format(f, "mail.test.body", brand.Name);
        var html = new MailHtml(brand, f.Language);
        html.Heading(subject);
        html.Paragraph(body);
        return new MailMessageText(subject, body, html.Render(subject, null, Support(f, brand)), brand.Logo);
    }

    private string? Support(Formatting f, MailBrand brand) =>
        brand.SupportEmail is { } support ? text.Format(f, "mail.support", support) : null;

    private static string Truncate(string subject) => subject.Length <= 140 ? subject : subject[..139] + "…";
}
