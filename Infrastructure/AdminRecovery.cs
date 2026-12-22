using Acre.Administration;
using Acre.Audit;
using Acre.Data;
using Acre.Localization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Acre.Infrastructure;

internal static class AdminRecovery
{
    /// <summary>Runs in the operator's terminal language (LANG), falling back to English.</summary>
    public static async Task<int> RunAsync(IServiceProvider services)
    {
        var text = services.GetRequiredService<Text>();
        var f = Cultures.Formatting(Cultures.Current, TimeZoneInfo.Utc);
        Cultures.Apply(f.Language);
        string T(string key) => text.Format(f, key);
        if (Console.IsInputRedirected)
            return Fail(T("cli.recover.tty"));

        Console.Error.Write(T("cli.recover.email-prompt") + " ");
        var email = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(email) || !Input.IsMailbox(email))
            return Fail(T("cli.recover.email-invalid"));

        var password = ReadPassword(T("cli.recover.password-prompt") + " ");
        if (password is null)
            return Fail(T("cli.recover.password-long"));
        if (password != ReadPassword(T("cli.recover.confirm-prompt") + " "))
            return Fail(T("cli.recover.mismatch"));

        var db = services.GetRequiredService<AcreDb>();
        var users = services.GetRequiredService<UserManager<IdentityUser>>();
        await using var tx = await db.WriteAsync(CancellationToken.None);
        var user = await users.FindByEmailAsync(email);
        if (user is null || !await users.IsInRoleAsync(user, nameof(ConsoleRole.Admin)) || !await db.Settings.AnyAsync())
            return Fail(T("cli.recover.not-found"));

        var resetToken = await users.GeneratePasswordResetTokenAsync(user);
        var reset = await users.ResetPasswordAsync(user, resetToken, password);
        if (!reset.Succeeded)
            return Fail(string.Join(" ", reset.Errors.Select(error => error.Description)));

        // UserManager writes to the same context: either every credential change and the audit commit, or none do.
        if (!(await users.SetTwoFactorEnabledAsync(user, false)).Succeeded ||
            !(await users.ResetAuthenticatorKeyAsync(user)).Succeeded ||
            await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 0) is null ||
            !(await users.ResetAccessFailedCountAsync(user)).Succeeded ||
            !(await users.SetLockoutEndDateAsync(user, null)).Succeeded)
            return Fail(T("cli.recover.rejected"));

        services.GetRequiredService<AuditLog>().Record("operator", "admin.recover", user.Id);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        Console.WriteLine(T("cli.recover.done"));
        return 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    private static string? ReadPassword(string prompt)
    {
        Console.Error.Write(prompt);
        Span<char> value = stackalloc char[128];
        var length = 0;
        try
        {
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                    return new string(value[..length]);
                if (key.Key == ConsoleKey.Backspace)
                    length = Math.Max(0, length - 1);
                else if (!char.IsControl(key.KeyChar))
                {
                    if (length == value.Length)
                        return null;
                    value[length++] = key.KeyChar;
                }
            }
        }
        finally
        {
            value.Clear();
            Console.Error.WriteLine();
        }
    }
}
