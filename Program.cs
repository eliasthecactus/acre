using System.Text.Encodings.Web;
using System.Text.Unicode;
using System.Threading.RateLimiting;
using Acre.Administration;
using Acre.Audit;
using Acre.Certificates;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Acre.Notifications;
using Acre.Organization;
using Acre.Reviews;
using Acre.SingleSignOn;
using Acre.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

var migrate = args is ["--migrate"];
var recoverAdmin = args is ["--recover-admin"];
var resetCertificate = args is ["--reset-certificate"];
var builder = WebApplication.CreateBuilder(migrate || recoverAdmin || resetCertificate ? [] : args);
var connectionString = builder.Configuration.GetConnectionString("Acre")
    ?? throw new InvalidOperationException("Configure ConnectionStrings__Acre.");
if (migrate)
{
    await using var db = new AcreDb(new DbContextOptionsBuilder<AcreDb>().UseNpgsql(connectionString).Options);
    await db.Database.MigrateAsync();
    return;
}

builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Mvc", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
var keys = builder.Configuration["Acre:DataProtectionPath"]
    ?? throw new InvalidOperationException("Configure Acre__DataProtectionPath with a durable, private directory.");
builder.Services.AddDataProtection().SetApplicationName("Acre").PersistKeysToFileSystem(new DirectoryInfo(keys));
builder.Services.AddDbContext<AcreDb>(options => options.UseNpgsql(connectionString));
// Before Identity adds its own.
builder.Services.AddScoped<IUserValidator<IdentityUser>, ConsoleUserValidator>();
builder.Services.AddIdentity<IdentityUser, IdentityRole>(options =>
{
    options.Password.RequiredLength = 14;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireLowercase = false;
    options.Password.RequireDigit = false;
    options.Password.RequiredUniqueChars = 4;
    options.User.RequireUniqueEmail = true;
    options.Lockout.MaxFailedAccessAttempts = 10;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
}).AddEntityFrameworkStores<AcreDb>().AddDefaultTokenProviders().AddErrorDescriber<LocalizedIdentityErrors>().AddClaimsPrincipalFactory<ConsoleClaims>()
    .AddSignInManager<ConsoleSignIn>();
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = "__Host-acre-admin";
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.Path = "/";
    // Lax is required on a fallback link arriving from an email client.
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Account/Denied";
    options.SlidingExpiration = false;
    options.ExpireTimeSpan = SsoAccess.Session;
});
builder.Services.Configure<SecurityStampValidatorOptions>(x =>
{
    // Operator recovery must invalidate existing sessions on their next request.
    x.ValidationInterval = TimeSpan.Zero;
    x.OnRefreshingPrincipal = context =>
    {
        // Identity regenerates claims from the database when validating the security stamp.
        // Preserve the assurance achieved by this particular sign-in, not by the user in general.
        var amr = context.CurrentPrincipal?.FindFirst("amr");
        if (amr?.Value == "mfa" && context.NewPrincipal?.Identity is System.Security.Claims.ClaimsIdentity identity
            && !identity.HasClaim("amr", "mfa"))
            identity.AddClaim(amr);
        return Task.CompletedTask;
    };
});
builder.Services.AddAntiforgery(x => x.Cookie.SecurePolicy = CookieSecurePolicy.Always);
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(ConsoleAccess.Policy, policy => policy.RequireAuthenticatedUser().RequireAssertion(context => context.User.MayEnter()));
builder.Services.AddAcreLocalization();
// German text renders as UTF-8 characters rather than numeric entities; markup characters are still encoded.
builder.Services.Configure<Microsoft.Extensions.WebEncoders.WebEncoderOptions>(options =>
    options.TextEncoderSettings = new TextEncoderSettings(UnicodeRanges.BasicLatin, UnicodeRanges.Latin1Supplement,
        UnicodeRanges.GeneralPunctuation));
builder.Services.AddRazorPages(options =>
    {
        options.Conventions.AuthorizeFolder("/Admin", ConsoleAccess.Policy);
        // Which role: each page and action says so itself.
        options.Conventions.AddFolderApplicationModelConvention("/Admin", page => page.Filters.Add(new ConsoleAccessFilter()));
    })
    // Required fields carry an explicit, localized [Required]. Without this, every non-nullable string (such as an optional
    // ?tab= query value) would be required too, with an untranslated message.
    .AddMvcOptions(options => options.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true)
    .AddDataAnnotationsLocalization();
builder.Services.AddRateLimiter(x =>
{
    x.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    x.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var path = context.Request.Path;
        var review = path.StartsWithSegments("/Review", StringComparison.OrdinalIgnoreCase);
        if (!review && !path.StartsWithSegments("/Account", StringComparison.OrdinalIgnoreCase)
                    && !path.StartsWithSegments("/Setup", StringComparison.OrdinalIgnoreCase))
            return RateLimitPartition.GetNoLimiter("other");
        return RateLimitPartition.GetFixedWindowLimiter($"{review}:{context.Connection.RemoteIpAddress}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = review ? 90 : 18, Window = TimeSpan.FromMinutes(1), AutoReplenishment = true
            });
    });
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TlsCertificateStore>();
builder.Services.AddSingleton<TrustStore>();
builder.Services.AddSingleton<NetworkAccess>();
builder.Services.AddScoped<AccessSettings>();
builder.Services.AddScoped<TrustService>();
builder.Services.AddScoped<CertificateService>();
// Every HTTPS handshake asks the store, so a certificate changed in the console applies without a restart.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.ConfigureHttpsDefaults(https =>
{
    var certificates = kestrel.ApplicationServices.GetRequiredService<TlsCertificateStore>();
    https.ServerCertificateSelector = (_, _) => certificates.Certificate;
    https.OnAuthenticate = (_, ssl) =>
    {
        // The context carries the intermediates, which a bare certificate from the selector would not.
        ssl.ServerCertificateSelectionCallback = null;
        ssl.ServerCertificate = null;
        ssl.ServerCertificateContext = certificates.Context;
    };
}));
builder.Services.AddSingleton<SecretBox>();
builder.Services.AddSingleton<WorkerPulse>();
builder.Services.AddSingleton<WorkerSignal>();
builder.Services.AddScoped<AuditLog>();
builder.Services.AddScoped<AlertService>();
builder.Services.AddSingleton<MailTemplates>();
builder.Services.AddScoped<SmtpTransport>();
builder.Services.AddSingleton(sp => new ExchangeTransport(sp.GetRequiredService<IHttpClientFactory>(),
    sp.GetRequiredService<Acre.Directory.EntraConnector>(), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddScoped<IMailTransport, MailRouter>();
builder.Services.AddScoped<SmtpSettings>();
builder.Services.AddScoped<OutboxDelivery>();
builder.Services.AddSingleton<MailPolicy>();
builder.Services.AddScoped<MailControl>();
builder.Services.AddScoped<Acre.Administration.MembershipExports>();
builder.Services.AddDirectories();
builder.Services.AddScoped<OwnershipMonitor>();
builder.Services.AddScoped<OrganizationService>();
builder.Services.AddScoped<FolderRuleService>();
builder.Services.AddScoped<AdministrationService>();
builder.Services.AddScoped<AdministratorService>();
builder.Services.AddSingleton<EnrollmentTicket>();
builder.Services.AddSingleton<SignInTickets>();
builder.Services.AddSingleton<IdentityTokens>();
builder.Services.AddSingleton<EntraSignIn>();
builder.Services.AddSingleton<OpenIdSignIn>();
builder.Services.AddSingleton<LdapSignIn>();
builder.Services.AddSingleton<PasswordGuard>();
builder.Services.AddScoped<SsoService>();
builder.Services.AddScoped<SsoSettings>();
builder.Services.AddSingleton<Documentation>();
builder.Services.AddScoped<Branding>();
builder.Services.AddScoped<ReviewService>();
builder.Services.AddScoped<ScheduleForecast>();
builder.Services.AddSingleton<Acre.Pages.Review.ReviewSession>();
builder.Services.AddScoped<IOutboxParticipant, ReviewMail>();
builder.Services.AddHostedService<AcreWorker>();

var app = builder.Build();
if (recoverAdmin)
{
    await using (app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        Environment.ExitCode = await AdminRecovery.RunAsync(scope.ServiceProvider);
    }
    return;
}
if (resetCertificate)
{
    await using (app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        Environment.ExitCode = await CertificateRecovery.RunAsync(scope.ServiceProvider);
    }
    return;
}
await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<CertificateService>().InitializeAsync(CancellationToken.None);
    await scope.ServiceProvider.GetRequiredService<TrustService>().LoadAsync(CancellationToken.None);
    await scope.ServiceProvider.GetRequiredService<AccessSettings>().LoadAsync(CancellationToken.None);
}

app.UseExceptionHandler("/Error");
app.UseHsts();
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.CacheControl = "no-store";
    headers["Referrer-Policy"] = "no-referrer";
    headers["X-Content-Type-Options"] = "nosniff";
    // The component library draws form controls with data: SVGs; scripts and styles only come from this origin.
    headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; frame-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
    await next();
});
// Before rate limiting, so limits apply per browser behind a reverse proxy rather than to the proxy as a whole.
var networkAccess = app.Services.GetRequiredService<NetworkAccess>();
app.Use((context, next) => networkAccess.InvokeAsync(context, next));
app.UseRouting();
app.UseAcreCulture();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapStaticAssets();
app.MapRazorPages();
app.MapBranding();
app.MapAdminApi(ConsoleAccess.Policy);
Documentation.MapImages(app, ConsoleAccess.Policy);
app.MapGet("/health/ready", async (AcreDb db, WorkerPulse pulse, CancellationToken ct) =>
    pulse.IsReady && await db.Database.CanConnectAsync(ct) ? Results.Text("ready\n") : Results.StatusCode(503));
await app.RunAsync();
