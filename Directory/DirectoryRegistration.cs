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
            client.Timeout = TimeSpan.FromSeconds(20);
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
        services.AddSingleton<GraphThrottle>();
        // Singletons: the connectors cache tokens and domain SIDs, the owner directory caches live lookups.
        services.AddSingleton<IDirectoryConnector, AdDsConnector>();
        services.AddSingleton<IDirectoryConnector, EntraConnector>();
        services.AddSingleton(sp => new OwnerDirectory(sp.GetServices<IDirectoryConnector>(), sp.GetRequiredService<TimeProvider>()));
        services.AddScoped(sp => new DirectoryService(sp.GetRequiredService<AcreDb>(), sp.GetRequiredService<AlertService>(),
            sp.GetRequiredService<AuditLog>(), sp.GetRequiredService<SecretBox>(), sp.GetRequiredService<WorkerSignal>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetServices<IDirectoryConnector>()));
        return services;
    }
}
