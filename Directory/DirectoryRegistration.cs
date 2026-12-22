using System.Net;
using Acre.Audit;
using Acre.Certificates;
using Acre.Data;
using Acre.Infrastructure;
using Acre.Notifications;

namespace Acre.Directory;

public static class DirectoryRegistration
{
    public static IServiceCollection AddDirectories(this IServiceCollection services)
    {
        services.AddHttpClient(EntraConnector.HttpClientName, client =>
        {
            // Large member pages can take Graph well over 20 seconds; a request that still times out is retried.
            client.Timeout = TimeSpan.FromSeconds(60);
            client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(sp =>
        {
            // Uploaded authorities also cover a TLS-inspecting proxy in front of Microsoft Graph.
            var trust = sp.GetRequiredService<TrustStore>();
            return new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                SslOptions = { RemoteCertificateValidationCallback = (_, certificate, chain, errors) => trust.Accepts(certificate, chain, errors) }
            };
        }).RemoveAllLoggers();
        services.AddHttpClient(AppApi.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
            client.MaxResponseContentBufferSize = 64 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(sp =>
        {
            // Abacus, Secret Server and d.velop often run on premises, usually with a certificate from the company's own authority.
            var trust = sp.GetRequiredService<TrustStore>();
            return new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                SslOptions = { RemoteCertificateValidationCallback = (_, certificate, chain, errors) => trust.Accepts(certificate, chain, errors) }
            };
        }).RemoveAllLoggers();
        services.AddSingleton<GraphThrottle>();
        services.AddSingleton<AppTokens>();
        // Singletons: the connectors cache tokens and domain SIDs, the owner directory caches live lookups.
        services.AddSingleton<IDirectoryConnector, AdDsConnector>();
        services.AddSingleton<EntraConnector>();
        services.AddSingleton<IDirectoryConnector>(sp => sp.GetRequiredService<EntraConnector>());
        services.AddSingleton<IDirectoryConnector, AbacusConnector>();
        services.AddSingleton<IDirectoryConnector, DelineaConnector>();
        services.AddSingleton<IDirectoryConnector, DVelopConnector>();
        services.AddSingleton(sp => new OwnerDirectory(sp.GetServices<IDirectoryConnector>(), sp.GetRequiredService<TimeProvider>()));
        services.AddScoped(sp => new DirectoryService(sp.GetRequiredService<AcreDb>(), sp.GetRequiredService<AlertService>(),
            sp.GetRequiredService<AuditLog>(), sp.GetRequiredService<SecretBox>(), sp.GetRequiredService<WorkerSignal>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetServices<IDirectoryConnector>()));
        return services;
    }
}
