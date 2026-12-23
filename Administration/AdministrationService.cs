using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Acre.Administration;

public sealed record DefaultsInput(string? FallbackEmail, string? BaseUrl, int SnapshotHours, int RetentionDays, string? Language, bool FallbackLinks = true);

/// <summary>Organization-wide defaults: fallback and alert mailbox, canonical URL, freshness, retention and language.</summary>
public sealed class AdministrationService(AcreDb db, AuditLog audit, SmtpSettings smtp, SiteDefaults defaults, WorkerSignal signal)
{
    public async Task<bool> SaveDefaultsAsync(DefaultsInput input, string actor, CancellationToken ct)
    {
        var fallback = string.IsNullOrWhiteSpace(input.FallbackEmail) ? null : input.FallbackEmail.Trim();
        var baseUrl = Input.CanonicalHttpsUrl(input.BaseUrl);
        var language = Cultures.Normalize(input.Language);
        if (!Input.IsMailbox(fallback))
            throw new UserError("err.fallback-mailbox");
        if (baseUrl is null)
            throw new UserError("err.base-url");
        if (language is null)
            throw new UserError("err.language");
        if (input.SnapshotHours is < 1 or > 8760 || input.RetentionDays is < 1 or > 36500)
            throw new UserError("err.defaults-range");

        bool changed, reroute;
        await using (var tx = await db.WriteAsync(ct))
        {
            var settings = await db.Settings.SingleAsync(ct);
            var fallbackChanged = settings.FallbackEmail != fallback;
            reroute = fallbackChanged || settings.BaseUrl != baseUrl || settings.SnapshotHours != input.SnapshotHours;
            changed = reroute || settings.RetentionDays != input.RetentionDays || settings.Language != language ||
                settings.FallbackLinks != input.FallbackLinks;
            settings.FallbackEmail = fallback!;
            settings.BaseUrl = baseUrl;
            settings.SnapshotHours = input.SnapshotHours;
            settings.RetentionDays = input.RetentionDays;
            settings.Language = language;
            settings.FallbackLinks = input.FallbackLinks;
            if (fallbackChanged)
                await smtp.InvalidateTestAsync(settings, ct);
            if (changed)
                audit.Record(actor, "settings.defaults.update", "organization");
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        defaults.Invalidate();
        if (reroute)
            signal.RequestReconcile();
        return changed;
    }
}
