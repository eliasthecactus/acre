using Acre.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Acre.Pages;

/// <summary>Stores the reader's explicit language choice. Works signed in or out, including on review pages.</summary>
public sealed class LanguageModel : PageModel
{
    public IActionResult OnGet() => RedirectToPage("/Index");

    public IActionResult OnPost(string? lang, string? returnUrl)
    {
        if (Cultures.Normalize(lang) is { } language)
        {
            Response.Cookies.Append(LocalizationSetup.CookieName, language, new CookieOptions
            {
                Secure = true, HttpOnly = true, Path = "/", SameSite = SameSiteMode.Lax, IsEssential = true,
                MaxAge = TimeSpan.FromDays(365)
            });
        }
        // The review page carries its credential in a cookie, never in the URL, so returning to the path is safe.
        return Url.IsLocalUrl(returnUrl) && !returnUrl.Contains("token=", StringComparison.OrdinalIgnoreCase)
            ? LocalRedirect(returnUrl) : RedirectToPage("/Index");
    }
}
