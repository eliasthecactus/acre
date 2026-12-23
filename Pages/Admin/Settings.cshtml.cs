using System.ComponentModel.DataAnnotations;
using Acre.Administration;
using Acre.Certificates;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Notifications;
using Acre.Organization;
using Acre.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;

namespace Acre.Pages.Admin;

[Requires(ConsoleRole.Admin)]
public sealed class SettingsModel(AcreDb db, AdministrationService administration, OrganizationService organization,
    SmtpSettings smtpSettings, Branding branding, CertificateService certificates, MailControl mailControl,
    Acre.Reviews.ScheduleForecast forecasts) : AdminPage
{
    public static readonly IReadOnlyList<(string Key, string Icon)> Tabs =
        [("general", "building"), ("schedule", "calendar"), ("email", "mail"), ("mails", "mail-cog"), ("branding", "palette"), ("certificate", "certificate"), ("trust", "shield-lock"), ("access", "lock"), ("administrators", "users"), ("sign-in", "key"), ("exports", "table-export")];
    /// <summary>Tabs with a page of their own.</summary>
    public static readonly IReadOnlyDictionary<string, string> TabPages = new Dictionary<string, string> { ["certificate"] = "Certificate", ["trust"] = "Trust", ["access"] = "Access", ["administrators"] = "Administrators", ["sign-in"] = "SignIn", ["exports"] = "Exports" };

    private string tab = "general";

    [BindProperty(SupportsGet = true)]
    public string Tab { get => tab; set => tab = Tabs.Any(t => t.Key == value) ? value : "general"; }

    public BrandForm Appearance { get; private set; } = null!;
    public DefaultsForm Defaults { get; private set; } = null!;
    public ScheduleInput Schedule { get; private set; } = null!;
    /// <summary>What the schedule in the form leads to; only on its tab.</summary>
    public SchedulePreview? Preview { get; private set; }
    public ChangePolicy ChangePolicy { get; private set; }
    public TimeOnly?[] ChangeTimes { get; private set; } = [null, null];
    public MailInput Smtp { get; private set; } = null!;
    public ExchangeForm Exchange { get; private set; } = null!;
    public bool ExchangeSecretStored { get; private set; }
    /// <summary>The way of sending in use.</summary>
    public MailRoute MailRoute { get; private set; }
    /// <summary>The way of sending whose settings show first: the one just submitted, else the one in use.</summary>
    public MailRoute ShownRoute { get; private set; }
    /// <summary>SMTP with a password at Microsoft 365, which Microsoft is switching off.</summary>
    public bool PasswordRetiring { get; private set; }
    private MailRoute? submittedRoute;
    public bool RelayCredentialsConfigured { get; private set; }
    public DateTimeOffset? SmtpTestedAt { get; private set; }
    public string? SmtpTestError { get; private set; }
    public MailTestForm MailTest { get; private set; } = null!;
    public MailDesignForm MailDesign { get; private set; } = null!;
    /// <summary>Whether mails can show a logo: a PNG or JPEG mail logo, page logo or icon.</summary>
    public bool MailLogoAvailable { get; private set; }
    public bool MailConfigured { get; private set; }
    public int MailDailyLimit { get; private set; }
    public bool MailPaused { get; private set; }
    public ViewDataDictionary ScheduleViewData => new(ViewData) { TemplateInfo = { HtmlFieldPrefix = nameof(Schedule) } };

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) =>
        TabPages.TryGetValue(Tab, out var own) ? RedirectToPage(own) : await ShowAsync(ct);

    public Task<IActionResult> OnPostDefaultsAsync(DefaultsForm defaults, CancellationToken ct) =>
        SaveAsync(async () =>
        {
            if (!await administration.SaveDefaultsAsync(new DefaultsInput(defaults.FallbackEmail, defaults.BaseUrl,
                    defaults.SnapshotHours, defaults.RetentionDays, defaults.Language, defaults.FallbackLinks), Actor, ct))
                return "notice.no-changes";
            // A new public host needs a matching certificate (Acre's own) or raises an alert (an uploaded one).
            await certificates.MaintainAsync(ct);
            return "notice.defaults-saved";
        }, ct);

    /// <summary>Asked for while the schedule is edited: its next dates and what saving would start. Saves nothing.</summary>
    public async Task<IActionResult> OnPostSchedulePreviewAsync(ScheduleInput schedule, int? confirmStarts, CancellationToken ct)
    {
        ModelState.Clear();
        return Partial("_SchedulePreview", await SchedulePreview.ForAsync(forecasts, schedule, null, null, confirmStarts, ct));
    }

    public async Task<IActionResult> OnPostScheduleAsync(ScheduleInput schedule, int? confirmStarts, CancellationToken ct)
    {
        if (!schedule.TryRule(out var rule, out var error))
            Error(error!);
        Preview = await SchedulePreview.ForAsync(forecasts, schedule, null, null, confirmStarts, ct);
        if (Preview.NeedsConsent)
            Error("err.schedule-starts", Preview.Forecast!.Starts);
        if (!ModelState.IsValid)
            return await ShowAsync(ct, schedule);
        return await SaveAsync(async () => await organization.SetGlobalScheduleAsync(rule!, Actor, ct) ? "notice.schedule-saved" : "notice.no-changes", ct);
    }

    public Task<IActionResult> OnPostChangesAsync(ChangePolicy changePolicy, TimeOnly? changeTime1, TimeOnly? changeTime2, CancellationToken ct)
    {
        var times = new[] { changeTime1, changeTime2 }.OfType<TimeOnly>().ToArray();
        return SaveAsync(async () => await organization.SetGlobalChangesAsync(changePolicy, ChangeMail.Write(times), Actor, ct)
            ? "notice.changes-saved" : "notice.no-changes", ct);
    }

    public Task<IActionResult> OnPostExchangeAsync(ExchangeForm exchange, CancellationToken ct)
    {
        submittedRoute = MailRoute.ExchangeOnline;
        return SaveAsync(async () => await smtpSettings.SaveExchangeAsync(new ExchangeInput(exchange.TenantId, exchange.ClientId, exchange.CertificatePath,
            exchange.Secret, exchange.Mailbox), Actor, ct) ? "notice.smtp-saved" : "notice.no-changes", ct);
    }

    public Task<IActionResult> OnPostSmtpAsync(MailInput smtp, CancellationToken ct)
    {
        submittedRoute = MailRoute.Smtp;
        return SaveAsync(async () => await smtpSettings.SaveAsync(new SmtpInput(smtp.Host, smtp.Port, smtp.Security, smtp.Sender, smtp.SenderName, smtp.User,
            smtp.Password, smtp.ClearCredentials), Actor, ct) ? "notice.smtp-saved" : "notice.no-changes", ct);
    }

    public Task<IActionResult> OnPostMailLimitAsync(int mailDailyLimit, CancellationToken ct) =>
        SaveAsync(async () => { await mailControl.SetLimitAsync(mailDailyLimit, Actor, ct); return "notice.mail-limit"; }, ct);

    public Task<IActionResult> OnPostBrandingAsync(BrandForm appearance, CancellationToken ct) =>
        SaveAsync(async () => await branding.SaveAsync(new BrandInput(appearance.Name, appearance.Color, appearance.Base, appearance.Font,
            appearance.Radius, appearance.SupportEmail), Actor, ct) ? "notice.branding-saved" : "notice.no-changes", ct);

    public Task<IActionResult> OnPostMailDesignAsync(MailDesignForm mailDesign, CancellationToken ct) =>
        SaveAsync(async () => await branding.SaveMailAsync(new MailDesignInput(mailDesign.Template, mailDesign.Header,
            mailDesign.SignatureDe, mailDesign.SignatureEn, mailDesign.Salutation), Actor, ct) ? "notice.mail-design-saved" : "notice.no-changes", ct);

    /// <summary>A sample review mail for the preview frame. It may only be framed by Acre and can neither run script nor load anything.</summary>
    public async Task<IActionResult> OnGetMailPreviewAsync(string? template, string? header, string? salutation, string? scheme, string? language,
        CancellationToken ct)
    {
        var html = await smtpSettings.PreviewAsync(template, header, salutation, scheme == "dark", language ?? Ui.Language, ct);
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; img-src data:; style-src 'unsafe-inline'; frame-ancestors 'self'; sandbox";
        return Content(html, "text/html; charset=utf-8");
    }

    public Task<IActionResult> OnPostUploadAsync(string kind, IFormFile? file, CancellationToken ct) =>
        SaveAsync(async () =>
        {
            await branding.UploadAsync(kind, file, Actor, ct);
            return "notice.image-saved";
        }, ct);

    public Task<IActionResult> OnPostRemoveImageAsync(string kind, CancellationToken ct) =>
        SaveAsync(async () => await branding.RemoveAsync(kind, Actor, ct) ? "notice.image-removed" : "notice.no-changes", ct);

    public async Task<IActionResult> OnPostTestSmtpAsync(MailTestForm mailTest, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync(ct);
        try
        {
            var (outcome, problem, recipient) = await smtpSettings.SendAsync(mailTest.Kind, mailTest.Recipient, mailTest.Language, Actor, ct);
            if (outcome == SmtpSettings.TestOutcome.Changed)
                Warn("notice.smtp-test-changed");
            else if (problem is not null)
                Warn("notice.smtp-send-failed", recipient, problem);
            else
                Tell(mailTest.Kind == SmtpSettings.SampleKind.Test ? "notice.smtp-test-sent" : "notice.smtp-sample-sent", recipient);
            return RedirectToPage(new { tab = Tab });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
    }

    private async Task<IActionResult> SaveAsync(Func<Task<string>> save, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return await ShowAsync(ct);
        try
        {
            Tell(await save());
            return RedirectToPage(new { tab = Tab });
        }
        catch (UserError error)
        {
            Error(error);
            return await ShowAsync(ct);
        }
    }

    private async Task<IActionResult> ShowAsync(CancellationToken ct, ScheduleInput? posted = null)
    {
        var settings = await db.Settings.AsNoTracking().SingleAsync(ct);
        Defaults = new DefaultsForm
        {
            FallbackEmail = settings.FallbackEmail, BaseUrl = settings.BaseUrl, SnapshotHours = settings.SnapshotHours,
            RetentionDays = settings.RetentionDays, Language = settings.Language, FallbackLinks = settings.FallbackLinks
        };
        Schedule = posted ?? ScheduleInput.From(ScheduleRule.Read(settings.ScheduleJson));
        if (Tab == "schedule")
            Preview ??= await SchedulePreview.ForAsync(forecasts, Schedule, null, null, null, ct);
        ChangePolicy = settings.ChangePolicy;
        var changeTimes = ChangeMail.Parse(settings.ChangeMailTimes) ?? ChangeMail.Parse(ChangeMail.DefaultTimes)!;
        ChangeTimes = [changeTimes[0], changeTimes.Length > 1 ? changeTimes[1] : null];
        Appearance = new BrandForm
        {
            Name = settings.BrandName, Color = settings.BrandColor, Base = settings.BrandBase, Font = settings.BrandFont,
            Radius = settings.BrandRadius, SupportEmail = settings.SupportEmail
        };
        Smtp = new MailInput { Host = settings.SmtpHost, Port = settings.SmtpPort, Security = settings.SmtpSecurity, Sender = settings.SmtpSender,
            SenderName = settings.SmtpSenderName };
        RelayCredentialsConfigured = settings.SmtpUser is not null && settings.SmtpSecret is not null;
        SmtpTestedAt = settings.SmtpTestedAt;
        MailDailyLimit = settings.MailDailyLimit;
        MailPaused = settings.MailPaused || HttpContext.RequestServices.GetRequiredService<MailPolicy>().ForcedPause;
        MailConfigured = settings.MailConfigured;
        MailRoute = settings.MailRoute;
        ShownRoute = submittedRoute ?? settings.MailRoute;
        Exchange = new ExchangeForm { TenantId = settings.ExchangeTenantId, ClientId = settings.ExchangeClientId,
            CertificatePath = settings.ExchangeCertificatePath, Mailbox = settings.ExchangeMailbox };
        ExchangeSecretStored = settings.ExchangeSecret is not null;
        PasswordRetiring = settings.MailRoute == MailRoute.Smtp && settings.SmtpUser is not null &&
            settings.SmtpHost?.EndsWith(".office365.com", StringComparison.OrdinalIgnoreCase) == true;
        MailTest = new MailTestForm { Recipient = settings.FallbackEmail, Language = Ui.Language };
        MailDesign = new MailDesignForm
        {
            Template = settings.MailTemplate, Header = settings.MailHeader, Salutation = settings.MailSalutation, SignatureDe = settings.MailSignatureDe, SignatureEn = settings.MailSignatureEn
        };
        MailLogoAvailable = (await MailBrand.LoadAsync(db, settings, ct)).Logo is not null;
        SmtpTestError = await db.Alerts.AsNoTracking().Where(a => a.Key == AlertService.SmtpTest && a.ClearedAt == null)
            .Select(a => a.Message).SingleOrDefaultAsync(ct);
        return Page();
    }

    public sealed class DefaultsForm
    {
        [Required(ErrorMessage = "val.required"), StringLength(320, ErrorMessage = "val.length"), Display(Name = "field.fallback-email")] public string? FallbackEmail { get; set; }
        public bool FallbackLinks { get; set; }
        [Required(ErrorMessage = "val.required"), StringLength(2048, ErrorMessage = "val.length"), Display(Name = "field.base-url")] public string? BaseUrl { get; set; }
        [Range(1, 8760, ErrorMessage = "val.range"), Display(Name = "field.snapshot-hours")] public int SnapshotHours { get; set; }
        [Range(1, 36500, ErrorMessage = "val.range"), Display(Name = "field.retention-days")] public int RetentionDays { get; set; }
        [Required(ErrorMessage = "val.required"), StringLength(16, ErrorMessage = "val.length"), Display(Name = "field.language")] public string? Language { get; set; }
    }

    public sealed class BrandForm
    {
        [Required(ErrorMessage = "val.required"), StringLength(80, ErrorMessage = "val.length"), Display(Name = "field.brand-name")] public string? Name { get; set; }
        [Required(ErrorMessage = "val.required"), StringLength(7, ErrorMessage = "val.length"), Display(Name = "field.brand-color")] public string? Color { get; set; }
        public string? Base { get; set; }
        public string? Font { get; set; }
        public string? Radius { get; set; }
        [StringLength(320, ErrorMessage = "val.length"), Display(Name = "field.support-email")] public string? SupportEmail { get; set; }
    }

    public sealed class MailDesignForm
    {
        [StringLength(16, ErrorMessage = "val.length")] public string? Template { get; set; }
        [StringLength(16, ErrorMessage = "val.length")] public string? Header { get; set; }
        [StringLength(16, ErrorMessage = "val.length")] public string? Salutation { get; set; }
        [StringLength(Data.MailDesign.SignatureLength, ErrorMessage = "val.length"), Display(Name = "field.signature-de")] public string? SignatureDe { get; set; }
        [StringLength(Data.MailDesign.SignatureLength, ErrorMessage = "val.length"), Display(Name = "field.signature-en")] public string? SignatureEn { get; set; }
    }

    public sealed class MailTestForm
    {
        public SmtpSettings.SampleKind Kind { get; set; }
        [StringLength(320, ErrorMessage = "val.length"), Display(Name = "field.recipient")] public string? Recipient { get; set; }
        [StringLength(16, ErrorMessage = "val.length")] public string? Language { get; set; }
    }

    public sealed class ExchangeForm
    {
        [Required(ErrorMessage = "val.required"), StringLength(100, ErrorMessage = "val.length"), Display(Name = "field.tenant-id")] public string? TenantId { get; set; }
        [Required(ErrorMessage = "val.required"), StringLength(100, ErrorMessage = "val.length"), Display(Name = "field.client-id")] public string? ClientId { get; set; }
        [Required(ErrorMessage = "val.required"), StringLength(320, ErrorMessage = "val.length"), Display(Name = "field.sender")] public string? Mailbox { get; set; }
        [StringLength(2048, ErrorMessage = "val.length"), Display(Name = "field.certificate-path")] public string? CertificatePath { get; set; }
        [StringLength(8192, ErrorMessage = "val.length"), Display(Name = "field.secret")] public string? Secret { get; set; }
    }

    public sealed class MailInput
    {
        [StringLength(255, ErrorMessage = "val.length"), Display(Name = "field.host")] public string? Host { get; set; }
        [Range(1, 65535, ErrorMessage = "val.range"), Display(Name = "field.port")] public int Port { get; set; }
        public SmtpSecurity Security { get; set; }
        [StringLength(320, ErrorMessage = "val.length"), Display(Name = "field.sender")] public string? Sender { get; set; }
        [StringLength(SmtpSettings.MaxSenderName, ErrorMessage = "val.length"), Display(Name = "field.sender-name")] public string? SenderName { get; set; }
        [StringLength(1024, ErrorMessage = "val.length"), Display(Name = "field.user")] public string? User { get; set; }
        [StringLength(8192, ErrorMessage = "val.length"), Display(Name = "field.password")] public string? Password { get; set; }
        public bool ClearCredentials { get; set; }
    }
}
