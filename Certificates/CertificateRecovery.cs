using Acre.Localization;

namespace Acre.Certificates;

/// <summary>
/// <c>--reset-certificate</c>: switches the HTTPS certificate back to one from Acre's own authority, for when an uploaded
/// certificate locks administrators out. The running server picks the change up within minutes, or on restart.
/// </summary>
internal static class CertificateRecovery
{
    public static async Task<int> RunAsync(IServiceProvider services)
    {
        var text = services.GetRequiredService<Text>();
        var f = Cultures.Formatting(Cultures.Current, TimeZoneInfo.Utc);
        Cultures.Apply(f.Language);
        if (services.GetRequiredService<TlsCertificateStore>().FromFiles)
        {
            await Console.Error.WriteLineAsync(text.Format(f, "cli.cert.files"));
            return 1;
        }
        await services.GetRequiredService<CertificateService>().UseManagedAsync("operator", CancellationToken.None);
        await Console.Error.WriteLineAsync(text.Format(f, "cli.cert.done"));
        return 0;
    }
}
