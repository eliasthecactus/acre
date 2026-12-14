using Acre.Data;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Testcontainers.PostgreSql;
using Xunit;

namespace Acre.Tests;

/// <summary>A failing scheduler pass must not keep alerts, including its own, from being mailed.</summary>
public sealed class WorkerDigestTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
    private ServiceProvider services = null!;

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        collection.AddDbContext<AcreDb>(o => o.UseNpgsql(postgres.GetConnectionString()));
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddScoped<AlertService>();
        services = collection.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
        await db.Database.MigrateAsync();
        db.Settings.Add(new Settings { FallbackEmail = "fallback@example.test", BaseUrl = "https://acre.example.test" });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await services.DisposeAsync();
        await postgres.DisposeAsync();
    }

    [DatabaseFact]
    public async Task The_digest_is_queued_even_when_the_scheduler_pass_fails()
    {
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AcreDb>();
            await using var tx = await db.WriteAsync(default);
            await scope.ServiceProvider.GetRequiredService<AlertService>().SetAsync("review:1:issue", new Msg("alert.test"), null, default);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        var worker = new AcreWorker(services.GetRequiredService<IServiceScopeFactory>(), new WorkerPulse(clock), new WorkerSignal(clock),
            clock, services.GetRequiredService<ILogger<AcreWorker>>());

        await using (var scope = services.CreateAsyncScope())
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                worker.ThenDigestAsync(scope.ServiceProvider, (_, _) => throw new InvalidOperationException("change handling"), default));

        await using (var scope = services.CreateAsyncScope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AcreDb>().Outbox.CountAsync(j => j.Kind == JobKind.Alert));
    }
}
