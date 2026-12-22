using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace Acre.Administration;

/// <summary>What a person may do in the console. The names are the names of the Identity roles; the higher value wins.</summary>
public enum ConsoleRole
{
    /// <summary>Runs the reviews: review items, folders, owners, reviews and syncs, but no settings.</summary>
    Maintainer = 1,
    /// <summary>Everything, including settings, directory sources and users.</summary>
    Admin = 2
}

/// <summary>
/// The role a console page or one of its handlers needs. A handler without its own attribute uses the page's; a page
/// without one is open to administrators only, so forgetting it never opens anything.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = false)]
public sealed class RequiresAttribute(ConsoleRole role) : Attribute
{
    public ConsoleRole Role { get; } = role;
}

public static class ConsoleAccess
{
    /// <summary>The authorization policy for everyone who may enter the console, in any role.</summary>
    public const string Policy = "Console";

    /// <summary>Present on every session of an account with two-factor sign-in turned on.</summary>
    public const string TwoFactorClaim = "acre:2fa";

    // The settings pages that alerts link to.
    private static readonly string[] AdminPaths = ["/Admin/Settings", "/Admin/Source", "/Admin/Certificate", "/Admin/Trust", "/Admin/Access", "/Admin/Administrators"];

    /// <summary>The highest role of this person, or null without access to the console.</summary>
    public static ConsoleRole? Role(this ClaimsPrincipal user) =>
        user.IsInRole(nameof(ConsoleRole.Admin)) ? ConsoleRole.Admin
        : user.IsInRole(nameof(ConsoleRole.Maintainer)) ? ConsoleRole.Maintainer : null;

    public static bool IsAdmin(this ClaimsPrincipal user) => user.Role() == ConsoleRole.Admin;

    /// <summary>Whether this person has a role and, if the account uses two-factor sign-in, this session passed it.</summary>
    public static bool MayEnter(this ClaimsPrincipal user) =>
        user.Role() is not null && (!user.HasTwoFactor() || user.HasClaim("amr", "mfa"));

    public static bool HasTwoFactor(this ClaimsPrincipal user) => user.HasClaim(c => c.Type == TwoFactorClaim);

    /// <summary>Whether a link inside the console leads somewhere this person may go.</summary>
    public static bool MayOpen(this ClaimsPrincipal user, string? path) =>
        user.IsAdmin() || path is null || !AdminPaths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    internal static ConsoleRole Needed(Type page, MethodInfo? handler) =>
        (handler?.GetCustomAttribute<RequiresAttribute>() ?? page.GetCustomAttribute<RequiresAttribute>())?.Role ?? ConsoleRole.Admin;
}

/// <summary>Checks the role on every page and action of the console, whatever the page shows or hides.</summary>
internal sealed class ConsoleAccessFilter : IAsyncPageFilter
{
    public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context) => Task.CompletedTask;

    public Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        if (context.HttpContext.User.Role() >= ConsoleAccess.Needed(context.HandlerInstance.GetType(), context.HandlerMethod?.MethodInfo))
            return next();
        context.Result = new ForbidResult();
        return Task.CompletedTask;
    }
}

/// <summary>Marks sessions of accounts with two-factor sign-in, so one that did not pass it gets nowhere.</summary>
internal sealed class ConsoleClaims(UserManager<IdentityUser> users, RoleManager<IdentityRole> roles, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<IdentityUser, IdentityRole>(users, roles, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(IdentityUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        if (user.TwoFactorEnabled)
            identity.AddClaim(new Claim(ConsoleAccess.TwoFactorClaim, "on"));
        return identity;
    }
}

/// <summary>
/// Proof that this person entered their password moments ago. Adding an authenticator needs it, so an unattended session
/// cannot be used to lock the owner out.
/// </summary>
public sealed class EnrollmentTicket(IDataProtectionProvider protection)
{
    private readonly ITimeLimitedDataProtector protector = protection.CreateProtector("Acre.Enrollment").ToTimeLimitedDataProtector();

    public string Issue(string userId) => protector.Protect(userId, TimeSpan.FromMinutes(15));

    public bool Accepts(string? ticket, string userId)
    {
        if (string.IsNullOrEmpty(ticket))
            return false;
        try { return protector.Unprotect(ticket) == userId; }
        catch (CryptographicException) { return false; }
    }
}
