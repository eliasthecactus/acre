using Acre.Web;

namespace Acre.Data;

/// <summary>
/// Where accounts and access come from. <see cref="AdDs"/> and <see cref="Entra"/> are directories; <see cref="Abacus"/>,
/// <see cref="Delinea"/> and <see cref="DVelop"/> are applications whose roles, groups and permissions are reviewed like groups.
/// </summary>
public enum DirectoryKind { AdDs, Entra, Abacus, Delinea, DVelop }
public enum ObjectKind { Group, User, Device, ServicePrincipal, ForeignPrincipal, Other }
public enum Recurrence { Weekly, Monthly, EveryNDays }
public enum ReviewState { Blocked, Open, Approved, IssueReported, Expired, Cancelled }
public enum ReviewDecision { Approve, Issue }
/// <summary>Mail jobs. <see cref="Invitation"/>, <see cref="Update"/> and <see cref="Reminder"/> belong to a review packet (older releases tied them to one review).</summary>
public enum JobKind { Invitation, Reminder, Alert, Update, Changes }
/// <summary>What happens when a synchronization sees a group's direct membership change.</summary>
public enum ChangePolicy { Record, Mail, Review }
/// <summary>What a dynamic rule places: groups, roles and permissions, or user accounts.</summary>
public enum RuleTarget { Groups, Accounts }
public enum JobState { Pending, Accepted, Failed, Cancelled }
public enum CertificateRole { Root, Server, Request }
/// <summary>How Acre talks to the SMTP relay. <see cref="None"/> is only allowed without relay credentials.</summary>
/// <summary>How mail leaves Acre.</summary>
public enum MailRoute { Smtp, ExchangeOnline }
public enum SmtpSecurity { Implicit, StartTls, None }
/// <summary>Where the active HTTPS certificate comes from. Files mounted into the container are not stored.</summary>
public enum CertificateSource { Setup, Managed, Uploaded, Signed }

public sealed class Settings
{
    public int Id { get; set; } = 1;
    public string FallbackEmail { get; set; } = "";
    /// <summary>Whether mails to the fallback mailbox link to the administration.</summary>
    public bool FallbackLinks { get; set; } = true;
    public string BaseUrl { get; set; } = "";
    /// <summary>What the links of mails to the fallback mailbox start with; null while they are off.</summary>
    public string? FallbackBaseUrl => FallbackLinks ? BaseUrl : null;
    public string Language { get; set; } = "en";
    public string ScheduleJson { get; set; } = ScheduleRule.DefaultJson;
    public int SnapshotHours { get; set; } = 24;
    public int RetentionDays { get; set; } = 365;
    public MailRoute MailRoute { get; set; }
    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 465;
    public SmtpSecurity SmtpSecurity { get; set; }
    public string? SmtpSender { get; set; }
    /// <summary>The display name in the From header; the application name when empty.</summary>
    public string? SmtpSenderName { get; set; }
    public string? SmtpUser { get; set; }
    public string? SmtpSecret { get; set; }
    /// <summary>The app registration that may send, and the mailbox it sends as.</summary>
    public string? ExchangeTenantId { get; set; }
    public string? ExchangeClientId { get; set; }
    /// <summary>A mounted PKCS#12 file; without one, <see cref="ExchangeSecret"/> is the client secret.</summary>
    public string? ExchangeCertificatePath { get; set; }
    /// <summary>Encrypted: the client secret, or the password of the certificate file.</summary>
    public string? ExchangeSecret { get; set; }
    public string? ExchangeMailbox { get; set; }
    /// <summary>Whether the chosen way of sending has everything it needs.</summary>
    public bool MailConfigured => MailRoute == MailRoute.ExchangeOnline
        ? ExchangeTenantId is not null && ExchangeClientId is not null && ExchangeMailbox is not null
        : SmtpHost is not null && SmtpSender is not null;
    /// <summary>When the chosen way of sending last passed its test, whichever it is.</summary>
    public DateTimeOffset? SmtpTestedAt { get; set; }
    public string BrandName { get; set; } = Brand.DefaultName;
    public string BrandColor { get; set; } = Brand.DefaultColor;
    public string BrandBase { get; set; } = "neutral";
    public string BrandFont { get; set; } = "inter";
    public string BrandRadius { get; set; } = "default";
    public string? SupportEmail { get; set; }
    /// <summary>Bumped on every branding change so stylesheet and image URLs change with it.</summary>
    public int BrandVersion { get; set; } = 1;
    /// <summary>The layout of every mail, one of <see cref="MailDesign.Templates"/>.</summary>
    public string MailTemplate { get; set; } = MailDesign.Standard;
    /// <summary>What the mail header shows, one of <see cref="MailDesign.Headers"/>.</summary>
    public string MailHeader { get; set; } = MailDesign.HeaderLogo;
    /// <summary>How mails greet owners, one of <see cref="MailDesign.Salutations"/>.</summary>
    public string MailSalutation { get; set; } = MailDesign.SalutationFormal;
    /// <summary>The closing lines of every mail, per language; none when empty.</summary>
    public string? MailSignatureDe { get; set; }
    public string? MailSignatureEn { get; set; }
    /// <summary>When set, the outbox sends nothing until an administrator resumes it.</summary>
    public bool MailPaused { get; set; }
    /// <summary>Why mail is paused, as an encoded message.</summary>
    public string? MailPauseReason { get; set; }
    public DateTimeOffset? MailPausedAt { get; set; }
    /// <summary>Mails one recipient may receive within 24 hours before Acre pauses all sending; 0 turns the brake off.</summary>
    public int MailDailyLimit { get; set; } = MailLimits.DefaultDaily;
    /// <summary>The brake counts only mail accepted after the last resume.</summary>
    public DateTimeOffset? MailResumedAt { get; set; }
    /// <summary>What membership changes do unless a folder or group says otherwise.</summary>
    public ChangePolicy ChangePolicy { get; set; }
    /// <summary>Local times (HH:mm, comma separated, at most two) at which change summaries are mailed.</summary>
    public string ChangeMailTimes { get; set; } = ChangeMail.DefaultTimes;
    /// <summary>The last mail time whose change summaries were queued.</summary>
    public DateTimeOffset? ChangeMailSlotAt { get; set; }
    /// <summary>Addresses and CIDR ranges allowed to reach the administration console, one per line; null allows all.</summary>
    public string? AdminNetworks { get; set; }
    /// <summary>Reverse proxies whose X-Forwarded-For header names the client, one address or range per line.</summary>
    public string? TrustedProxies { get; set; }
}

public static class GroupDescription
{
    public const int MaxLength = 2000;
}

public static class ChangeMail
{
    public const string DefaultTimes = "07:00,13:00";
    public const int MaxTimes = 2;

    /// <summary>Parses "HH:mm,HH:mm"; null when the value is not one or two distinct valid times.</summary>
    public static TimeOnly[]? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var times = new List<TimeOnly>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TimeOnly.TryParseExact(part, ["HH:mm", "H:mm"], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var time))
                return null;
            times.Add(time);
        }
        var distinct = times.Distinct().Order().ToArray();
        return distinct.Length is >= 1 and <= MaxTimes && distinct.Length == times.Count ? distinct : null;
    }

    public static string Write(IEnumerable<TimeOnly> times) =>
        string.Join(',', times.Order().Select(t => t.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)));
}

/// <summary>The choices for how mails look.</summary>
public static class MailDesign
{
    public const string Standard = "standard";
    public const string Plain = "plain";
    public const string Bold = "bold";
    public static readonly IReadOnlyList<string> Templates = [Standard, Plain, Bold];
    /// <summary>The logo, or the name when there is no logo for mails.</summary>
    public const string HeaderLogo = "logo";
    public const string HeaderName = "name";
    public const string HeaderBoth = "both";
    public static readonly IReadOnlyList<string> Headers = [HeaderLogo, HeaderName, HeaderBoth];
    public const int SignatureLength = 500;
    /// <summary>"Guten Tag Max Muster", "Hallo Max" or no name.</summary>
    public const string SalutationFormal = "formal";
    public const string SalutationInformal = "informal";
    public const string SalutationNone = "none";
    public static readonly IReadOnlyList<string> Salutations = [SalutationFormal, SalutationInformal, SalutationNone];
}

public static class MailLimits
{
    public const int DefaultDaily = 50;
    public const int MaxDaily = 10_000;
}

/// <summary>An uploaded branding image: the logo, its dark-mode variant or the square icon used as favicon.</summary>
public sealed class BrandAsset
{
    public string Kind { get; set; } = "";
    public string ContentType { get; set; } = "";
    public byte[] Data { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed record ScheduleRule(Recurrence Recurrence, DateOnly Start, TimeOnly SendTime, string TimeZone,
    int MonthDay, int IntervalDays, int ResponseDays, int ReminderDays)
{
    public static ScheduleRule CreateDefault(DateOnly start, string zone) =>
        new(Recurrence.Monthly, start, new TimeOnly(9, 0), zone, 1, 1, 7, 5);
    public static string DefaultJson => Write(CreateDefault(DateOnly.FromDateTime(DateTime.UtcNow), "UTC"));
    public static string Write(ScheduleRule value) => System.Text.Json.JsonSerializer.Serialize(value);
    public static ScheduleRule Read(string value) => System.Text.Json.JsonSerializer.Deserialize<ScheduleRule>(value)!;
}

public sealed class DirectorySource
{
    public long Id { get; set; }
    public DirectoryKind Kind { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string? Host { get; set; }
    public int Port { get; set; } = 636;
    public bool StartTls { get; set; }
    public bool UseGlobalCatalog { get; set; } = true;
    public string? SearchBase { get; set; }
    /// <summary>The address of an application's API, such as https://abacus.example.org or https://vault.example.org/SecretServer.</summary>
    public string? BaseUrl { get; set; }
    public string? BindName { get; set; }
    public string? TenantId { get; set; }
    public string? ClientId { get; set; }
    public string? CertificatePath { get; set; }
    public string? Secret { get; set; }
    public int SyncMinutes { get; set; } = 60;
    public DateTimeOffset? ConnectionTestedAt { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public DateTimeOffset? SyncRequestedAt { get; set; }
    public string? LastError { get; set; }
    public long Revision { get; set; }
    /// <summary>Entra only: also read when accounts last signed in, which needs AuditLog.Read.All and a Premium licence.</summary>
    public bool ReadSignIns { get; set; }
    /// <summary>
    /// The sync that last read sign-in dates. Null when they are not read: then an account without a date says nothing
    /// about whether it is used.
    /// </summary>
    public DateTimeOffset? SignInsReadAt { get; set; }
}

public sealed class SyncRun
{
    public long Id { get; set; }
    public long SourceId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public bool InventoryComplete { get; set; }
    public string? Error { get; set; }
}

public sealed class DirectoryObject
{
    public long Id { get; set; }
    public long SourceId { get; set; }
    public string ExternalId { get; set; } = "";
    public ObjectKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string? Address { get; set; }
    public bool? Enabled { get; set; }
    public string? Language { get; set; }
    /// <summary>First and last name of a user, for the greeting in mails; from AD and Entra.</summary>
    public string? GivenName { get; set; }
    public string? Surname { get; set; }
    public bool Missing { get; set; }
    // A member identified by another AD domain of the same forest: shown, resolved through another source when configured.
    public bool Foreign { get; set; }
    /// <summary>
    /// A group's AD security identifier: read from AD, and from Entra for groups that Entra Connect or Cloud Sync
    /// synchronizes from AD. An Entra group with the SID of a known AD group is that group's copy (<see cref="Acre.Directory.GroupLinks"/>).
    /// Users carry theirs under the same terms.
    /// </summary>
    public string? Sid { get; set; }
    /// <summary>The object GUID of the AD group an application group is synchronized from, such as a Secret Server AD group.</summary>
    public string? CopyOf { get; set; }
    /// <summary>A user's sign-in name: sAMAccountName in AD, the UPN in Entra, the user name in an application.</summary>
    public string? Login { get; set; }
    /// <summary>
    /// A user's last sign-in as of <see cref="DirectorySource.SignInsReadAt"/>. AD replicates it only every 9 to 14 days;
    /// Entra gives the last successful one.
    /// </summary>
    public DateTimeOffset? LastSignInAt { get; set; }
    /// <summary>When the directory created a user's account.</summary>
    public DateTimeOffset? AccountCreatedAt { get; set; }
    /// <summary>When a user's account expires; null when it never does. AD only: Entra accounts have no such date.</summary>
    public DateTimeOffset? AccountExpiresAt { get; set; }
    /// <summary>What an application "group" stands for: role, group, class, folder or secret; null for directory groups.</summary>
    public string? Facet { get; set; }
    /// <summary>What the source says about a group's scope, as an encoded message, such as the mandants of an Abacus role.</summary>
    public string? Detail { get; set; }
    public bool CoverageComplete { get; set; }
    public DateTimeOffset? MembershipAt { get; set; }
    public string? CoverageError { get; set; }
}

/// <summary>What a directory sync changed. Kept for two years.</summary>
public enum ChangeKind { MemberAdded, MemberRemoved, GroupAdded, GroupRemoved }

/// <summary>
/// One change seen by a directory sync: a direct member added to or removed from a group, or a group that appeared or
/// disappeared. The first sync of a source is the baseline and records nothing; incomplete groups record nothing.
/// </summary>
public sealed class MembershipChange
{
    public long Id { get; set; }
    public long SourceId { get; set; }
    public long GroupId { get; set; }
    public long? MemberId { get; set; }
    public ChangeKind Kind { get; set; }
    public DateTimeOffset At { get; set; }
    /// <summary>When the change policy acted on it (recorded only, mailed or a review opened).</summary>
    public DateTimeOffset? HandledAt { get; set; }
}

public sealed class MembershipEdge
{
    public long GroupId { get; set; }
    public long MemberId { get; set; }
}

public sealed class Folder
{
    public const int IgnoreReasonLength = 1000;
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public long? ParentId { get; set; }
    public long? OwnerId { get; set; }
    /// <summary>A schedule for the groups below, unless a closer folder or the group has its own.</summary>
    public string? ScheduleJson { get; set; }
    public ChangePolicy? ChangePolicy { get; set; }
    /// <summary>Set when the folder is ignored: the groups in it and in its subfolders are not reviewed.</summary>
    public string? IgnoreReason { get; set; }
}

/// <summary>
/// A dynamic rule: groups or accounts whose name fits one of the patterns go into the folder, unless they were placed by hand. When its
/// folder is deleted the rule stays without one and does nothing until it gets a new folder.
/// </summary>
public sealed class FolderRule
{
    public const int NameLength = 120;
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public long? FolderId { get; set; }
    /// <summary>The path of the deleted folder, for the warning.</summary>
    public string? LostFolder { get; set; }
    public RuleTarget Target { get; set; }
    /// <summary>One pattern per line: with * for any characters and ? for one, or regular expressions (<see cref="UseRegex"/>).</summary>
    public string Patterns { get; set; } = "";
    public string? Exceptions { get; set; }
    /// <summary>The patterns and exceptions are regular expressions, which match anywhere in the name.</summary>
    public bool UseRegex { get; set; }
    public long? SourceId { get; set; }
    public string? Type { get; set; }
    /// <summary>Rules are tried in this order; the first that matches wins.</summary>
    public int Position { get; set; }
    public bool Enabled { get; set; } = true;
}

/// <summary>What Acre stores about a review item: a group, or a user account. The change policy is for groups only.</summary>
public sealed class GroupSetting
{
    public long GroupId { get; set; }
    public long? FolderId { get; set; }
    /// <summary>The dynamic rule that chose the folder; null for a folder chosen by hand.</summary>
    public long? FolderRuleId { get; set; }
    /// <summary>Put at the root by hand: dynamic rules leave it there.</summary>
    public bool RootPinned { get; set; }
    public long? OwnerId { get; set; }
    public string? ScheduleJson { get; set; }
    public string? PauseReason { get; set; }
    /// <summary>
    /// When the worker first saw the group in an ignored folder. Still set after that, until the worker has skipped
    ///  the occurrences that passed meanwhile, so that no review starts at once.
    /// </summary>
    public DateTimeOffset? IgnoredAt { get; set; }
    /// <summary>The latest occurrence that is settled. For an account that had no review yet: when the worker first saw it.</summary>
    public DateTimeOffset? LastScheduledAt { get; set; }
    public ChangePolicy? ChangePolicy { get; set; }
    /// <summary>What the group is for, shown to its owner when reviewing.</summary>
    public string? Description { get; set; }
    /// <summary>When an owner or administrator last decided a review of it; kept when old reviews are deleted.</summary>
    public DateTimeOffset? LastReviewedAt { get; set; }
}

public sealed class Review
{
    public long Id { get; set; }
    public long GroupId { get; set; }
    public DateTimeOffset? OccurrenceAt { get; set; }
    public DateTimeOffset OpenedAt { get; set; }
    public ReviewState State { get; set; }
    public int Version { get; set; }
    public long? RoutedOwnerId { get; set; }
    public string? RoutedEmail { get; set; }
    public string? RouteReason { get; set; }
    public long? RejectedOwnerId { get; set; }
    public string? RejectedOwnerEmail { get; set; }
    public bool ForceFallback { get; set; }
    public bool Overdue { get; set; }
    public bool ReminderQueued { get; set; }
    public DateTimeOffset? FirstAcceptedAt { get; set; }
    public DateTimeOffset? Deadline { get; set; }
    public int ResponseDays { get; set; }
    public int ReminderDays { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? CloseReason { get; set; }
    /// <summary>What an administrator did about a reported issue, or an encoded message when Acre saw that it is settled.</summary>
    public string? ResolutionNote { get; set; }
    /// <summary>The packet whose mail announces this review to its current recipient.</summary>
    public long? PacketId { get; set; }
    /// <summary>When a mail to the current recipient that names this review was accepted by SMTP.</summary>
    public DateTimeOffset? AnnouncedAt { get; set; }
    /// <summary>Set when membership changes opened the review: the time of the first of them.</summary>
    public DateTimeOffset? ChangesFrom { get; set; }
}

/// <summary>
/// Everything one recipient has to review for one schedule occurrence. Recipients get one mail per packet, at most one
/// follow-up a day for reviews added later, and one reminder; never one mail per group.
/// </summary>
public sealed class ReviewPacket
{
    public long Id { get; set; }
    /// <summary>The owner, or null for the fallback mailbox.</summary>
    public long? OwnerId { get; set; }
    public string Email { get; set; } = "";
    public DateTimeOffset? OccurrenceAt { get; set; }
    public DateTimeOffset OpenedAt { get; set; }
    /// <summary>Last time a review joined or left; follow-up mails wait until the packet has settled.</summary>
    public DateTimeOffset ChangedAt { get; set; }
    public DateTimeOffset? FirstMailAt { get; set; }
    public DateTimeOffset? LastMailAt { get; set; }
    public bool ReminderQueued { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}

/// <summary>A link in a packet mail. Only the SHA-256 digest of its token is stored.</summary>
public sealed class PacketLink
{
    public long Id { get; set; }
    public long PacketId { get; set; }
    public string Digest { get; set; } = "";
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class Snapshot
{
    public long ReviewId { get; set; }
    public int Version { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    public string Fingerprint { get; set; } = "";
    public string DataJson { get; set; } = "";
}

public sealed class Decision
{
    public long ReviewId { get; set; }
    public int Version { get; set; }
    public ReviewDecision Choice { get; set; }
    public string? Comment { get; set; }
    public string Actor { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public bool Late { get; set; }
    /// <summary>The address the decision came from, as the app saw it behind trusted proxies.</summary>
    public string? ClientIp { get; set; }
}

public sealed class Invitation
{
    public long Id { get; set; }
    public long ReviewId { get; set; }
    public int Version { get; set; }
    public string Digest { get; set; } = "";
    public long? OwnerId { get; set; }
    public string Email { get; set; } = "";
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class OutboxJob
{
    public long Id { get; set; }
    public string Key { get; set; } = "";
    public JobKind Kind { get; set; }
    public JobState State { get; set; }
    public long? ReviewId { get; set; }
    public long? InvitationId { get; set; }
    public long? PacketId { get; set; }
    public long? LinkId { get; set; }
    /// <summary>The lower-case recipient address, recorded when the job is handed to SMTP.</summary>
    public string? Recipient { get; set; }
    // Alert digests list the alert revisions they announce; delivery skips any that cleared or changed since.
    public string? Payload { get; set; }
    public string? ProtectedToken { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset DueAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
}

public sealed class Alert
{
    public long Id { get; set; }
    public string Key { get; set; } = "";
    public string Message { get; set; } = "";
    public string? Link { get; set; }
    public int Revision { get; set; } = 1;
    public int NotifiedRevision { get; set; }
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset? ClearedAt { get; set; }
}

// One row per opened or materially changed incident; clearing closes the row instead of deleting history.
public sealed class AlertEvent
{
    public long Id { get; set; }
    public string AlertKey { get; set; } = "";
    public int Revision { get; set; }
    public string Message { get; set; } = "";
    public string? Link { get; set; }
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset? ClearedAt { get; set; }
}

public sealed class AuditEvent
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public string Target { get; set; } = "";
    public string Outcome { get; set; } = "";
    /// <summary>The browser's address, for sign-ins and changes to an administrator's own account.</summary>
    public string? ClientIp { get; set; }
}

/// <summary>
/// Acre's own certificate authority, the active HTTPS certificate and a pending signing request: one row per role.
/// Private keys are PKCS#8 PEM protected with the Data Protection key ring and never leave the server.
/// </summary>
public sealed class TlsCertificate
{
    public long Id { get; set; }
    public CertificateRole Role { get; set; }
    public CertificateSource Source { get; set; }
    /// <summary>The certificate followed by its intermediates, or the signing request.</summary>
    public string Pem { get; set; } = "";
    public string ProtectedKey { get; set; } = "";
    public string Subject { get; set; } = "";
    /// <summary>Host names and addresses the certificate or request covers, comma separated.</summary>
    public string Hosts { get; set; } = "";
    public string? Thumbprint { get; set; }
    public DateTimeOffset? NotBefore { get; set; }
    public DateTimeOffset? NotAfter { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// A certificate authority the administrator trusts for outgoing connections (LDAPS, SMTP, Microsoft Graph), in addition to
/// the container's system trust store. Public certificates only.
/// </summary>
public sealed class TrustedCertificate
{
    public long Id { get; set; }
    public string Pem { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string Thumbprint { get; set; } = "";
    public DateTimeOffset NotBefore { get; set; }
    public DateTimeOffset NotAfter { get; set; }
    public DateTimeOffset AddedAt { get; set; }
}

/// <summary>
/// A CSV of every group with its effective owner and direct members, gzip-compressed. One is made a day; older ones
/// are thinned out by <see cref="Acre.Administration.ExportRetention"/>.
/// </summary>
public sealed class MembershipExport
{
    public long Id { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>The day in the organization's time zone.</summary>
    public DateOnly Day { get; set; }
    public bool Manual { get; set; }
    public int Groups { get; set; }
    public int Rows { get; set; }
    public byte[] Content { get; set; } = [];
    public string Sha256 { get; set; } = "";
}

/// <summary>A named combination of filters and sorting of an admin list, shared by all administrators.</summary>
public sealed class SavedView
{
    public const int NameLength = 100;
    public const int QueryLength = 2000;

    public long Id { get; set; }
    /// <summary>The list it belongs to, such as "groups".</summary>
    public string Page { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The query string of the list, without page number.</summary>
    public string Query { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public enum SignInKind { Entra, Keycloak, Authentik, ActiveDirectory, Ldap }

/// <summary>
/// A service whose people may sign in to the console, once they are in one of its <see cref="SignInGroup"/>s. Microsoft Entra
/// reuses the app registration and credential of a directory source; the others are configured here.
/// </summary>
public sealed class SignInProvider
{
    public long Id { get; set; }
    public SignInKind Kind { get; set; }
    /// <summary>The directory source of Microsoft Entra, whose name also counts; null for the others.</summary>
    public long? SourceId { get; set; }
    public string? Name { get; set; }
    /// <summary>The issuer address without a trailing slash; for a directory the server, as ldaps:// or, with StartTLS, ldap://.</summary>
    public string? Authority { get; set; }
    /// <summary>The client, or the account Acre reads a directory with.</summary>
    public string? ClientId { get; set; }
    public string? Secret { get; set; }
    /// <summary>The claim that lists the groups.</summary>
    public string? GroupsClaim { get; set; }
    /// <summary>Where a directory is searched for people, and for groups unless those have a place of their own.</summary>
    public string? UserBase { get; set; }
    public string? GroupBase { get; set; }
    public bool Enabled { get; set; }
    /// <summary>Whether Acre asks for a code of its own after the provider's sign-in.</summary>
    public bool TwoFactor { get; set; }
    /// <summary>Mail domains that lead here from the sign-in page when several providers are on, comma separated.</summary>
    public string? Domains { get; set; }
}

/// <summary>A group at the provider and the role it gives.</summary>
public sealed class SignInGroup
{
    public long Id { get; set; }
    public long ProviderId { get; set; }
    /// <summary>The group's ID in Microsoft Entra or a directory, or its name exactly as Keycloak and authentik send it.</summary>
    public string ExternalId { get; set; } = "";
    public string Name { get; set; } = "";
    public Acre.Administration.ConsoleRole Role { get; set; }
}

/// <summary>
/// The account of someone who signs in through a provider. The provider's ID identifies the person, never the address: the
/// same address as a local account is somebody else. Its user has no password, no email and no role of its own.
/// </summary>
public sealed class SsoAccount
{
    public string UserId { get; set; } = "";
    public long ProviderId { get; set; }
    public string Subject { get; set; } = "";
    public string? Address { get; set; }
    public string Name { get; set; } = "";
    /// <summary>The address and the provider, so that nobody mistakes the account for a local one of the same address.</summary>
    public string Label { get; set; } = "";
    /// <summary>The selected groups the person was in at the last check. The role follows from them on every request.</summary>
    public string[] Groups { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset SignedInAt { get; set; }
    /// <summary>When the provider last confirmed the account. Access ends when this gets too old.</summary>
    public DateTimeOffset CheckedAt { get; set; }
    public DateTimeOffset CheckDueAt { get; set; }
    /// <summary>
    /// Encrypted. Keycloak and authentik are asked again with it; without one, access ends an hour after the sign-in. Microsoft
    /// Entra needs none.
    /// </summary>
    public string? RefreshToken { get; set; }
    /// <summary>Why the last check failed, as an encoded message.</summary>
    public string? CheckError { get; set; }
}
