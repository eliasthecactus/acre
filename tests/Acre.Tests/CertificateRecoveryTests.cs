using Acre.Audit;
using Acre.Certificates;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Testcontainers.PostgreSql;
using Xunit;

namespace Acre.Tests;

/// <summary>A database restored without its Data Protection keys: Acre must start again, not fail on every start.</summary>
public sealed class CertificateRecoveryTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private readonly FakeTimeProvider clock = new(Start);

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        await using var services = Services();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
        await db.Database.MigrateAsync();
        db.Settings.Add(new Settings { FallbackEmail = "fallback@example.test", BaseUrl = "https://acre.example.test" });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await postgres.DisposeAsync();

    /// <summary>Each provider has its own in-memory key ring, like a container started with an empty keys/ directory.</summary>
    private ServiceProvider Services()
    {
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        collection.AddDbContext<AcreDb>(o => o.UseNpgsql(postgres.GetConnectionString()));
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddDataProtection().UseEphemeralDataProtectionProvider();
        collection.AddSingleton<SecretBox>();
        collection.AddSingleton<TlsCertificateStore>();
        collection.AddScoped<AuditLog>();
        collection.AddScoped<AlertService>();
        collection.AddScoped<CertificateService>();
        return collection.BuildServiceProvider();
    }

    [DatabaseFact]
    public async Task Lost_keys_create_a_new_root_and_keep_the_alert_open_for_a_week()
    {
        string? rootBefore;
        await using (var first = Services())
        {
            await using var scope = first.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<CertificateService>().InitializeAsync(default);
            rootBefore = await RootThumbprintAsync(scope.ServiceProvider);
            Assert.Null(await AlertAsync(scope.ServiceProvider));
        }

        // The same database with another key ring: neither the server certificate nor the root can be decrypted.
        await using var second = Services();
        await using (var scope = second.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<CertificateService>().InitializeAsync(default);
            Assert.NotEqual(rootBefore, await RootThumbprintAsync(scope.ServiceProvider));
            Assert.Equal("alert.certificate-root-unreadable", await AlertAsync(scope.ServiceProvider));
            Assert.True(scope.ServiceProvider.GetRequiredService<TlsCertificateStore>().HasCertificate);
        }

        // The next passes find nothing wrong, yet the alert stays until the digest and dashboard had a week to show it.
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal("alert.certificate-root-unreadable", await MaintainAsync(second));
        clock.Advance(CertificateService.KeyLossAlertFor);
        Assert.Null(await MaintainAsync(second));
    }

    [DatabaseFact]
    public async Task Switching_back_to_the_own_authority_works_without_the_old_keys()
    {
        await using (var first = Services())
        {
            await using var scope = first.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<CertificateService>().InitializeAsync(default);
        }
        // --reset-certificate runs in a fresh process; with a lost key ring it used to fail like the start itself.
        await using var second = Services();
        await using var reset = second.CreateAsyncScope();
        await reset.ServiceProvider.GetRequiredService<CertificateService>().UseManagedAsync("operator", default);
        Assert.Equal("alert.certificate-root-unreadable", await AlertAsync(reset.ServiceProvider));
    }

    private static async Task<string?> MaintainAsync(ServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CertificateService>().MaintainAsync(default);
        return await AlertAsync(scope.ServiceProvider);
    }

    private static async Task<string?> RootThumbprintAsync(IServiceProvider services) =>
        await services.GetRequiredService<AcreDb>().Certificates.AsNoTracking()
            .Where(c => c.Role == CertificateRole.Root).Select(c => c.Thumbprint).SingleAsync();

    private static async Task<string?> AlertAsync(IServiceProvider services)
    {
        var message = await services.GetRequiredService<AcreDb>().Alerts.AsNoTracking()
            .Where(a => a.Key == CertificateService.AlertKey && a.ClearedAt == null).Select(a => a.Message).SingleOrDefaultAsync();
        return Msg.TryDecode(message, out var decoded) ? decoded!.Key : null;
    }
}
