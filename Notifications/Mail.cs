using Acre.Data;
using Acre.Localization;

namespace Acre.Notifications;

/// <summary>What a review invitation or reminder says. Built by the Reviews module, rendered here.</summary>
public sealed record ReviewMailContent(
    bool Reminder, string GroupName, string SourceName, int DirectMembers, int EffectiveMembers,
    DateTimeOffset CapturedAt, DateTimeOffset? Deadline, int ResponseDays, string? FallbackReason, string? Link);

/// <summary>A participant's decision about a pending job, made with the write lock held.</summary>
public abstract record Preparation
{
    public sealed record Send(string To, string Language, ReviewMailContent Content) : Preparation;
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
    public MailMessageText Review(ReviewMailContent mail, Formatting f, MailBrand? brand = null)
    {
        brand ??= MailBrand.Default;
        var facts = new List<string>
        {
            text.Format(f, "mail.review.group", mail.GroupName),
            text.Format(f, "mail.review.source", mail.SourceName),
            text.Format(f, "mail.review.counts", mail.DirectMembers, mail.EffectiveMembers),
            text.Format(f, "mail.review.snapshot", mail.CapturedAt)
        };
        if (mail.FallbackReason is not null)
            facts.Add(text.Format(f, "mail.review.fallback", text.Render(f, mail.FallbackReason)));
        facts.Add(mail.Deadline is { } deadline
            ? text.Format(f, "mail.review.deadline", deadline)
            : text.Format(f, "mail.review.window", mail.ResponseDays));
        var intro = text.Format(f, mail.Reminder ? "mail.review.reminder-intro" : "mail.review.intro");
        var privacy = text.Format(f, "mail.review.privacy", brand.Name);

        var lines = new List<string> { intro, "" };
        lines.AddRange(facts);
        lines.Add("");
        var html = new MailHtml(brand, f.Language);
        html.Heading(mail.GroupName);
        html.Paragraph(intro);
        html.Facts(facts);
        if (mail.Link is { } link)
        {
            lines.Add(text.Format(f, "mail.review.link"));
            lines.Add(link);
            lines.Add("");
            lines.Add(text.Format(f, "mail.review.forwarding"));
            html.Button(text.Format(f, "mail.review.button"), link);
            html.Small(text.Format(f, "mail.review.link") + " " + link);
            html.Small(text.Format(f, "mail.review.forwarding"));
        }
        else
        {
            lines.Add(text.Format(f, "mail.review.reminder-link"));
            html.Paragraph(text.Format(f, "mail.review.reminder-link"));
        }
        lines.Add(privacy);
        var subject = text.Format(f, mail.Reminder ? "mail.review.reminder-subject" : "mail.review.subject", mail.GroupName);
        return new MailMessageText(subject, string.Join('\n', lines), html.Render(subject, privacy, Support(f, brand)), brand.Logo);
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
