using Acre.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage;

namespace Acre.Data;

public sealed class AcreDb(DbContextOptions<AcreDb> options) : IdentityDbContext<IdentityUser>(options)
{
    public DbSet<Settings> Settings => Set<Settings>();
    public DbSet<DirectorySource> Sources => Set<DirectorySource>();
    public DbSet<SyncRun> SyncRuns => Set<SyncRun>();
    public DbSet<DirectoryObject> Objects => Set<DirectoryObject>();
    public DbSet<MembershipEdge> Edges => Set<MembershipEdge>();
    public DbSet<MembershipChange> Changes => Set<MembershipChange>();
    public DbSet<Folder> Folders => Set<Folder>();
    public DbSet<FolderRule> FolderRules => Set<FolderRule>();
    public DbSet<GroupSetting> GroupSettings => Set<GroupSetting>();
    public DbSet<Review> Reviews => Set<Review>();
    public DbSet<Snapshot> Snapshots => Set<Snapshot>();
    public DbSet<Decision> Decisions => Set<Decision>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<OutboxJob> Outbox => Set<OutboxJob>();
    public DbSet<ReviewPacket> Packets => Set<ReviewPacket>();
    public DbSet<PacketLink> PacketLinks => Set<PacketLink>();
    public DbSet<MembershipExport> Exports => Set<MembershipExport>();
    public DbSet<Alert> Alerts => Set<Alert>();
    public DbSet<AlertEvent> AlertEvents => Set<AlertEvent>();
    public DbSet<AuditEvent> Audit => Set<AuditEvent>();
    public DbSet<BrandAsset> BrandAssets => Set<BrandAsset>();
    public DbSet<TlsCertificate> Certificates => Set<TlsCertificate>();
    public DbSet<TrustedCertificate> TrustedCertificates => Set<TrustedCertificate>();
    public DbSet<SavedView> SavedViews => Set<SavedView>();
    public DbSet<SignInProvider> SignInProviders => Set<SignInProvider>();
    public DbSet<SignInGroup> SignInGroups => Set<SignInGroup>();
    public DbSet<SsoAccount> SsoAccounts => Set<SsoAccount>();

    // Lock all state transitions against decisions and publication of a newer directory view.
    // Provider inventory reads and SMTP transmission do not need to own this lock.
    public async Task<IDbContextTransaction> WriteAsync(CancellationToken ct)
    {
        var tx = await Database.BeginTransactionAsync(ct);
        try
        {
            await Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(1725268353)", ct);
            // A scoped service can go through multiple transactions in one worker tick.
            ChangeTracker.Clear();
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);

        var settings = model.Entity<Settings>();
        settings.ToTable(t => t.HasCheckConstraint("CK_Settings_Singleton", "\"Id\" = 1"));
        settings.Property(x => x.Id).ValueGeneratedNever();
        settings.Property(x => x.ScheduleJson).HasColumnType("jsonb");
        settings.Property(x => x.BrandName).HasMaxLength(80);
        settings.Property(x => x.BrandColor).HasMaxLength(7);
        settings.Property(x => x.BrandBase).HasMaxLength(16);
        settings.Property(x => x.BrandFont).HasMaxLength(16);
        settings.Property(x => x.BrandRadius).HasMaxLength(16);
        settings.Property(x => x.SupportEmail).HasMaxLength(320);
        settings.Property(x => x.MailTemplate).HasMaxLength(16).HasDefaultValue(MailDesign.Standard);
        settings.Property(x => x.MailHeader).HasMaxLength(16).HasDefaultValue(MailDesign.HeaderLogo);
        settings.Property(x => x.MailSalutation).HasMaxLength(16).HasDefaultValue(MailDesign.SalutationFormal);
        settings.Property(x => x.MailSignatureDe).HasMaxLength(MailDesign.SignatureLength);
        settings.Property(x => x.MailSignatureEn).HasMaxLength(MailDesign.SignatureLength);
        settings.Property(x => x.ChangeMailTimes).HasMaxLength(32).HasDefaultValue(ChangeMail.DefaultTimes);
        settings.Ignore(x => x.MailConfigured);
        settings.Property(x => x.ExchangeTenantId).HasMaxLength(36);
        settings.Property(x => x.ExchangeClientId).HasMaxLength(36);
        settings.Property(x => x.ExchangeCertificatePath).HasMaxLength(2048);
        settings.Property(x => x.ExchangeMailbox).HasMaxLength(320);
        settings.Property(x => x.AdminNetworks).HasMaxLength(NetworkList.MaxLength);
        settings.Property(x => x.TrustedProxies).HasMaxLength(NetworkList.MaxLength);
        model.Entity<BrandAsset>().HasKey(x => x.Kind);
        model.Entity<BrandAsset>().Property(x => x.Kind).HasMaxLength(16);
        model.Entity<BrandAsset>().Property(x => x.ContentType).HasMaxLength(64);

        var sources = model.Entity<DirectorySource>();
        sources.HasIndex(x => x.Name).IsUnique();
        sources.Property(x => x.BaseUrl).HasMaxLength(2048);
        sources.HasIndex(x => new { x.Enabled, x.LastAttemptAt });
        var runs = model.Entity<SyncRun>();
        runs.HasOne<DirectorySource>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Restrict);
        runs.HasIndex(x => new { x.SourceId, x.StartedAt });
        var objects = model.Entity<DirectoryObject>();
        objects.HasIndex(x => new { x.SourceId, x.ExternalId }).IsUnique();
        objects.HasIndex(x => new { x.Kind, x.Missing, x.Name });
        objects.Property(x => x.Sid).HasMaxLength(184);
        objects.Property(x => x.CopyOf).HasMaxLength(64);
        objects.HasIndex(x => x.CopyOf).HasFilter("\"CopyOf\" IS NOT NULL");
        objects.Property(x => x.Login).HasMaxLength(256);
        objects.Property(x => x.GivenName).HasMaxLength(128);
        objects.Property(x => x.Surname).HasMaxLength(128);
        objects.Property(x => x.Facet).HasMaxLength(16);
        objects.Property(x => x.Detail).HasMaxLength(2000);
        objects.HasIndex(x => x.Sid).HasFilter("\"Sid\" IS NOT NULL");
        objects.HasIndex(x => x.ExternalId).HasDatabaseName("IX_Objects_Foreign_ExternalId").HasFilter("\"Foreign\"");
        objects.HasOne<DirectorySource>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Restrict);
        var edges = model.Entity<MembershipEdge>();
        edges.HasKey(x => new { x.GroupId, x.MemberId });
        edges.HasOne<DirectoryObject>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
        edges.HasOne<DirectoryObject>().WithMany().HasForeignKey(x => x.MemberId).OnDelete(DeleteBehavior.Restrict);

        var changes = model.Entity<MembershipChange>();
        changes.ToTable("Changes");
        changes.HasIndex(x => new { x.GroupId, x.At });
        changes.HasIndex(x => x.At);
        changes.HasIndex(x => x.HandledAt).HasFilter("\"HandledAt\" IS NULL").HasDatabaseName("IX_Changes_Unhandled");
        changes.HasOne<DirectoryObject>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
        changes.HasOne<DirectoryObject>().WithMany().HasForeignKey(x => x.MemberId).OnDelete(DeleteBehavior.Restrict);
        changes.HasOne<DirectorySource>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Restrict);

        var folders = model.Entity<Folder>();
        folders.Property(x => x.ScheduleJson).HasColumnType("jsonb");
        folders.Property(x => x.IgnoreReason).HasMaxLength(Folder.IgnoreReasonLength);
        folders.HasOne<Folder>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
        folders.HasOne<DirectoryObject>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
        var rules = model.Entity<FolderRule>();
        rules.Property(x => x.Name).HasMaxLength(FolderRule.NameLength);
        rules.HasOne<Folder>().WithMany().HasForeignKey(x => x.FolderId).OnDelete(DeleteBehavior.Restrict);
        rules.HasOne<DirectorySource>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Restrict);
        var groups = model.Entity<GroupSetting>();
        groups.HasKey(x => x.GroupId);
        groups.HasOne<DirectoryObject>().WithOne().HasForeignKey<GroupSetting>(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
        groups.HasOne<DirectoryObject>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
        groups.HasOne<Folder>().WithMany().HasForeignKey(x => x.FolderId).OnDelete(DeleteBehavior.Restrict);
        groups.HasOne<FolderRule>().WithMany().HasForeignKey(x => x.FolderRuleId).OnDelete(DeleteBehavior.Restrict);
        groups.Property(x => x.ScheduleJson).HasColumnType("jsonb");
        groups.Property(x => x.Description).HasMaxLength(GroupDescription.MaxLength);

        var views = model.Entity<SavedView>();
        views.Property(x => x.Page).HasMaxLength(32);
        views.Property(x => x.Name).HasMaxLength(SavedView.NameLength);
        views.Property(x => x.Query).HasMaxLength(SavedView.QueryLength);
        views.Property(x => x.CreatedBy).HasMaxLength(320);
        views.HasIndex(x => new { x.Page, x.Name }).IsUnique();

        var reviews = model.Entity<Review>();
        reviews.HasOne<DirectoryObject>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
        reviews.HasIndex(x => new { x.GroupId, x.OccurrenceAt }).IsUnique();
        reviews.HasIndex(x => x.GroupId).HasDatabaseName("IX_Reviews_Actionable").IsUnique()
            .HasFilter($"\"State\" IN ({(int)ReviewState.Blocked}, {(int)ReviewState.Open})");
        reviews.HasIndex(x => new { x.State, x.Deadline });
        reviews.HasIndex(x => x.ClosedAt);
        reviews.HasIndex(x => x.PacketId);
        reviews.HasOne<ReviewPacket>().WithMany().HasForeignKey(x => x.PacketId).OnDelete(DeleteBehavior.SetNull);
        var packets = model.Entity<ReviewPacket>();
        packets.ToTable("Packets");
        packets.Property(x => x.Email).HasMaxLength(320);
        packets.HasOne<DirectoryObject>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
        packets.HasIndex(x => new { x.ClosedAt, x.OwnerId });
        var links = model.Entity<PacketLink>();
        links.ToTable("PacketLinks");
        links.HasOne<ReviewPacket>().WithMany().HasForeignKey(x => x.PacketId).OnDelete(DeleteBehavior.Cascade);
        links.HasIndex(x => x.Digest).IsUnique();
        links.HasIndex(x => new { x.PacketId, x.RevokedAt });

        var snapshots = model.Entity<Snapshot>();
        snapshots.HasKey(x => new { x.ReviewId, x.Version });
        snapshots.HasOne<Review>().WithMany().HasForeignKey(x => x.ReviewId).OnDelete(DeleteBehavior.Cascade);
        snapshots.Property(x => x.DataJson).HasColumnType("jsonb");
        var decisions = model.Entity<Decision>();
        decisions.HasKey(x => x.ReviewId);
        decisions.Property(x => x.ClientIp).HasMaxLength(64);
        decisions.HasOne<Snapshot>().WithMany().HasForeignKey(x => new { x.ReviewId, x.Version }).OnDelete(DeleteBehavior.Cascade);
        var invitations = model.Entity<Invitation>();
        invitations.HasOne<Snapshot>().WithMany().HasForeignKey(x => new { x.ReviewId, x.Version }).OnDelete(DeleteBehavior.Cascade);
        invitations.HasIndex(x => x.Digest).IsUnique();
        invitations.HasIndex(x => new { x.ReviewId, x.RevokedAt });
        var jobs = model.Entity<OutboxJob>();
        jobs.HasOne<Review>().WithMany().HasForeignKey(x => x.ReviewId).OnDelete(DeleteBehavior.Cascade);
        jobs.HasOne<Invitation>().WithMany().HasForeignKey(x => x.InvitationId).OnDelete(DeleteBehavior.SetNull);
        jobs.HasOne<ReviewPacket>().WithMany().HasForeignKey(x => x.PacketId).OnDelete(DeleteBehavior.Cascade);
        jobs.HasOne<PacketLink>().WithMany().HasForeignKey(x => x.LinkId).OnDelete(DeleteBehavior.SetNull);
        jobs.Property(x => x.Payload).HasColumnType("jsonb");
        jobs.Property(x => x.Recipient).HasMaxLength(320);
        jobs.HasIndex(x => new { x.Recipient, x.AcceptedAt });
        jobs.HasIndex(x => new { x.PacketId, x.State });
        jobs.HasIndex(x => x.Key).IsUnique();
        jobs.HasIndex(x => new { x.State, x.DueAt });
        model.Entity<Alert>().HasIndex(x => x.Key).IsUnique();
        model.Entity<Alert>().HasIndex(x => x.ClearedAt);
        model.Entity<AlertEvent>().HasIndex(x => x.OpenedAt);
        model.Entity<AlertEvent>().HasIndex(x => new { x.AlertKey, x.ClearedAt });
        var events = model.Entity<AuditEvent>();
        events.HasIndex(x => x.At);
        events.Property(x => x.ClientIp).HasMaxLength(64);
        var certificates = model.Entity<TlsCertificate>();
        certificates.ToTable("Certificates");
        certificates.HasIndex(x => x.Role).IsUnique();
        certificates.Property(x => x.Subject).HasMaxLength(1024);
        certificates.Property(x => x.Thumbprint).HasMaxLength(64);
        var trusted = model.Entity<TrustedCertificate>();
        trusted.ToTable("TrustedCertificates");
        trusted.HasIndex(x => x.Thumbprint).IsUnique();
        trusted.Property(x => x.Thumbprint).HasMaxLength(64);
        trusted.Property(x => x.Subject).HasMaxLength(1024);
        trusted.Property(x => x.Issuer).HasMaxLength(1024);
        var providers = model.Entity<SignInProvider>();
        providers.HasIndex(x => x.SourceId).IsUnique();
        providers.HasOne<DirectorySource>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Restrict);
        providers.Property(x => x.Domains).HasMaxLength(1000);
        providers.Property(x => x.Name).HasMaxLength(100);
        providers.Property(x => x.Authority).HasMaxLength(2048);
        providers.Property(x => x.ClientId).HasMaxLength(256);
        providers.Property(x => x.GroupsClaim).HasMaxLength(100);
        providers.Property(x => x.UserBase).HasMaxLength(1000);
        providers.Property(x => x.GroupBase).HasMaxLength(1000);
        var signInGroups = model.Entity<SignInGroup>();
        signInGroups.HasOne<SignInProvider>().WithMany().HasForeignKey(x => x.ProviderId).OnDelete(DeleteBehavior.Cascade);
        signInGroups.HasIndex(x => new { x.ProviderId, x.ExternalId }).IsUnique();
        signInGroups.Property(x => x.ExternalId).HasMaxLength(256);
        signInGroups.Property(x => x.Name).HasMaxLength(256);
        var accounts = model.Entity<SsoAccount>();
        accounts.HasKey(x => x.UserId);
        accounts.HasOne<IdentityUser>().WithOne().HasForeignKey<SsoAccount>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        accounts.HasOne<SignInProvider>().WithMany().HasForeignKey(x => x.ProviderId).OnDelete(DeleteBehavior.Restrict);
        accounts.HasIndex(x => new { x.ProviderId, x.Subject }).IsUnique();
        accounts.HasIndex(x => x.CheckDueAt);
        accounts.Property(x => x.Subject).HasMaxLength(256);
        accounts.Property(x => x.Address).HasMaxLength(320);
        accounts.Property(x => x.Name).HasMaxLength(256);
        accounts.Property(x => x.Label).HasMaxLength(640);
        var exports = model.Entity<MembershipExport>();
        exports.ToTable("Exports");
        exports.HasIndex(x => x.Day);
        exports.Property(x => x.Sha256).HasMaxLength(64);
    }
}

public sealed class MigrationDesignFactory : IDesignTimeDbContextFactory<AcreDb>
{
    public AcreDb CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<AcreDb>()
        .UseNpgsql("Host=localhost;Database=acre;Username=acre").Options);
}
