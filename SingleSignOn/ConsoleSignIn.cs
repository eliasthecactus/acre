using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Acre.SingleSignOn;

/// <summary>Identity's sign-in, which can also ask for the second factor of someone a provider has confirmed.</summary>
public sealed class ConsoleSignIn(UserManager<IdentityUser> users, IHttpContextAccessor context, IUserClaimsPrincipalFactory<IdentityUser> claims,
    IOptions<IdentityOptions> options, ILogger<SignInManager<IdentityUser>> logger, IAuthenticationSchemeProvider schemes, IUserConfirmation<IdentityUser> confirmation)
    : SignInManager<IdentityUser>(users, context, claims, options, logger, schemes, confirmation)
{
    /// <summary>As after a right password: nobody is signed in until the code was right. False when the account has no second factor.</summary>
    public async Task<bool> AskSecondFactorAsync(IdentityUser user) =>
        await IsTwoFactorEnabledAsync(user) && (await SignInOrTwoFactorAsync(user, isPersistent: false)).RequiresTwoFactor;
}
