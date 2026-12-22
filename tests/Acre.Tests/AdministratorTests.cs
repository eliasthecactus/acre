using Acre.Administration;
using Acre.Audit;
using Acre.Data;
using Acre.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit;

namespace Acre.Tests;

/// <summary>Local administrator accounts, against a real database and ASP.NET Core Identity.</summary>
public sealed class AdministratorTests : IAsyncLifetime
{
    private const string Password = "correct horse battery";
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private ServiceProvider services = null!;

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddDataProtection();
        collection.AddDbContext<AcreDb>(o => o.UseNpgsql(postgres.GetConnectionString()));
        collection.AddIdentityCore<IdentityUser>(o =>
        {
            o.Password.RequireNonAlphanumeric = o.Password.RequireUppercase = o.Password.RequireDigit = false;
            o.User.RequireUniqueEmail = true;
        }).AddRoles<IdentityRole>().AddEntityFrameworkStores<AcreDb>().AddDefaultTokenProviders();
        collection.AddSingleton(TimeProvider.System);
        collection.AddScoped<AuditLog>();
        collection.AddScoped<AdministratorService>();
        services = collection.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AcreDb>().Database.MigrateAsync();
        await scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>().CreateAsync(new IdentityRole(nameof(ConsoleRole.Admin)));
    }

    public async Task DisposeAsync()
    {
        await services.DisposeAsync();
        await postgres.DisposeAsync();
    }

    private async Task<T> RunAsync<T>(Func<AdministratorService, UserManager<IdentityUser>, Task<T>> act)
    {
        await using var scope = services.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<AdministratorService>(), scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>());
    }

    private Task<string> FirstAsync() => RunAsync(async (_, users) =>
    {
        var user = new IdentityUser { UserName = "first@example.test", Email = "first@example.test" };
        Assert.True((await users.CreateAsync(user, Password)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, nameof(ConsoleRole.Admin))).Succeeded);
        return user.Id;
    });

    private Task<bool> AcceptAsync(AdministratorInvitation invitation) => RunAsync(async (admins, _) =>
        await admins.InvitedAsync(invitation.UserId, invitation.Token) is not null &&
        (await admins.AcceptAsync(invitation.UserId, invitation.Token, Password, "10.0.0.1", default)).Result.Succeeded);

    [DatabaseFact]
    public async Task An_invitation_works_once_and_only_until_it_is_replaced()
    {
        var first = await FirstAsync();
        var replaced = await RunAsync((a, _) => a.InviteAsync("second@example.test", ConsoleRole.Admin, first, default));
        var current = await RunAsync((a, _) => a.ResetAsync(replaced.UserId, first, default));
        Assert.False(await AcceptAsync(replaced));
        Assert.True(await AcceptAsync(current));
        Assert.False(await AcceptAsync(current));
        Assert.True(await RunAsync(async (_, u) => await u.CheckPasswordAsync((await u.FindByIdAsync(current.UserId))!, Password)));
        await Assert.ThrowsAsync<UserError>(() => RunAsync((a, _) => a.InviteAsync("SECOND@example.test", ConsoleRole.Admin, first, default)));
        await using var scope = services.CreateAsyncScope();
        var accepted = await scope.ServiceProvider.GetRequiredService<AcreDb>().Audit.SingleAsync(e => e.Action == "admin.invitation.accept");
        Assert.Equal(("second@example.test", "10.0.0.1"), (accepted.Target, accepted.ClientIp));
    }

    [DatabaseFact]
    public async Task Resetting_access_erases_the_credentials_and_ends_sessions()
    {
        var first = await FirstAsync();
        var invited = await RunAsync((a, _) => a.InviteAsync("second@example.test", ConsoleRole.Admin, first, default));
        Assert.True(await AcceptAsync(invited));
        var stamp = await RunAsync(async (_, u) =>
        {
            var user = (await u.FindByIdAsync(invited.UserId))!;
            await u.SetTwoFactorEnabledAsync(user, true);
            await u.GenerateNewTwoFactorRecoveryCodesAsync(user, 10);
            return await u.GetSecurityStampAsync(user);
        });
        await RunAsync((a, _) => a.ResetAsync(invited.UserId, first, default));
        await RunAsync(async (_, u) =>
        {
            var user = (await u.FindByIdAsync(invited.UserId))!;
            Assert.False(await u.HasPasswordAsync(user));
            Assert.False(user.TwoFactorEnabled);
            Assert.Equal(0, await u.CountRecoveryCodesAsync(user));
            Assert.NotEqual(stamp, await u.GetSecurityStampAsync(user));
            return 0;
        });
    }

    [DatabaseFact]
    public async Task A_removed_administrator_keeps_the_name_in_the_audit_log_and_can_be_invited_again()
    {
        var first = await FirstAsync();
        var invited = await RunAsync((a, _) => a.InviteAsync("second@example.test", ConsoleRole.Admin, first, default));
        Assert.True(await AcceptAsync(invited));
        await RunAsync((a, _) => a.RemoveAsync(invited.UserId, first, default));
        Assert.Single(await RunAsync((a, _) => a.ListAsync(default)));
        Assert.Equal("second@example.test", await RunAsync(async (_, u) => (await u.FindByIdAsync(invited.UserId))!.Email));
        var again = await RunAsync((a, _) => a.InviteAsync("second@example.test", ConsoleRole.Admin, first, default));
        Assert.Equal(invited.UserId, again.UserId);
        Assert.Equal(2, (await RunAsync((a, _) => a.ListAsync(default))).Count);
    }

    [DatabaseFact]
    public async Task An_administrator_always_remains()
    {
        var first = await FirstAsync();
        var second = (await RunAsync((a, _) => a.InviteAsync("second@example.test", ConsoleRole.Admin, first, default))).UserId;
        await Assert.ThrowsAsync<UserError>(() => RunAsync((a, _) => a.RemoveAsync(first, first, default)));
        // Both remove each other at the same moment: only one succeeds.
        var results = await Task.WhenAll(new[] { (first, second), (second, first) }.Select(async p =>
        {
            try { await RunAsync((a, _) => a.RemoveAsync(p.Item1, p.Item2, default)); return true; }
            catch (UserError) { return false; }
        }));
        Assert.Single(results, r => r);
        Assert.Single(await RunAsync((a, _) => a.ListAsync(default)));
    }

    [DatabaseFact]
    public async Task A_role_is_exclusive_and_only_administrators_manage_users()
    {
        var first = await FirstAsync();
        // Only the administrator role exists, as in a deployment from before there were roles.
        var second = (await RunAsync((a, _) => a.InviteAsync("second@example.test", ConsoleRole.Maintainer, first, default))).UserId;
        Assert.Equal([ConsoleRole.Admin, ConsoleRole.Maintainer], (await RunAsync((a, _) => a.ListAsync(default))).Select(r => r.Role));
        await Assert.ThrowsAsync<UserError>(() => RunAsync((a, _) => a.ChangeRoleAsync(first, ConsoleRole.Maintainer, second, default)));
        await Assert.ThrowsAsync<UserError>(() => RunAsync((a, _) => a.RemoveAsync(first, second, default)));
        await Assert.ThrowsAsync<UserError>(() => RunAsync((a, _) => a.InviteAsync("third@example.test", ConsoleRole.Admin, second, default)));
        await Assert.ThrowsAsync<UserError>(() => RunAsync((a, _) => a.ChangeRoleAsync(first, ConsoleRole.Maintainer, first, default)));
        await Assert.ThrowsAsync<UserError>(() => RunAsync((a, _) => a.ChangeRoleAsync(second, default, first, default)));

        Assert.Equal("second@example.test", await RunAsync((a, _) => a.ChangeRoleAsync(second, ConsoleRole.Admin, first, default)));
        Assert.Null(await RunAsync((a, _) => a.ChangeRoleAsync(second, ConsoleRole.Admin, first, default)));
        Assert.Equal(["Admin"], await RunAsync(async (_, u) => await u.GetRolesAsync((await u.FindByIdAsync(second))!)));
        // The new administrator can now demote the first one.
        await RunAsync((a, _) => a.ChangeRoleAsync(first, ConsoleRole.Maintainer, second, default));
        Assert.Equal(["Maintainer"], await RunAsync(async (_, u) => await u.GetRolesAsync((await u.FindByIdAsync(first))!)));
    }
}
