using Acre.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Acre.Localization;

public static class LocalizationSetup
{
    public const string CookieName = "__Host-acre-lang";

    public static IServiceCollection AddAcreLocalization(this IServiceCollection services)
    {
        services.AddSingleton<Text>();
        services.AddSingleton<SiteDefaults>();
        services.AddScoped<Ui>();
        services.AddSingleton<IStringLocalizerFactory, TextLocalizerFactory>();
        services.AddSingleton<IConfigureOptions<MvcOptions>, LocalizedBindingMessages>();
        return services;
    }

    /// <summary>Chooses the request language: explicit choice cookie, then the browser, then the organization default.</summary>
    public static IApplicationBuilder UseAcreCulture(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var defaults = context.RequestServices.GetRequiredService<SiteDefaults>();
        await defaults.RefreshAsync(context.RequestServices.GetRequiredService<AcreDb>(), context.RequestAborted);
        Cultures.Apply(Pick(context.Request, defaults.Language));
        await next();
    });

    internal static string Pick(HttpRequest request, string fallback)
    {
        if (Cultures.Normalize(request.Cookies[CookieName]) is { } chosen)
            return chosen;
        if (request.Headers.AcceptLanguage.Count != 0 &&
            StringWithQualityHeaderValue.TryParseList(request.Headers.AcceptLanguage, out var accepted))
        {
            foreach (var language in accepted.OrderByDescending(x => x.Quality ?? 1))
                if (Cultures.Normalize(language.Value.Value) is { } match)
                    return match;
        }
        return Cultures.Normalize(fallback) ?? Cultures.Default;
    }

    private sealed class TextLocalizerFactory(Text text, SiteDefaults defaults) : IStringLocalizerFactory
    {
        private readonly TextLocalizer localizer = new(text, defaults);
        public IStringLocalizer Create(Type resourceSource) => localizer;
        public IStringLocalizer Create(string baseName, string location) => localizer;
    }

    /// <summary>Lets data annotations use resource keys as their messages and display names.</summary>
    private sealed class TextLocalizer(Text text, SiteDefaults defaults) : IStringLocalizer
    {
        private Formatting Current => Cultures.Formatting(Cultures.Current, defaults.Zone);

        public LocalizedString this[string name] =>
            new(name, text.Get(Current.Language, name), resourceNotFound: !text.Has(name));

        public LocalizedString this[string name, params object[] arguments] =>
            new(name, text.Format(Current, name, arguments), resourceNotFound: !text.Has(name));

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) =>
            text.Table(Current.Language).Select(x => new LocalizedString(x.Key, x.Value));
    }

    private sealed class LocalizedBindingMessages(Text text, SiteDefaults defaults) : IConfigureOptions<MvcOptions>
    {
        public void Configure(MvcOptions options)
        {
            var messages = options.ModelBindingMessageProvider;
            string T(string key, params object?[] args) => text.Format(Cultures.Formatting(Cultures.Current, defaults.Zone), key, args);
            messages.SetValueIsInvalidAccessor(value => T("val.invalid-value", value));
            messages.SetAttemptedValueIsInvalidAccessor((value, field) => T("val.invalid-value", value));
            messages.SetMissingBindRequiredValueAccessor(field => T("val.required-generic"));
            messages.SetMissingKeyOrValueAccessor(() => T("val.required-generic"));
            messages.SetMissingRequestBodyRequiredValueAccessor(() => T("val.required-generic"));
            messages.SetNonPropertyAttemptedValueIsInvalidAccessor(value => T("val.invalid-value", value));
            messages.SetNonPropertyUnknownValueIsInvalidAccessor(() => T("val.invalid-generic"));
            messages.SetNonPropertyValueMustBeANumberAccessor(() => T("val.number"));
            messages.SetUnknownValueIsInvalidAccessor(field => T("val.invalid-generic"));
            messages.SetValueMustBeANumberAccessor(field => T("val.number"));
            messages.SetValueMustNotBeNullAccessor(value => T("val.required-generic"));
        }
    }
}

/// <summary>ASP.NET Core Identity errors in the request language.</summary>
public sealed class LocalizedIdentityErrors(Text text, SiteDefaults defaults) : IdentityErrorDescriber
{
    private IdentityError Error(string code, string key, params object?[] args) =>
        new() { Code = code, Description = text.Format(Cultures.Formatting(Cultures.Current, defaults.Zone), key, args) };

    public override IdentityError DefaultError() => Error(nameof(DefaultError), "identity.default");
    public override IdentityError ConcurrencyFailure() => Error(nameof(ConcurrencyFailure), "identity.concurrency");
    public override IdentityError PasswordMismatch() => Error(nameof(PasswordMismatch), "identity.password-mismatch");
    public override IdentityError InvalidToken() => Error(nameof(InvalidToken), "identity.invalid-token");
    public override IdentityError InvalidUserName(string? userName) => Error(nameof(InvalidUserName), "identity.invalid-username");
    public override IdentityError InvalidEmail(string? email) => Error(nameof(InvalidEmail), "identity.invalid-email");
    public override IdentityError DuplicateUserName(string userName) => Error(nameof(DuplicateUserName), "identity.duplicate-email");
    public override IdentityError DuplicateEmail(string email) => Error(nameof(DuplicateEmail), "identity.duplicate-email");
    public override IdentityError InvalidRoleName(string? role) => Error(nameof(InvalidRoleName), "identity.default");
    public override IdentityError DuplicateRoleName(string role) => Error(nameof(DuplicateRoleName), "identity.default");
    public override IdentityError PasswordTooShort(int length) => Error(nameof(PasswordTooShort), "identity.password-short", length);
    public override IdentityError PasswordRequiresUniqueChars(int uniqueChars) =>
        Error(nameof(PasswordRequiresUniqueChars), "identity.password-unique", uniqueChars);
    public override IdentityError PasswordRequiresNonAlphanumeric() => Error(nameof(PasswordRequiresNonAlphanumeric), "identity.default");
    public override IdentityError PasswordRequiresDigit() => Error(nameof(PasswordRequiresDigit), "identity.default");
    public override IdentityError PasswordRequiresLower() => Error(nameof(PasswordRequiresLower), "identity.default");
    public override IdentityError PasswordRequiresUpper() => Error(nameof(PasswordRequiresUpper), "identity.default");
    public override IdentityError RecoveryCodeRedemptionFailed() => Error(nameof(RecoveryCodeRedemptionFailed), "identity.invalid-token");
    public override IdentityError UserAlreadyHasPassword() => Error(nameof(UserAlreadyHasPassword), "identity.default");
    public override IdentityError UserLockoutNotEnabled() => Error(nameof(UserLockoutNotEnabled), "identity.default");
    public override IdentityError UserAlreadyInRole(string role) => Error(nameof(UserAlreadyInRole), "identity.default");
    public override IdentityError UserNotInRole(string role) => Error(nameof(UserNotInRole), "identity.default");
}
